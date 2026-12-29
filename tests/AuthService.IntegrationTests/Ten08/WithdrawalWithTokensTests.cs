using System.Net;
using System.Net.Http.Json;
using AuthService.Api.Features.Invitations;
using AuthService.Api.Features.Roles;
using AuthService.Api.Features.Signup;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AuthService.IntegrationTests.Ten08;

/// <summary>
/// SEC-36 (AUTH-325): a password-less invitee can be sent reset and verification links, and withdrawing their invitation must still
/// work. The race tests hold one request at a chosen point with a database trigger, send the other, and then let both finish.
/// </summary>
public sealed class WithdrawalWithTokensTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string OwnerEmail = "owner@acme.com";
    private const string Invitee = "new@example.com";
    private const string NewPassword = "a brand new passphrase";
    private const int GateKey = 325;

    public enum Kind
    {
        Reset,
        Verification,
    }

    public enum TokenState
    {
        Unused,
        Used,
        Expired,
    }

    [Theory]
    [InlineData(Kind.Reset, TokenState.Unused)]
    [InlineData(Kind.Reset, TokenState.Used)]
    [InlineData(Kind.Reset, TokenState.Expired)]
    [InlineData(Kind.Verification, TokenState.Unused)]
    [InlineData(Kind.Verification, TokenState.Used)]
    [InlineData(Kind.Verification, TokenState.Expired)]
    public async Task TEN08_WithdrawingAnInvitationWhosePersonHasATokenRemovesThemAndKillsTheLink(Kind kind, TokenState state)
    {
        var ct = TestContext.Current.CancellationToken;
        var invited = await InviteNewPersonAsync(ct);
        await RequestLinkAsync(kind, Invitee, ct);
        var past = DateTimeOffset.UtcNow.AddDays(-1);
        await WithDbAsync(async db =>
        {
            if (state == TokenState.Used)
            {
                await db.PasswordResetTokens.ExecuteUpdateAsync(set => set.SetProperty(token => token.UsedAt, past), ct);
                await db.EmailVerificationTokens.Where(token => token.UserId == invited.UserId)
                    .ExecuteUpdateAsync(set => set.SetProperty(token => token.UsedAt, past), ct);
            }
            else if (state == TokenState.Expired)
            {
                await db.PasswordResetTokens.ExecuteUpdateAsync(set => set.SetProperty(token => token.ExpiresAt, past), ct);
                await db.EmailVerificationTokens.Where(token => token.UserId == invited.UserId)
                    .ExecuteUpdateAsync(set => set.SetProperty(token => token.ExpiresAt, past), ct);
            }
        });

        var response = await RevokeAsync(invited, ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldBeWithdrawnAsync(invited, ct);
    }

    [Theory]
    [InlineData(Kind.Reset, "BEFORE")]
    [InlineData(Kind.Reset, "AFTER")]
    [InlineData(Kind.Verification, "BEFORE")]
    [InlineData(Kind.Verification, "AFTER")]
    public async Task TEN08_Concurrency_AWithdrawalWhileALinkIsBeingSavedFailsNeitherRequest(Kind kind, string moment)
    {
        var ct = TestContext.Current.CancellationToken;
        var invited = await InviteNewPersonAsync(ct);
        var table = kind == Kind.Reset ? "password_reset_tokens" : "email_verification_tokens";

        // AFTER holds the request once the database has already tied the new token to the person; BEFORE holds it earlier.
        var (request, revoke) = await RaceAsync(
            $"{moment} INSERT ON {table}",
            () => SendLinkRequestAsync(kind, ct),
            () => RevokeAsync(invited, ct),
            ct);

        request.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldBeWithdrawnAsync(invited, ct);
    }

    [Theory]
    [InlineData(Kind.Reset)]
    [InlineData(Kind.Verification)]
    public async Task TEN08_Concurrency_ALinkRequestedWhileThePersonIsBeingRemovedFailsNeitherRequest(Kind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var invited = await InviteNewPersonAsync(ct);

        var (revoke, request) = await RaceAsync(
            "BEFORE DELETE ON users",
            () => RevokeAsync(invited, ct),
            () => SendLinkRequestAsync(kind, ct),
            ct);

        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        request.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await ShouldBeWithdrawnAsync(invited, ct);
    }

    [Theory]
    [InlineData(Kind.Reset)]
    [InlineData(Kind.Verification)]
    public async Task TEN08_Concurrency_ALinkUsedWhileThePersonIsBeingRemovedIsRefused(Kind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var invited = await InviteNewPersonAsync(ct);
        var link = await RequestLinkAsync(kind, Invitee, ct);

        var (revoke, use) = await RaceAsync(
            "BEFORE DELETE ON users",
            () => RevokeAsync(invited, ct),
            () => kind == Kind.Reset ? ResetPasswordAsync(link, NewPassword, ct) : VerifyEmailLinkAsync(link, ct),
            ct);

        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        use.StatusCode.ShouldBe(HttpStatusCode.Gone);
        await ShouldBeWithdrawnAsync(invited, ct);
    }

    [Fact]
    public async Task TEN08_Concurrency_AWithdrawalWhileAVerificationLinkIsBeingUsedDoesNotDeadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        var invited = await InviteNewPersonAsync(ct);
        var link = await RequestLinkAsync(Kind.Verification, Invitee, ct);

        // Held once the link is claimed and before the person is marked verified.
        var (verify, revoke) = await RaceAsync(
            "AFTER UPDATE ON email_verification_tokens",
            () => VerifyEmailLinkAsync(link, ct),
            () => RevokeAsync(invited, ct),
            ct);

        verify.StatusCode.ShouldBe(HttpStatusCode.OK);
        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldBeWithdrawnAsync(invited, ct);
    }

    [Fact]
    public async Task TEN08_APersonWithAPasswordOrAnotherMembershipKeepsTheirAccountAndTokens()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await OwnerAsync(ct);

        // Has a password (their own organisation).
        await SignUpVerifiedAsync("Home Co", "person@home.com", ct);
        var withPassword = await InviteAsync(owner, "person@home.com", ct);
        await RequestLinkAsync(Kind.Reset, "person@home.com", ct);

        // Has no password, but belongs to another organisation.
        var elsewhere = await InviteAsync(owner, Invitee, ct);
        var other = await SignUpVerifiedAsync("Other Co", "other@other.com", ct);
        await AddMembershipAsync(elsewhere.UserId, other.TenantId, MembershipStatus.Invited, ct);
        await RequestLinkAsync(Kind.Reset, Invitee, ct);
        await RequestLinkAsync(Kind.Verification, Invitee, ct);
        var before = await TokenCountsAsync(ct, withPassword.UserId, elsewhere.UserId);

        (await RevokeAsync(withPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RevokeAsync(elsewhere, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await TokenCountsAsync(ct, withPassword.UserId, elsewhere.UserId)).ShouldBe(before);
        await WithDbAsync(async db =>
            (await db.Users.CountAsync(user => user.Id == withPassword.UserId || user.Id == elsewhere.UserId, ct)).ShouldBe(2));
    }

    private sealed record Invited(string OwnerToken, Guid MembershipId, Guid UserId, string Link);

    private async Task<string> OwnerAsync(CancellationToken ct)
    {
        SignupResponse owner = await SignUpVerifiedAsync("Acme Ltd", OwnerEmail, ct);
        return await TenantTokenAsync((await LoginForTokensAsync(OwnerEmail, ct)).AccessToken, owner.TenantId, ct);
    }

    private async Task<Invited> InviteNewPersonAsync(CancellationToken ct) => await InviteAsync(await OwnerAsync(ct), Invitee, ct);

    private async Task<Invited> InviteAsync(string ownerToken, string email, CancellationToken ct)
    {
        var name = "Role " + Guid.NewGuid().ToString("N")[..8];
        var role = await PostAsync(RoleEndpoints.Route, new CreateRoleRequest(name, []), ownerToken, ct);
        role.StatusCode.ShouldBe(HttpStatusCode.Created);
        var roleId = (await role.Content.ReadFromJsonAsync<RoleResponse>(Json, ct))!.Id;
        var invite = await PostAsync(InvitationEndpoints.InviteRoute, new InviteRequest(email, [roleId], []), ownerToken, ct);
        invite.StatusCode.ShouldBe(HttpStatusCode.Created);
        var membershipId = (await invite.Content.ReadFromJsonAsync<InvitationResponse>(Json, ct))!.MembershipId;
        var link = await WaitForEmailTokenAsync(email, "You have been invited to Acme Ltd");
        Guid userId = default;
        await WithDbAsync(async db => userId = await db.TenantMemberships.Where(m => m.Id == membershipId).Select(m => m.UserId).SingleAsync(ct));
        return new Invited(ownerToken, membershipId, userId, link);
    }

    private Task<HttpResponseMessage> SendLinkRequestAsync(Kind kind, CancellationToken ct) =>
        kind == Kind.Reset ? ForgotPasswordAsync(Invitee, ct) : ResendVerificationAsync(Invitee, ct);

    private async Task<string> RequestLinkAsync(Kind kind, string email, CancellationToken ct)
    {
        var response = kind == Kind.Reset ? await ForgotPasswordAsync(email, ct) : await ResendVerificationAsync(email, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return kind == Kind.Reset ? await WaitForResetTokenAsync(email) : await WaitForVerificationTokenAsync(email);
    }

    private Task<HttpResponseMessage> RevokeAsync(Invited invited, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, InvitationEndpoints.RevokeRouteFor(invited.MembershipId));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", invited.OwnerToken);
        return Client.SendAsync(request, ct);
    }

    private async Task ShouldBeWithdrawnAsync(Invited invited, CancellationToken ct)
    {
        var accept = await PostAsync(InvitationEndpoints.AcceptRoute, new AcceptInvitationRequest(invited.Link, NewPassword), null, ct);
        accept.StatusCode.ShouldBe(HttpStatusCode.Gone);
        await WithDbAsync(async db => (await db.Users.AnyAsync(user => user.Id == invited.UserId, ct)).ShouldBeFalse());
        (await TokenCountsAsync(ct, invited.UserId)).ShouldBe((0, 0));
    }

    private async Task<(int Reset, int Verification)> TokenCountsAsync(CancellationToken ct, params Guid[] userIds)
    {
        (int, int) counts = default;
        await WithDbAsync(async db => counts = (
            await db.PasswordResetTokens.CountAsync(token => userIds.Contains(token.UserId), ct),
            await db.EmailVerificationTokens.CountAsync(token => userIds.Contains(token.UserId), ct)));
        return counts;
    }

    /// <summary>
    /// Holds <paramref name="first"/> at <paramref name="gateAt"/>, sends <paramref name="second"/>, waits until that has either
    /// finished or is waiting on the database too, and then lets both finish.
    /// </summary>
    private async Task<(HttpResponseMessage First, HttpResponseMessage Second)> RaceAsync(
        string gateAt,
        Func<Task<HttpResponseMessage>> first,
        Func<Task<HttpResponseMessage>> second,
        CancellationToken ct)
    {
        await using var gate = new NpgsqlConnection(Database.ConnectionString);
        await gate.OpenAsync(ct);
        await ExecuteAsync(
            gate,
            $"""
            CREATE FUNCTION test_gate() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN PERFORM pg_advisory_xact_lock_shared({GateKey}); IF TG_OP = 'DELETE' THEN RETURN OLD; END IF; RETURN NEW; END $$;
            CREATE TRIGGER test_gate {gateAt} FOR EACH ROW EXECUTE FUNCTION test_gate();
            SELECT pg_advisory_lock({GateKey});
            """,
            ct);

        Task<HttpResponseMessage> firstRequest;
        Task<HttpResponseMessage> secondRequest;
        try
        {
            firstRequest = first();
            await Eventually.UntilAsync(async () => await CountWaitingAsync(gate, ct) >= 1, "the first request reached the gate");
            secondRequest = second();
            await Eventually.UntilAsync(
                async () => secondRequest.IsCompleted || await CountWaitingAsync(gate, ct) >= 2,
                "the second request finished or is waiting for the first");
        }
        finally
        {
            await ExecuteAsync(gate, $"SELECT pg_advisory_unlock({GateKey});", ct);
        }

        return (await firstRequest, await secondRequest);
    }

    private static async Task<long> CountWaitingAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
