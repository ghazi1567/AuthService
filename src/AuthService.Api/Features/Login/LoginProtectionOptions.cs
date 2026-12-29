namespace AuthService.Api.Features.Login;

/// <summary>Settings that protect login against password guessing (TEN-12), bound from <c>Auth:LoginProtection</c>.</summary>
public sealed class LoginProtectionOptions
{
    public const string SectionName = "Auth:LoginProtection";

    /// <summary>More attempts than this in effect turns the lockout off (SEC-30).</summary>
    public const int MaxMaxFailedAttempts = 100;

    /// <summary>A longer lock than one day is practically permanent, and anyone who knows an email address can cause it (SEC-30).</summary>
    public const int MaxLockoutMinutes = 1440;

    /// <summary>Wrong passwords in a row after which the account is locked. 5 (TEN-12).</summary>
    public int MaxFailedAttempts { get; set; } = 5;

    /// <summary>How long a locked account stays locked. 15 minutes (TEN-12).</summary>
    public int LockoutMinutes { get; set; } = 15;

    /// <summary>How many login requests one IP address may make per window before it gets 429, across all accounts.</summary>
    public int IpLimit { get; set; } = 20;

    public int IpWindowMinutes { get; set; } = 1;

    /// <summary>
    /// Reasons the lockout settings are unusable, so a bad value stops the deployment. The per-IP limit and window are checked with the
    /// other rate limits, by <c>RateLimitPolicies.Problems</c>.
    /// </summary>
    public IEnumerable<string> Problems()
    {
        if (MaxFailedAttempts < 1)
        {
            yield return $"{SectionName}:{nameof(MaxFailedAttempts)} is {MaxFailedAttempts}, which must be at least 1.";
        }

        if (MaxFailedAttempts > MaxMaxFailedAttempts)
        {
            yield return $"{SectionName}:{nameof(MaxFailedAttempts)} is {MaxFailedAttempts}, which must be at most {MaxMaxFailedAttempts}.";
        }

        if (LockoutMinutes < 1)
        {
            yield return $"{SectionName}:{nameof(LockoutMinutes)} is {LockoutMinutes}, which must be at least 1.";
        }

        if (LockoutMinutes > MaxLockoutMinutes)
        {
            yield return $"{SectionName}:{nameof(LockoutMinutes)} is {LockoutMinutes}, which must be at most {MaxLockoutMinutes}.";
        }
    }
}
