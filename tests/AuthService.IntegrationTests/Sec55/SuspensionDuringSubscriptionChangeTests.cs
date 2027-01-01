using System.Net;
using AuthService.Api.Features.Subscriptions;
using AuthService.Api.Features.Tenants;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuthService.IntegrationTests.Sec55;

/// <summary>SEC-55 (AUTH-371): subscribing and setting a seat limit do not miss a suspension that commits at the same moment.</summary>
public sealed class SuspensionDuringSubscriptionChangeTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string AdminEmail = "ops@platform.test";
    private const string OwnerEmail = "owner@acme.com";

    private readonly GatedSave _save = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services => services.ConfigureDbContext<AuthDbContext>(options => options.AddInterceptors(_save)),
    };

    [Fact]
    public async Task SEC55_Concurrency_SubscribingWaitsForASuspensionBeingSavedAndIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorldAsync(ct);

        var response = await WhileBeingSuspendedAsync(w.TenantId, () => SubscribeAsync(w, ct), ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ReadProblemAsync(response, ct)).Code.ShouldBe("tenant_suspended");
        await WithDbAsync(async db => (await db.Subscriptions.AnyAsync(ct)).ShouldBeFalse());
    }

    [Fact]
    public async Task SEC55_Concurrency_ASuspensionWaitsForASubscriptionBeingSaved()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorldAsync(ct);

        var (change, suspension) = await SuspendWhileSavingAsync(w, () => SubscribeAsync(w, ct), ct);

        change.StatusCode.ShouldBe(HttpStatusCode.Created);
        suspension.StatusCode.ShouldBe(HttpStatusCode.OK);
        await WithDbAsync(async db => (await db.Subscriptions.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(SubscriptionStatus.Active));
    }

    [Fact]
    public async Task SEC55_Concurrency_ASeatLimitWaitsForASuspensionBeingSavedAndIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorldAsync(ct);
        (await SubscribeAsync(w, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var response = await WhileBeingSuspendedAsync(w.TenantId, () => SetSeatsAsync(w, ct), ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ReadProblemAsync(response, ct)).Code.ShouldBe("tenant_suspended");
        await WithDbAsync(async db => (await db.Subscriptions.AsNoTracking().SingleAsync(ct)).MaxSeats.ShouldBe(5));
    }

    [Fact]
    public async Task SEC55_Concurrency_ASuspensionWaitsForASeatLimitBeingSaved()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorldAsync(ct);
        (await SubscribeAsync(w, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var (change, suspension) = await SuspendWhileSavingAsync(w, () => SetSeatsAsync(w, ct), ct);

        change.StatusCode.ShouldBe(HttpStatusCode.OK);
        suspension.StatusCode.ShouldBe(HttpStatusCode.OK);
        await WithDbAsync(async db => (await db.Subscriptions.AsNoTracking().SingleAsync(ct)).MaxSeats.ShouldBe(9));
    }

    [Fact]
    public async Task SEC55_Concurrency_ACallWaitingItsTurnDoesNotHoldOffASuspension()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorldAsync(ct);
        (await SubscribeAsync(w, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        // A second connection holds the subscription's turn, as an earlier call for it would.
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var earlier = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection);
        command.Parameters.AddWithValue($"subscription:{w.TenantId}:{w.Product.Id}");
        await command.ExecuteNonQueryAsync(ct);

        var seats = SetSeatsAsync(w, ct);
        var subscribing = SubscribeAsync(w, ct);
        await Eventually.UntilAsync(async () => await CountWaitingAsync(ct) >= 2, "both calls are waiting their turn");
        var suspension = await PutAsync(TenantAdminEndpoints.StatusRouteFor(w.TenantId), new { status = "Suspended", reason = "abuse" }, w.AdminToken, ct)
            .WaitAsync(TimeSpan.FromSeconds(15), ct);
        await earlier.CommitAsync(ct);

        suspension.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await seats).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await subscribing).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    private sealed record World(Guid TenantId, TestProduct Product, string AdminToken);

    private async Task<World> WorldAsync(CancellationToken ct)
    {
        var (_, adminToken) = await CreatePlatformAdminAsync(AdminEmail, ct);
        var product = await CreateActiveProductAsync(adminToken, "whatsapp-saas", ct);
        var owner = await SignUpVerifiedAsync("Acme Ltd", OwnerEmail, ct);
        return new World(owner.TenantId, product, adminToken);
    }

    private Task<HttpResponseMessage> SubscribeAsync(World w, CancellationToken ct) =>
        PostAsync(SubscriptionEndpoints.RouteFor(w.TenantId), new { maxSeats = 5 }, w.Product.ServiceToken, ct);

    private Task<HttpResponseMessage> SetSeatsAsync(World w, CancellationToken ct) =>
        PatchJsonAsync(SubscriptionEndpoints.SeatsRouteFor(w.TenantId, w.Product.Id), """{"maxSeats": 9}""", w.Product.ServiceToken, ct);

    /// <summary>Runs the request while a second connection holds the tenant row as a suspension does, then lets the suspension commit.</summary>
    private async Task<HttpResponseMessage> WhileBeingSuspendedAsync(Guid tenantId, Func<Task<HttpResponseMessage>> request, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var suspension = await connection.BeginTransactionAsync(ct);
        foreach (var sql in (string[])["SELECT 1 FROM tenants WHERE id = $1 FOR UPDATE", "UPDATE tenants SET status = 'Suspended' WHERE id = $1"])
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue(tenantId);
            await command.ExecuteNonQueryAsync(ct);
        }

        var pending = request();
        await Eventually.UntilAsync(async () => pending.IsCompleted || await CountWaitingAsync(ct) >= 1, "the request is waiting for the suspension");
        await suspension.CommitAsync(ct);
        return await pending;
    }

    /// <summary>Holds the change just before it saves, then asks the real endpoint to suspend the organisation.</summary>
    private async Task<(HttpResponseMessage Change, HttpResponseMessage Suspension)> SuspendWhileSavingAsync(
        World w, Func<Task<HttpResponseMessage>> change, CancellationToken ct)
    {
        _save.HoldNext();
        var changing = change();
        await _save.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Task<HttpResponseMessage> suspending;
        try
        {
            suspending = PutAsync(TenantAdminEndpoints.StatusRouteFor(w.TenantId), new { status = "Suspended", reason = "abuse" }, w.AdminToken, ct);
            await Eventually.UntilAsync(async () => suspending.IsCompleted || await CountWaitingAsync(ct) >= 1, "the suspension has arrived");
            suspending.IsCompleted.ShouldBeFalse("it takes its turn after the change");
        }
        finally
        {
            _save.Release();
        }

        return (await changing, await suspending);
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
            // Only the subscription's own save: background workers save too.
            if (eventData.Context!.ChangeTracker.Entries<TenantApplicationSubscription>().Any(entry => entry.State != EntityState.Unchanged)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }
}
