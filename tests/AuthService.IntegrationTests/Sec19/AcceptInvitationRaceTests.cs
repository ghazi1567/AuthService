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

namespace AuthService.IntegrationTests.Sec19;

/// <summary>
/// SEC-19 (AUTH-306): an acceptance is decided on what is true inside its transaction, not on what was read before the password
/// was hashed. Each test holds an acceptance at a chosen point, changes something, and only then lets it go.
/// </summary>
public sealed class AcceptInvitationRaceTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string OwnerEmail = "owner@acme.com";
    private const string Invitee = "new@example.com";
    private const string Password = "a-good-password";

    private readonly GatedHasher _hasher = new();
    private readonly GatedUserRead _userRead = new();
    private readonly GatedRevoke _revoke = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services =>
        {
            services.AddSingleton<IPasswordHasher<User>>(_hasher);
            services.ConfigureDbContext<AuthDbContext>(options => options.AddInterceptors(_userRead, _revoke));
        },
    };

    [Fact]
    public async Task SEC19_Concurrency_APasswordResetDuringAnAcceptanceIsNotOverwritten()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = await InviteAsync(ct);
        const string resetPassword = "chosen through the reset link";

        _hasher.HoldNextHash();
        var accepting = AcceptAsync(link, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            (await ForgotPasswordAsync(Invitee, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await ResetPasswordAsync(await WaitForResetTokenAsync(Invitee), resetPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            _hasher.Release();
        }

        var response = await accepting;

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ReadProblemAsync(response, ct)).Code.ShouldBe("login_required");
        (await LoginAsync(Invitee, resetPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "the password from the reset stands");
        await ShouldStillBeUnacceptedAsync(ct);
    }

    [Fact]
    public async Task SEC19_Concurrency_AnInvitationThatExpiresWhileThePasswordIsHashedIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = await InviteAsync(ct);

        _hasher.HoldNextHash();
        var accepting = AcceptAsync(link, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            await WithDbAsync(db => db.Invitations.ExecuteUpdateAsync(
                setters => setters.SetProperty(invitation => invitation.ExpiresAt, DateTimeOffset.UtcNow), ct));
        }
        finally
        {
            _hasher.Release();
        }

        (await accepting).StatusCode.ShouldBe(HttpStatusCode.Gone);
        await ShouldStillBeUnacceptedAsync(ct);
    }

    [Fact]
    public async Task SEC19_Concurrency_ALosingAcceptanceThatReadsThePersonAfterTheWinnerCommittedIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = await InviteAsync(ct);

        // The loser has seen an open invitation and is about to read the person.
        _userRead.HoldNext();
        var loser = AcceptAsync(link, ct);
        await _userRead.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            (await AcceptAsync(link, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            _userRead.Release();
        }

        (await loser).StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task SEC19_Concurrency_AnAcceptanceDuringAWithdrawalIsGone_AndNeitherFails()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = await InviteAsync(ct);
        var ownerToken = await TenantTokenAsync(
            (await LoginForTokensAsync(OwnerEmail, ct)).AccessToken, await TenantIdAsync(ct), ct);
        var membershipId = Guid.Empty;
        await WithDbAsync(async db => membershipId = (await db.Invitations.AsNoTracking().SingleAsync(ct)).MembershipId);

        // Held with the invitation deleted but not committed, and the person still to be deleted.
        _revoke.HoldNext();
        var revoking = DeleteAsync(InvitationEndpoints.RevokeRouteFor(membershipId), ownerToken, ct);
        await _revoke.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Task<HttpResponseMessage> accepting;
        try
        {
            accepting = AcceptAsync(link, ct);
            await Eventually.UntilAsync(async () => await CountWaitingAsync(ct) >= 1, "the acceptance is waiting for the withdrawal");
        }
        finally
        {
            _revoke.Release();
        }

        (await revoking).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await accepting).StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    private Task<HttpResponseMessage> DeleteAsync(string path, string bearerToken, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return Client.SendAsync(request, ct);
    }

    private async Task<Guid> TenantIdAsync(CancellationToken ct)
    {
        var tenantId = Guid.Empty;
        await WithDbAsync(async db => tenantId = (await db.Tenants.AsNoTracking().SingleAsync(ct)).Id);
        return tenantId;
    }

    private async Task<long> CountWaitingAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private Task<HttpResponseMessage> AcceptAsync(string link, CancellationToken ct) =>
        PostAsync(InvitationEndpoints.AcceptRoute, new AcceptInvitationRequest(link, Password), null, ct);

    private async Task<string> InviteAsync(CancellationToken ct)
    {
        var owner = await SignUpVerifiedAsync("Acme Ltd", OwnerEmail, ct);
        var token = await TenantTokenAsync((await LoginForTokensAsync(OwnerEmail, ct)).AccessToken, owner.TenantId, ct);
        var created = await PostAsync(RoleEndpoints.Route, new CreateRoleRequest("Support", []), token, ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var role = (await created.Content.ReadFromJsonAsync<RoleResponse>(Json, ct))!.Id;
        (await PostAsync(InvitationEndpoints.InviteRoute, new InviteRequest(Invitee, [role], []), token, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        return await WaitForEmailTokenAsync(Invitee, "You have been invited to Acme Ltd");
    }

    private Task ShouldStillBeUnacceptedAsync(CancellationToken ct) => WithDbAsync(async db =>
    {
        (await db.Invitations.AsNoTracking().SingleAsync(ct)).UsedAt.ShouldBeNull();
        var user = await db.Users.AsNoTracking().SingleAsync(candidate => candidate.Email == Invitee, ct);
        (await db.TenantMemberships.AsNoTracking().SingleAsync(membership => membership.UserId == user.Id, ct)).Status
            .ShouldBe(MembershipStatus.Invited);
    });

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

    /// <summary>Holds the next withdrawal after it has deleted the invitation, before it goes on to the roles.</summary>
    private sealed class GatedRevoke : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Held => _held.Task;

        public void HoldNext() => Volatile.Write(ref _armed, 1);

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("DELETE FROM membership_roles", StringComparison.Ordinal) && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    /// <summary>Holds the next query that reads <c>users</c> before it runs.</summary>
    private sealed class GatedUserRead : DbCommandInterceptor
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
            if (command.CommandText.Contains("FROM users", StringComparison.Ordinal) && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }
}
