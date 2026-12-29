using System.Net;
using System.Net.Http.Json;
using AuthService.Api.Features.Audit;
using AuthService.Api.Features.Cleanup;
using AuthService.Api.Features.Login;
using AuthService.Api.Features.Refresh;
using AuthService.Api.Features.Signup;
using AuthService.Api.Observability;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace AuthService.IntegrationTests.Plt09;

/// <summary>
/// SEC-12 (AUTH-299): the role the API runs as, made by the same <c>deploy/db-roles.sql</c> the compose stack runs. Each test
/// applies it to its own migrated database and then connects as <c>auth_app</c>.
/// </summary>
public sealed class DatabaseRoleTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string InsufficientPrivilege = "42501";

    // Made up for each run; the role lives only in the throwaway container.
    private static readonly string RolePassword = Guid.NewGuid().ToString("N");

    [Fact]
    public async Task PLT09_TheApiSignsPeopleUpAndInWithTheRestrictedRole()
    {
        var ct = TestContext.Current.CancellationToken;
        await ApplyRolesAsync(ct);
        await ApplyRolesAsync(ct); // every deployment runs it again

        await using var api = new AuthApiFactory(
            AppConnectionString(),
            new HarnessOptions { Settings = { ["Auth:RateLimit:Store"] = "Postgres" } },
            new CapturingLoggerProvider());
        using var client = api.CreateClient();

        (await client.GetAsync("/health/ready", ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(SignupEndpoints.Route, new { tenantName = "Acme Ltd", email = "owner@acme.com", password = DefaultPassword }, ct))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
        await WithDbAsync(db => db.Users.ExecuteUpdateAsync(setters => setters.SetProperty(user => user.EmailVerifiedAt, DateTimeOffset.UtcNow), ct));
        var login = await client.PostAsJsonAsync(LoginEndpoints.Route, new { email = "owner@acme.com", password = DefaultPassword }, ct);
        login.StatusCode.ShouldBe(HttpStatusCode.OK);
        var tokens = (await login.Content.ReadFromJsonAsync<LoginResponse>(Json, ct))!;
        (await client.PostAsJsonAsync(RefreshEndpoints.Route, new { refreshToken = tokens.RefreshToken }, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("ALTER TABLE users ADD COLUMN extra int")]
    [InlineData("DROP TRIGGER audit_entries_append_only ON audit_entries")]
    [InlineData("ALTER TABLE audit_entries DISABLE TRIGGER ALL")]
    [InlineData("UPDATE audit_entries SET detail = 'changed'")]
    [InlineData("DELETE FROM audit_entries")]
    [InlineData("SELECT set_config('auth.audit_purge', 'on', false); DELETE FROM audit_entries")]
    [InlineData("INSERT INTO audit_entries (id, occurred_at, action, actor_type) VALUES (gen_random_uuid(), now(), 'x', 'Anonymous') ON CONFLICT (id) DO UPDATE SET action = 'y'")]
    [InlineData("TRUNCATE audit_entries")]
    [InlineData("CREATE TABLE extra (id int)")]
    [InlineData("SET session_replication_role = replica")]
    [InlineData("DELETE FROM \"__EFMigrationsHistory\"")]
    public async Task PLT09_TheRestrictedRoleCannotChangeTheSchemaOrAnAuditEntry(string statement)
    {
        var ct = TestContext.Current.CancellationToken;
        await ApplyRolesAsync(ct);

        var refused = await Should.ThrowAsync<PostgresException>(() => PostgresContainerFixture.ExecuteAsync(AppConnectionString(), statement, ct));

        refused.SqlState.ShouldBe(InsufficientPrivilege, refused.MessageText);
    }

    [Theory]
    [InlineData("")]
    [InlineData("change-me-too")]
    [InlineData(null)] // the owner's password
    public async Task PLT09_AnUnsafePasswordForTheRestrictedRoleIsRefused(string? password)
    {
        var (exitCode, error) = await RunScriptAsync(password ?? OwnerPassword, TestContext.Current.CancellationToken);

        exitCode.ShouldNotBe(0);
        error.ShouldContain("APP_DB_PASSWORD");
    }

    [Fact]
    public async Task PLT09_RetentionAndCleanupStillWorkWithTheRestrictedRoleAndOnlyRetentionRemovesAuditEntries()
    {
        var ct = TestContext.Current.CancellationToken;
        await ApplyRolesAsync(ct);
        var old = DateTimeOffset.UtcNow.AddDays(-400);
        await WithDbAsync(async db =>
        {
            db.AuditEntries.Add(new AuditEntry { Id = Guid.CreateVersion7(), OccurredAt = old, ActorType = AuditActorType.Anonymous, Action = AuditActions.LoginFailed });
            await db.SaveChangesAsync(ct);
        });
        await using var app = AuthDbContextRegistration.CreateAuthDbContext(AppConnectionString());

        var direct = await Should.ThrowAsync<PostgresException>(() => app.AuditEntries.ExecuteDeleteAsync(ct));
        direct.SqlState.ShouldBe(InsufficientPrivilege, direct.MessageText);

        (await new AuditRetention(app, Microsoft.Extensions.Options.Options.Create(new AuditOptions())).PurgeAsync(DateTimeOffset.UtcNow, ct)).ShouldBe(1);

        var metrics = new AuthMetrics();
        var cleanup = new DataCleanup(app, Microsoft.Extensions.Options.Options.Create(new CleanupOptions()), metrics, NullLogger<DataCleanup>.Instance);
        await Should.NotThrowAsync(() => cleanup.RunAsync(DateTimeOffset.UtcNow, ct));
    }

    [Theory]
    [InlineData("now() + interval '10 years'")]
    [InlineData("now()")]
    [InlineData("'infinity'")]
    [InlineData("NULL")]
    public async Task SEC28_ThePurgeFunctionRemovesNothingNewerThan30DaysWhateverItIsPassed(string olderThan)
    {
        var ct = TestContext.Current.CancellationToken;
        await ApplyRolesAsync(ct);
        await AddEntriesAsync(ct, ("test.yesterday", 1), ("test.29_days", 29), ("test.31_days", 31));

        await PostgresContainerFixture.ExecuteAsync(AppConnectionString(), $"SELECT public.purge_audit_entries({olderThan})", ct);

        // A null removes nothing at all.
        string[] expected = olderThan == "NULL" ? ["test.29_days", "test.31_days", "test.yesterday"] : ["test.29_days", "test.yesterday"];
        await WithDbAsync(async db =>
            (await db.AuditEntries.Where(entry => entry.Action.StartsWith("test.")).Select(entry => entry.Action).ToListAsync(ct))
                .Order(StringComparer.Ordinal).ShouldBe(expected));
    }

    [Fact]
    public async Task SEC28_TheCallersTimeZoneDoesNotMoveThe30DayFloor()
    {
        var ct = TestContext.Current.CancellationToken;
        await ApplyRolesAsync(ct);
        await AddEntriesAsync(ct, ("test.20_days", 20), ("test.31_days", 31));

        // Any role may set this. Its two offsets are 334 hours apart, and it changes over about 22 days ago, so "30 days before now"
        // counted in this zone is only about 16 days back. The change-over days are taken from today, or the zone would miss most of the year.
        var today = DateTime.UtcNow.Date;
        var zone = $"AAA+167BBB-167,J{JulianDay(today.AddDays(-22))},J{JulianDay(today.AddDays(28))}";

        await using var connection = new NpgsqlConnection(AppConnectionString());
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand($"SET TimeZone = '{zone}'", connection);
        await command.ExecuteNonQueryAsync(ct);

        command.CommandText = "SELECT (extract(epoch FROM now() - (now() - interval '30 days')) / 86400)::float8";
        ((double)(await command.ExecuteScalarAsync(ct))!).ShouldBeLessThan(20, "the zone no longer shortens 30 days, so this test proves nothing");

        command.CommandText = "SELECT public.purge_audit_entries(now())";
        await command.ExecuteNonQueryAsync(ct);

        await WithDbAsync(async db =>
            (await db.AuditEntries.Where(entry => entry.Action.StartsWith("test.")).Select(entry => entry.Action).ToListAsync(ct))
                .ShouldBe(["test.20_days"]));
    }

    // A "J" day in a time zone rule counts 1 to 365 and never counts 29 February, which is taken as 1 March.
    private static int JulianDay(DateTime date)
    {
        var day = date is { Month: 2, Day: 29 } ? date.AddDays(1) : date;
        return new DateTime(2001, day.Month, day.Day, 0, 0, 0, DateTimeKind.Utc).DayOfYear;
    }

    [Theory]
    [InlineData(true)] // as after a restore with --no-privileges, which leaves the function open to everyone until the script runs
    [InlineData(false)] // as the migration leaves it, before the script has run
    public async Task SEC28_OnlyTheRestrictedRoleMayRunThePurgeFunction(bool openedThenScriptRun)
    {
        var ct = TestContext.Current.CancellationToken;

        if (openedThenScriptRun)
        {
            await PostgresContainerFixture.ExecuteAsync(Database.ConnectionString, "GRANT EXECUTE ON FUNCTION public.purge_audit_entries(timestamptz) TO PUBLIC", ct);
            await ApplyRolesAsync(ct);
        }

        var other = $"other_{Guid.NewGuid():N}";
        await PostgresContainerFixture.ExecuteAsync(Database.ConnectionString, $"CREATE ROLE {other} LOGIN PASSWORD '{RolePassword}'", ct);
        var connection = new NpgsqlConnectionStringBuilder(Database.ConnectionString) { Username = other, Password = RolePassword, Pooling = false }.ConnectionString;
        try
        {
            var refused = await Should.ThrowAsync<PostgresException>(() =>
                PostgresContainerFixture.ExecuteAsync(connection, "SELECT public.purge_audit_entries(now())", ct));

            refused.SqlState.ShouldBe(InsufficientPrivilege, refused.MessageText);
        }
        finally
        {
            await PostgresContainerFixture.ExecuteAsync(Database.ConnectionString, $"DROP ROLE {other}", ct);
        }
    }

    [Fact]
    public async Task SEC28_ARetentionShorterThanTheDatabaseAllowsStopsTheService()
    {
        var failure = await Should.ThrowAsync<Exception>(() => AuthApiHarness.CreateAsync(
            Postgres, TestContext.Current.CancellationToken, new HarnessOptions { Settings = new() { ["Auth:Audit:RetentionDays"] = "29" } }));

        var messages = new List<string>();
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            messages.Add(inner.Message);
        }

        string.Join(" | ", messages).ShouldContain("Auth:Audit:RetentionDays is 29, which must be at least 30.");
        new AuditOptions { RetentionDays = 30 }.Problems().ShouldBeEmpty();
    }

    private Task AddEntriesAsync(CancellationToken ct, params (string Action, int DaysOld)[] entries) => WithDbAsync(async db =>
    {
        db.AuditEntries.AddRange(entries.Select(entry => new AuditEntry
        {
            Id = Guid.CreateVersion7(),
            OccurredAt = DateTimeOffset.UtcNow.AddDays(-entry.DaysOld),
            ActorType = AuditActorType.Anonymous,
            Action = entry.Action,
        }));
        await db.SaveChangesAsync(ct);
    });

    [Fact]
    public async Task PLT09_ATableAddedByALaterMigrationCanBeUsedByTheRestrictedRole()
    {
        var ct = TestContext.Current.CancellationToken;
        await ApplyRolesAsync(ct);
        await PostgresContainerFixture.ExecuteAsync(Database.ConnectionString, "CREATE TABLE added_later (id int)", ct);

        await Should.NotThrowAsync(() => PostgresContainerFixture.ExecuteAsync(
            AppConnectionString(), "INSERT INTO added_later VALUES (1); UPDATE added_later SET id = 2; DELETE FROM added_later", ct));
    }

    private string AppConnectionString() =>
        new NpgsqlConnectionStringBuilder(Database.ConnectionString) { Username = "auth_app", Password = RolePassword }.ConnectionString;

    private async Task ApplyRolesAsync(CancellationToken ct)
    {
        var (exitCode, error) = await RunScriptAsync(RolePassword, ct);
        exitCode.ShouldBe(0, error);
    }

    private Task<(long? ExitCode, string Error)> RunScriptAsync(string appPassword, CancellationToken ct) => Postgres.RunPsqlScriptAsync(
        Database.Name,
        File.ReadAllBytes(RepositoryFile("deploy/db-roles.sql")),
        new Dictionary<string, string> { ["APP_DB_PASSWORD"] = appPassword, ["PGPASSWORD"] = OwnerPassword },
        ct);

    private string OwnerPassword => new NpgsqlConnectionStringBuilder(Postgres.AdminConnectionString).Password!;

    private static string RepositoryFile(string relative)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, relative)))
        {
            folder = folder.Parent;
        }

        return Path.Combine((folder ?? throw new FileNotFoundException(relative)).FullName, relative);
    }
}
