namespace AuthService.Api.RateLimiting;

/// <summary>Where the rate-limit counters are kept (PLT-04), bound from <c>Auth:RateLimit</c>.</summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "Auth:RateLimit";

    public const string Postgres = "Postgres";

    public const string Memory = "Memory";

    /// <summary>The longest interval between cleanups: one day (SEC-27). Far larger values overflow the timer.</summary>
    public const int MaxCleanupSeconds = 86_400;

    /// <summary>
    /// <c>Postgres</c> (the default): counters shared by every instance, in the service's own database. <c>Memory</c>: counters in
    /// each process, for development, tests and a single instance.
    /// </summary>
    public string Store { get; set; } = Postgres;

    /// <summary>How often counters whose windows are over are removed.</summary>
    public int CleanupSeconds { get; set; } = 60;

    // The limits below are for the endpoints that have no feature options of their own (SEC-04). They are set above what the web console
    // or a product normally does. A deployment that has not listed its proxy counts every visitor as one address.

    /// <summary>Token refreshes one address may make per window.</summary>
    public int RefreshIpLimit { get; set; } = 600;

    public int RefreshIpWindowMinutes { get; set; } = 1;

    /// <summary>Logouts one address may make per window.</summary>
    public int LogoutIpLimit { get; set; } = 300;

    public int LogoutIpWindowMinutes { get; set; } = 1;

    /// <summary>Email verification links one address may use per window.</summary>
    public int VerifyEmailIpLimit { get; set; } = 30;

    public int VerifyEmailIpWindowMinutes { get; set; } = 1;

    /// <summary>Invitation acceptances one address may try per window.</summary>
    public int AcceptInvitationIpLimit { get; set; } = 30;

    public int AcceptInvitationIpWindowMinutes { get; set; } = 1;

    /// <summary>Organisations one person may create per window.</summary>
    public int CreateTenantUserLimit { get; set; } = 10;

    public int CreateTenantUserWindowMinutes { get; set; } = 60;

    /// <summary>Invitations one person may send per window.</summary>
    public int InviteUserLimit { get; set; } = 100;

    public int InviteUserWindowMinutes { get; set; } = 10;

    /// <summary>API keys one product may have validated per window.</summary>
    public int ApiKeyValidationProductLimit { get; set; } = 6000;

    public int ApiKeyValidationProductWindowMinutes { get; set; } = 1;

    public bool UsesPostgres => string.Equals(Store, Postgres, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reasons the settings are unusable, so a typo stops the deployment instead of quietly using the wrong store.</summary>
    public IEnumerable<string> Problems()
    {
        if (!UsesPostgres && !string.Equals(Store, Memory, StringComparison.OrdinalIgnoreCase))
        {
            yield return $"Auth:RateLimit:Store is '{Store}', which must be '{Postgres}' or '{Memory}'.";
        }

        if (CleanupSeconds < 1)
        {
            yield return "Auth:RateLimit:CleanupSeconds must be at least 1.";
        }

        if (CleanupSeconds > MaxCleanupSeconds)
        {
            yield return $"Auth:RateLimit:CleanupSeconds is {CleanupSeconds}, which must be at most {MaxCleanupSeconds}.";
        }
    }
}
