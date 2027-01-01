using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AuthService.Api.Features.Invitations;
using AuthService.Api.Features.Roles;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuthService.IntegrationTests.Sec38;

/// <summary>SEC-38 (AUTH-327): a suspension or a withdrawal that happens while an acceptance runs is not missed.</summary>
public sealed class AcceptInvitationRecheckTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string OwnerEmail = "owner@acme.com";
    private const string Invitee = "new@example.com";
    private const string Password = "a-good-password";

    private readonly GatedHasher _hasher = new();
    private readonly GatedMembershipRead _membershipRead = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services =>
        {
            services.AddSingleton<IPasswordHasher<User>>(_hasher);
            services.ConfigureDbContext<AuthDbContext>(options => options.AddInterceptors(_membershipRead));
        },
    };

    [Fact]
    public async Task SEC38_Concurrency_ASuspensionWhileThePasswordIsHashedRefusesTheAcceptance()
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = await InviteAsync(ct);

        _hasher.HoldNextHash();
        var accepting = AcceptAsync(invitation.Link, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            await WithDbAsync(db => db.Tenants.ExecuteUpdateAsync(
                setters => setters.SetProperty(tenant => tenant.Status, TenantStatus.Suspended), ct));
        }
        finally
        {
            _hasher.Release();
        }

        var response = await accepting;

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ReadProblemAsync(response, ct)).Code.ShouldBe("tenant_suspended");
        await ShouldStillBeUnacceptedAsync(ct);
    }

    [Fact]
    public async Task SEC38_Concurrency_AnAcceptanceWaitsForASuspensionStillBeingSaved()
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = await InviteAsync(ct);

        // As TenantStatusService does it: the row is locked and changed, and not yet committed.
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var suspension = await connection.BeginTransactionAsync(ct);
        await using (var command = new NpgsqlCommand("SELECT 1 FROM tenants FOR UPDATE; UPDATE tenants SET status = 'Suspended'", connection))
        {
            await command.ExecuteNonQueryAsync(ct);
        }

        var accepting = AcceptAsync(invitation.Link, ct);
        await Eventually.UntilAsync(async () => accepting.IsCompleted || await CountWaitingAsync(ct) >= 1, "the acceptance is waiting for the suspension");
        await suspension.CommitAsync(ct);

        (await accepting).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await ShouldStillBeUnacceptedAsync(ct);
    }

    [Fact]
    public async Task SEC38_Concurrency_AWithdrawalBetweenReadingTheInvitationAndTheMembershipIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = await InviteAsync(ct);

        _membershipRead.HoldNext();
        var accepting = AcceptAsync(invitation.Link, ct);
        await _membershipRead.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, InvitationEndpoints.RevokeRouteFor(invitation.MembershipId));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", invitation.OwnerToken);
            (await Client.SendAsync(request, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
        finally
        {
            _membershipRead.Release();
        }

        (await accepting).StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    private sealed record SentInvitation(Guid MembershipId, string Link, string OwnerToken);

    private Task<HttpResponseMessage> AcceptAsync(string link, CancellationToken ct) =>
        PostAsync(InvitationEndpoints.AcceptRoute, new AcceptInvitationRequest(link, Password), null, ct);

    private async Task<SentInvitation> InviteAsync(CancellationToken ct)
    {
        var owner = await SignUpVerifiedAsync("Acme Ltd", OwnerEmail, ct);
        var token = await TenantTokenAsync((await LoginForTokensAsync(OwnerEmail, ct)).AccessToken, owner.TenantId, ct);
        var created = await PostAsync(RoleEndpoints.Route, new CreateRoleRequest("Support", []), token, ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var role = (await created.Content.ReadFromJsonAsync<RoleResponse>(Json, ct))!.Id;
        var invited = await PostAsync(InvitationEndpoints.InviteRoute, new InviteRequest(Invitee, [role], []), token, ct);
        invited.StatusCode.ShouldBe(HttpStatusCode.Created);
        var membershipId = (await invited.Content.ReadFromJsonAsync<InvitationResponse>(Json, ct))!.MembershipId;
        return new SentInvitation(membershipId, await WaitForEmailTokenAsync(Invitee, "You have been invited to Acme Ltd"), token);
    }

    private Task ShouldStillBeUnacceptedAsync(CancellationToken ct) => WithDbAsync(async db =>
    {
        (await db.Invitations.AsNoTracking().SingleAsync(ct)).UsedAt.ShouldBeNull();
        var user = await db.Users.AsNoTracking().SingleAsync(candidate => candidate.Email == Invitee, ct);
        user.PasswordHash.ShouldBeNull();
        (await db.TenantMemberships.AsNoTracking().SingleAsync(membership => membership.UserId == user.Id, ct)).Status
            .ShouldBe(MembershipStatus.Invited);
    });

    private async Task<long> CountWaitingAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Holds the next password hash once it has been computed, so a test can act while an acceptance is in progress.</summary>
    private sealed class GatedHasher : IPasswordHasher<User>
    {
        private readonly PasswordHasher<User> _inner = new();
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Held => _held.Task;

        public void HoldNextHash() => Volatile.Write(ref _armed, 1);

        public void Release() => _release.Set();

        public string HashPassword(User user, string password)
        {
            var result = _inner.HashPassword(user, password);
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                _release.Wait(TimeSpan.FromSeconds(30));
            }

            return result;
        }

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword) =>
            _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }

    private sealed class GatedMembershipRead : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Held => _held.Task;

        public void HoldNext() => Volatile.Write(ref _armed, 1);

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM tenant_memberships", StringComparison.Ordinal) && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }
}
