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
        direct.MessageText.ShouldContain("append-only", Case.Insensitive);

        (await new AuditRetention(app, Microsoft.Extensions.Options.Options.Create(new AuditOptions())).PurgeAsync(DateTimeOffset.UtcNow, ct)).ShouldBe(1);

        var metrics = new AuthMetrics();
        var cleanup = new DataCleanup(app, Microsoft.Extensions.Options.Options.Create(new CleanupOptions()), metrics, NullLogger<DataCleanup>.Instance);
        await Should.NotThrowAsync(() => cleanup.RunAsync(DateTimeOffset.UtcNow, ct));
    }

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
