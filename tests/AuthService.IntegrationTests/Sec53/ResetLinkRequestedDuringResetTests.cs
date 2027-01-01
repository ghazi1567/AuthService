using System.Net;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuthService.IntegrationTests.Sec53;

/// <summary>SEC-53 (AUTH-369): a reset link requested while a password reset runs does not outlive the old password.</summary>
public sealed class ResetLinkRequestedDuringResetTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";

    private readonly GatedSave _save = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services => services.ConfigureDbContext<AuthDbContext>(options => options.AddInterceptors(_save)),
    };

    [Fact]
    public async Task SEC53_Concurrency_ALinkRequestedWhileAResetRunsCannotBeUsedAfterwards()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var olderLink = await ResetLinkAsync(1, ct);

        // The request is held just before it saves, so nothing of its link is visible to the reset.
        _save.HoldNext();
        var requesting = ForgotPasswordAsync(Email, ct);
        await _save.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Task<HttpResponseMessage> resetting;
        try
        {
            resetting = ResetPasswordAsync(olderLink, "chosen through the older link", ct);
            await Eventually.UntilAsync(async () => resetting.IsCompleted || await CountWaitingAsync(ct) >= 1, "the reset has reached the account");
        }
        finally
        {
            _save.Release();
        }

        (await requesting).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await resetting).StatusCode.ShouldBe(HttpStatusCode.OK);
        var linkRequestedMeanwhile = await WaitForResetTokenAsync(Email, nth: 2);

        (await ResetPasswordAsync(linkRequestedMeanwhile, "chosen through the newer link", ct)).StatusCode.ShouldBe(HttpStatusCode.Gone);
        await WithDbAsync(async db => (await db.PasswordResetTokens.CountAsync(token => token.UsedAt == null, ct)).ShouldBe(0));

        var laterLink = await ResetLinkAsync(3, ct);
        (await ResetPasswordAsync(laterLink, "chosen through a later link", ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SEC53_AResetLeavesAnExpiredLinkToCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        await ResetLinkAsync(1, ct);
        var expired = Guid.Empty;
        await WithDbAsync(async db =>
        {
            expired = (await db.PasswordResetTokens.AsNoTracking().SingleAsync(ct)).Id;
            await db.PasswordResetTokens.ExecuteUpdateAsync(
                setters => setters.SetProperty(token => token.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)), ct);
        });

        (await ResetPasswordAsync(await ResetLinkAsync(2, ct), "chosen through the live link", ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await WithDbAsync(async db => (await db.PasswordResetTokens.AsNoTracking().SingleAsync(token => token.Id == expired, ct)).UsedAt.ShouldBeNull());
    }

    private async Task<string> ResetLinkAsync(int nth, CancellationToken ct)
    {
        (await ForgotPasswordAsync(Email, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return await WaitForResetTokenAsync(Email, nth: nth);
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
            // Only the link request's own save: background workers save too.
            if (eventData.Context!.ChangeTracker.Entries<PasswordResetToken>().Any(entry => entry.State == EntityState.Added)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }
}
