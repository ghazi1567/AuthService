using System.Net;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuthService.IntegrationTests.Sec46;

/// <summary>SEC-46 (AUTH-336): requests for a link that arrive together queue one email, as requests one after another do.</summary>
public sealed class OneEmailPerCooldownTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";

    private readonly GatedSave _save = new();

    protected override HarnessOptions? Options => new()
    {
        // The harness turns the cooldowns off; these tests are about them.
        Settings = new()
        {
            ["Auth:PasswordReset:RequestCooldownSeconds"] = "60",
            ["Auth:EmailVerification:ResendCooldownSeconds"] = "60",
        },
        ConfigureServices = services => services.ConfigureDbContext<AuthDbContext>(options => options.AddInterceptors(_save)),
    };

    [Fact]
    public async Task SEC46_Concurrency_SimultaneousResetRequestsQueueOneEmail()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);

        await TogetherAsync(() => ForgotPasswordAsync(Email, ct), ct);

        await WithDbAsync(async db =>
        {
            (await db.PasswordResetTokens.CountAsync(ct)).ShouldBe(1);
            (await db.EmailOutbox.CountAsync(message => message.Template == EmailTemplate.PasswordReset, ct)).ShouldBe(1);
        });
    }

    [Fact]
    public async Task SEC46_Concurrency_SimultaneousVerificationRequestsQueueOneEmail()
    {
        var ct = TestContext.Current.CancellationToken;
        (await SignUpAsync("Acme Ltd", Email, DefaultPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await WaitForVerificationTokenAsync(Email);

        // Past the cooldown that signing up started.
        await WithDbAsync(async db =>
        {
            await db.EmailVerificationTokens.ExecuteDeleteAsync(ct);
            await db.EmailOutbox.ExecuteDeleteAsync(ct);
        });

        await TogetherAsync(() => ResendVerificationAsync(Email, ct), ct);

        await WithDbAsync(async db =>
        {
            (await db.EmailVerificationTokens.CountAsync(ct)).ShouldBe(1);
            (await db.EmailOutbox.CountAsync(message => message.Template == EmailTemplate.Verification, ct)).ShouldBe(1);
        });
    }

    /// <summary>Holds the first request just before it saves, so the second arrives while nothing of the first is visible yet.</summary>
    private async Task TogetherAsync(Func<Task<HttpResponseMessage>> request, CancellationToken ct)
    {
        _save.HoldNext();
        var first = request();
        await _save.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Task<HttpResponseMessage> second;
        try
        {
            second = request();
            await Eventually.UntilAsync(async () => second.IsCompleted || await CountWaitingAsync(ct) >= 1, "the second request has arrived");
        }
        finally
        {
            _save.Release();
        }

        (await first).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await second).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    private async Task<long> CountWaitingAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private sealed class GatedSave : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Held => _held.Task;

        public void HoldNext() => Volatile.Write(ref _armed, 1);

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }
}
