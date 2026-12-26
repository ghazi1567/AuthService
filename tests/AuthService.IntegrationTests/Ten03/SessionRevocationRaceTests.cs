using System.Net;
using System.Net.Http.Json;
using AuthService.Api.Features.Login;
using AuthService.Api.Features.Logout;
using AuthService.Api.Features.Refresh;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuthService.IntegrationTests.Ten03;

/// <summary>
/// SEC-01 (AUTH-288): ending sessions must also stop a refresh or sign-in that is already in progress. Each test holds one
/// request at a chosen point, sends the second one, and only then lets the first go, so the race happens every time.
/// </summary>
public sealed class SessionRevocationRaceTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";
    private const string NewPassword = "a brand new passphrase";
    private const int GateKey = 288;

    private readonly GatedPasswordHasher _hasher = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services => services.AddSingleton<IPasswordHasher<User>>(_hasher),
    };

    [Fact]
    public async Task TEN10_Concurrency_AResetAlsoEndsTheSessionOfARefreshAlreadyInProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var login = await LoginForTokensAsync(Email, ct);
        var link = await RequestResetLinkAsync(ct);

        var (refresh, reset) = await RaceAtTokenInsertAsync(
            () => RefreshAsync(login.RefreshToken, ct),
            () => ResetPasswordAsync(link, NewPassword, ct),
            ct);

        reset.StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldBeSignedOutAsync(refresh, ct);
    }

    [Fact]
    public async Task TEN04_Concurrency_LogoutAlsoEndsTheSessionOfARefreshAlreadyInProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var login = await LoginForTokensAsync(Email, ct);

        var (refresh, logout) = await RaceAtTokenInsertAsync(
            () => RefreshAsync(login.RefreshToken, ct),
            () => Client.PostAsJsonAsync(LogoutEndpoints.Route, new { refreshToken = login.RefreshToken }, ct),
            ct);

        logout.IsSuccessStatusCode.ShouldBeTrue();
        await ShouldBeSignedOutAsync(refresh, ct);
    }

    [Fact]
    public async Task TEN03_Concurrency_AReplayedTokenAlsoEndsTheSessionOfARefreshAlreadyInProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var login = await LoginForTokensAsync(Email, ct);
        var current = (await (await RefreshAsync(login.RefreshToken, ct)).Content.ReadFromJsonAsync<RefreshResponse>(Json, ct))!;

        var (refresh, replay) = await RaceAtTokenInsertAsync(
            () => RefreshAsync(current.RefreshToken, ct),
            () => RefreshAsync(login.RefreshToken, ct),
            ct);

        replay.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await ShouldBeSignedOutAsync(refresh, ct);
    }

    [Fact]
    public async Task TEN10_Concurrency_AResetAlsoEndsTheSessionOfASignInAlreadyBeingSaved()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var link = await RequestResetLinkAsync(ct);

        var (login, reset) = await RaceAtTokenInsertAsync(
            () => LoginAsync(Email, DefaultPassword, ct),
            () => ResetPasswordAsync(link, NewPassword, ct),
            ct);

        reset.StatusCode.ShouldBe(HttpStatusCode.OK);
        login.StatusCode.ShouldBe(HttpStatusCode.OK, "it was first, so it succeeds and the reset then ends its session");
        var tokens = (await login.Content.ReadFromJsonAsync<LoginResponse>(Json, ct))!;
        (await RefreshAsync(tokens.RefreshToken, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TEN02_Concurrency_SignInWithAPasswordResetWhileItWasBeingCheckedIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var link = await RequestResetLinkAsync(ct);

        _hasher.HoldNextVerification();
        var signingIn = LoginAsync(Email, DefaultPassword, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            (await ResetPasswordAsync(link, NewPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            _hasher.Release();
        }

        var response = await signingIn;

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ReadProblemAsync(response, ct)).Code.ShouldBe("invalid_credentials");
        await WithDbAsync(async db =>
        {
            (await db.RefreshTokens.CountAsync(ct)).ShouldBe(0, "the old password must not open a session");
            (await db.AuditEntries.CountAsync(entry => entry.Detail == "password_changed", ct)).ShouldBe(1);
        });
    }

    private async Task<string> RequestResetLinkAsync(CancellationToken ct)
    {
        (await ForgotPasswordAsync(Email, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return await WaitForResetTokenAsync(Email);
    }

    /// <summary>A refresh that was answered with a token must not leave that token usable.</summary>
    private async Task ShouldBeSignedOutAsync(HttpResponseMessage refresh, CancellationToken ct)
    {
        if (refresh.StatusCode == HttpStatusCode.OK)
        {
            var tokens = (await refresh.Content.ReadFromJsonAsync<RefreshResponse>(Json, ct))!;
            (await RefreshAsync(tokens.RefreshToken, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await WithDbAsync(async db =>
            (await db.RefreshTokens.CountAsync(token => token.RevokedAt == null, ct)).ShouldBe(0, "no token may outlive the session"));
    }

    /// <summary>
    /// Holds <paramref name="first"/> just before it saves its new refresh token, sends <paramref name="second"/>, waits until
    /// that has either finished or is waiting on the database too, and then lets both finish.
    /// </summary>
    private async Task<(HttpResponseMessage First, HttpResponseMessage Second)> RaceAtTokenInsertAsync(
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
            $$ BEGIN PERFORM pg_advisory_xact_lock_shared({GateKey}); RETURN NEW; END $$;
            CREATE TRIGGER test_gate BEFORE INSERT ON refresh_tokens FOR EACH ROW EXECUTE FUNCTION test_gate();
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

    /// <summary>The real hasher, which can be told to pause after its next check so that something else can happen meanwhile.</summary>
    private sealed class GatedPasswordHasher : IPasswordHasher<User>
    {
        private readonly PasswordHasher<User> _inner = new();
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Held => _held.Task;

        public void HoldNextVerification() => Volatile.Write(ref _armed, 1);

        public void Release() => _release.Set();

        public string HashPassword(User user, string password) => _inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
        {
            var result = _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                _release.Wait(TimeSpan.FromSeconds(30));
            }

            return result;
        }
    }
}
