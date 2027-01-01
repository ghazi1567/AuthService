using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using AuthService.Api.Common;
using AuthService.Api.Features.ApiKeys;
using AuthService.Api.Features.BuiltIn;
using AuthService.Api.Features.Applications;
using AuthService.Api.Features.EmailVerification;
using AuthService.Api.Features.Invitations;
using AuthService.Api.Features.Login;
using AuthService.Api.Features.Logout;
using AuthService.Api.Features.PasswordReset;
using AuthService.Api.Features.Refresh;
using AuthService.Api.Features.Tenants;
using AuthService.Api.Features.TokenExchange;
using AuthService.Api.Tokens;
using Microsoft.Extensions.Options;

namespace AuthService.Api.RateLimiting;

/// <summary>Marks an endpoint as limited by the named policy. Read by <see cref="SharedRateLimitMiddleware"/>.</summary>
public sealed record SharedRateLimitMetadata(string Policy);

public static class SharedRateLimitExtensions
{
    /// <summary>Limits an endpoint by a named policy (see <see cref="RateLimitPolicies"/>), counted in the configured store.</summary>
    public static TBuilder RequireSharedRateLimit<TBuilder>(this TBuilder builder, string policy)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new SharedRateLimitMetadata(policy));
}

/// <summary>What a policy says about one request: whose counter it is, how many uses are allowed and over how long.</summary>
public readonly record struct RateLimitRule(string Key, int Limit, TimeSpan Window);

/// <summary>
/// The limits, one per policy (TEN-12, TEN-10, APP-05, TOK-05, TEN-11). Settings are read once, when <see cref="Problems"/>
/// checks them at startup. Behind a proxy, list the proxy in <c>Auth:Proxy</c> so the address is the client's. An IPv6
/// client is counted by its /64 (SEC-02).
///
/// <para>
/// When the store cannot be reached no limit fails open. Each of these endpoints needs the same database the counters live in, so a
/// store that is down means the endpoint could not have worked anyway, and letting requests through unlimited would only help an
/// attacker who can make the store fail. They are refused with 503 instead (decision 0008).
/// </para>
/// </summary>
public static class RateLimitPolicies
{
    /// <summary>The longest window: one day (SEC-27). Far larger values overflow the in-memory store, so nobody is
    /// limited, or in PostgreSQL lock a caller out for years.</summary>
    public const int MaxWindowMinutes = 1440;

    public static RateLimitRule Resolve(string policy, HttpContext httpContext)
    {
        var services = httpContext.RequestServices;
        var address = AddressPartition(httpContext.Connection.RemoteIpAddress);

        switch (policy)
        {
            // Login is limited per IP address across all accounts (TEN-12); per-account protection is the lockout in LoginService.
            case LoginEndpoints.RateLimitPolicy:
                var login = services.GetRequiredService<IOptions<LoginProtectionOptions>>().Value;
                return Rule(policy, address, login.IpLimit, login.IpWindowMinutes);

            // Asking for and using password reset links are limited per IP address, each with its own counter (SEC-04).
            case PasswordResetEndpoints.ForgotRateLimitPolicy:
            case PasswordResetEndpoints.ResetRateLimitPolicy:
                var reset = services.GetRequiredService<IOptions<PasswordResetOptions>>().Value;
                return Rule(policy, address, reset.IpLimit, reset.IpWindowMinutes);

            // Service-token requests are limited per IP address across all products.
            case ServiceTokenEndpoints.RateLimitPolicy:
                var token = services.GetRequiredService<IOptions<ApplicationCredentialOptions>>().Value;
                return Rule(policy, address, token.TokenIpLimit, token.TokenIpWindowMinutes);

            // Token exchange is limited per signed-in person, so one looping client cannot starve the database for everyone else (and a
            // person is not penalised for sharing an address). Authentication runs before the limiter; a caller with no identity token
            // is limited per IP address instead, so a product holding a person's product token cannot use up their budget (SEC-39).
            case TokenExchangeEndpoints.RateLimitPolicy:
                var exchange = services.GetRequiredService<IOptions<TokenExchangeOptions>>().Value;
                return Rule(policy, IdentityPersonOrAddress(httpContext, address), exchange.UserLimit, exchange.UserWindowMinutes);

            case EmailVerificationEndpoints.ResendRateLimitPolicy:
                var resend = services.GetRequiredService<IOptions<EmailVerificationOptions>>().Value;
                return Rule(policy, address, resend.ResendIpLimit, resend.ResendIpWindowMinutes);

            case RefreshEndpoints.RateLimitPolicy:
                var refresh = Limits(services);
                return Rule(policy, address, refresh.RefreshIpLimit, refresh.RefreshIpWindowMinutes);

            case LogoutEndpoints.RateLimitPolicy:
                var logout = Limits(services);
                return Rule(policy, address, logout.LogoutIpLimit, logout.LogoutIpWindowMinutes);

            case EmailVerificationEndpoints.VerifyRateLimitPolicy:
                var verify = Limits(services);
                return Rule(policy, address, verify.VerifyEmailIpLimit, verify.VerifyEmailIpWindowMinutes);

            case InvitationEndpoints.AcceptRateLimitPolicy:
                var accept = Limits(services);
                return Rule(policy, address, accept.AcceptInvitationIpLimit, accept.AcceptInvitationIpWindowMinutes);

            // These two, like token exchange, count by person only for the kind of token the endpoint accepts, so a product holding a person's
            // product token cannot use up their budget with calls that authorization will refuse.

            // Per person, not per organisation: the limiter runs before authorization, so a shared counter would let a member who may
            // not invite use up the budget of the members who may.
            case InvitationEndpoints.InviteRateLimitPolicy:
                var invite = Limits(services);
                var inviter = httpContext.User.HasClaim("aud", BuiltInApplication.Audience) ? PersonOrAddress(httpContext, address) : $"ip:{address}";
                return Rule(policy, inviter, invite.InviteUserLimit, invite.InviteUserWindowMinutes);

            case CreateTenantEndpoints.RateLimitPolicy:
                var create = Limits(services);
                return Rule(policy, IdentityPersonOrAddress(httpContext, address), create.CreateTenantUserLimit, create.CreateTenantUserWindowMinutes);

            // Per product, once its service token has been verified: products call from a few addresses. Anything else is refused by
            // authorization and counted by address, so it cannot use up a product's budget.
            case ApiKeyEndpoints.ValidateRateLimitPolicy:
                var keys = Limits(services);
                var product = IsServiceToken(httpContext.User) && httpContext.User.GetApplicationId() is { } applicationId
                    ? $"product:{applicationId}"
                    : $"ip:{address}";
                return Rule(policy, product, keys.ApiKeyValidationProductLimit, keys.ApiKeyValidationProductWindowMinutes);

            default:
                throw new InvalidOperationException($"There is no rate-limit policy called '{policy}'.");
        }
    }

    /// <summary>
    /// Reasons the limits are unusable (SEC-02). A limit below 1 refuses everyone, and a window below 1 minute is over at once, so
    /// nobody is limited; either stops the deployment instead, as does a window above <see cref="MaxWindowMinutes"/> (SEC-27). Every
    /// setting that <see cref="Resolve"/> reads belongs here too.
    /// </summary>
    public static IEnumerable<string> Problems(IServiceProvider services)
    {
        var login = services.GetRequiredService<IOptions<LoginProtectionOptions>>().Value;
        var reset = services.GetRequiredService<IOptions<PasswordResetOptions>>().Value;
        var token = services.GetRequiredService<IOptions<ApplicationCredentialOptions>>().Value;
        var exchange = services.GetRequiredService<IOptions<TokenExchangeOptions>>().Value;
        var resend = services.GetRequiredService<IOptions<EmailVerificationOptions>>().Value;

        var limits = Limits(services);
        (string Setting, int Value)[] otherLimits =
        [
            Setting(nameof(limits.RefreshIpLimit), limits.RefreshIpLimit),
            Setting(nameof(limits.LogoutIpLimit), limits.LogoutIpLimit),
            Setting(nameof(limits.VerifyEmailIpLimit), limits.VerifyEmailIpLimit),
            Setting(nameof(limits.AcceptInvitationIpLimit), limits.AcceptInvitationIpLimit),
            Setting(nameof(limits.CreateTenantUserLimit), limits.CreateTenantUserLimit),
            Setting(nameof(limits.InviteUserLimit), limits.InviteUserLimit),
            Setting(nameof(limits.ApiKeyValidationProductLimit), limits.ApiKeyValidationProductLimit),
        ];
        (string Setting, int Value)[] otherWindows =
        [
            Setting(nameof(limits.RefreshIpWindowMinutes), limits.RefreshIpWindowMinutes),
            Setting(nameof(limits.LogoutIpWindowMinutes), limits.LogoutIpWindowMinutes),
            Setting(nameof(limits.VerifyEmailIpWindowMinutes), limits.VerifyEmailIpWindowMinutes),
            Setting(nameof(limits.AcceptInvitationIpWindowMinutes), limits.AcceptInvitationIpWindowMinutes),
            Setting(nameof(limits.CreateTenantUserWindowMinutes), limits.CreateTenantUserWindowMinutes),
            Setting(nameof(limits.InviteUserWindowMinutes), limits.InviteUserWindowMinutes),
            Setting(nameof(limits.ApiKeyValidationProductWindowMinutes), limits.ApiKeyValidationProductWindowMinutes),
        ];

        (string Setting, int Value)[] settings =
        [
            ($"{LoginProtectionOptions.SectionName}:{nameof(login.IpLimit)}", login.IpLimit),
            ($"{LoginProtectionOptions.SectionName}:{nameof(login.IpWindowMinutes)}", login.IpWindowMinutes),
            ($"{PasswordResetOptions.SectionName}:{nameof(reset.IpLimit)}", reset.IpLimit),
            ($"{PasswordResetOptions.SectionName}:{nameof(reset.IpWindowMinutes)}", reset.IpWindowMinutes),
            ($"{ApplicationCredentialOptions.SectionName}:{nameof(token.TokenIpLimit)}", token.TokenIpLimit),
            ($"{ApplicationCredentialOptions.SectionName}:{nameof(token.TokenIpWindowMinutes)}", token.TokenIpWindowMinutes),
            ($"{TokenExchangeOptions.SectionName}:{nameof(exchange.UserLimit)}", exchange.UserLimit),
            ($"{TokenExchangeOptions.SectionName}:{nameof(exchange.UserWindowMinutes)}", exchange.UserWindowMinutes),
            ($"{EmailVerificationOptions.SectionName}:{nameof(resend.ResendIpLimit)}", resend.ResendIpLimit),
            ($"{EmailVerificationOptions.SectionName}:{nameof(resend.ResendIpWindowMinutes)}", resend.ResendIpWindowMinutes),
        ];

        (string Setting, int Value)[] windows =
        [
            ($"{LoginProtectionOptions.SectionName}:{nameof(login.IpWindowMinutes)}", login.IpWindowMinutes),
            ($"{PasswordResetOptions.SectionName}:{nameof(reset.IpWindowMinutes)}", reset.IpWindowMinutes),
            ($"{ApplicationCredentialOptions.SectionName}:{nameof(token.TokenIpWindowMinutes)}", token.TokenIpWindowMinutes),
            ($"{TokenExchangeOptions.SectionName}:{nameof(exchange.UserWindowMinutes)}", exchange.UserWindowMinutes),
            ($"{EmailVerificationOptions.SectionName}:{nameof(resend.ResendIpWindowMinutes)}", resend.ResendIpWindowMinutes),
        ];

        return settings.Concat(otherLimits).Concat(otherWindows).Where(setting => setting.Value < 1)
            .Select(setting => $"{setting.Setting} is {setting.Value}, which must be at least 1.")
            .Concat(windows.Concat(otherWindows).Where(window => window.Value > MaxWindowMinutes)
                .Select(window => $"{window.Setting} is {window.Value}, which must be at most {MaxWindowMinutes}."));
    }

    private static RateLimitOptions Limits(IServiceProvider services) => services.GetRequiredService<IOptions<RateLimitOptions>>().Value;

    private static (string Setting, int Value) Setting(string name, int value) => ($"{RateLimitOptions.SectionName}:{name}", value);

    private static string PersonOrAddress(HttpContext httpContext, string address) =>
        httpContext.User.GetUserId() is { } userId ? $"user:{userId}" : $"ip:{address}";

    /// <summary>The person, for an identity token; any token with an audience is not one and is counted by address.</summary>
    private static string IdentityPersonOrAddress(HttpContext httpContext, string address) =>
        httpContext.User.HasClaim(claim => claim.Type == "aud") ? $"ip:{address}" : PersonOrAddress(httpContext, address);

    private static bool IsServiceToken(ClaimsPrincipal user) =>
        user.HasClaim(ServiceClaims.TokenUse, ServiceClaims.ServiceTokenUse) && user.HasClaim("aud", IdentityTokenService.ServiceAudience);

    /// <summary>
    /// Whose counter an address uses. One IPv6 customer normally has a whole /64, so a counter per address would give them a new one
    /// for each request. An IPv4-mapped address (how a dual-stack socket shows an IPv4 client) is that IPv4 address; it is mapped
    /// first, because every mapped address is in the same /64. Only the counters use this: audit entries keep the real address.
    /// </summary>
    private static string AddressPartition(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return $"{new IPAddress(bytes)}/64";
    }

    private static RateLimitRule Rule(string policy, string partition, int limit, int windowMinutes) =>
        new($"{policy}|{partition}", limit, TimeSpan.FromMinutes(windowMinutes));
}

/// <summary>
/// Counts each request to a limited endpoint in the configured store and refuses it with 429 once the limit for the window is passed.
/// After authentication, so a limit can be per person, and before authorization, as the built-in limiter was.
/// </summary>
public sealed class SharedRateLimitMiddleware(RequestDelegate next, IRateLimitStore store, ILogger<SharedRateLimitMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<SharedRateLimitMetadata>() is not { } limited)
        {
            await next(context);
            return;
        }

        var rule = RateLimitPolicies.Resolve(limited.Policy, context);

        RateLimitHit hit;
        try
        {
            hit = await store.HitAsync(rule.Key, rule.Window, context.RequestAborted);
        }
        catch (Exception exception) when (!context.RequestAborted.IsCancellationRequested)
        {
            // Never fail open: see RateLimitPolicies. The policy is logged, never the caller.
            logger.LogError(exception, "The rate-limit store could not be reached, so a request to a limited endpoint was refused ({Policy}).", limited.Policy);
            context.Response.Headers.RetryAfter = "5";
            await ApiProblem.Create(
                    StatusCodes.Status503ServiceUnavailable,
                    "rate_limit_unavailable",
                    "Temporarily unavailable",
                    "The service cannot check how often this has been tried right now. Try again shortly.")
                .ExecuteAsync(context);
            return;
        }

        if (hit.Hits > rule.Limit)
        {
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(hit.WindowRemaining.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            await ApiProblem.Create(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests", "Try again later.")
                .ExecuteAsync(context);
            return;
        }

        await next(context);
    }
}

/// <summary>Removes the counters whose windows are over, on a schedule, so the store does not grow without bound.</summary>
public sealed class RateLimitCleanupWorker(IRateLimitStore store, IOptions<RateLimitOptions> options, ILogger<RateLimitCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.CleanupSeconds));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);
                await store.PurgeExpiredAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // The database may be briefly unreachable. Expired counters are harmless meanwhile: a window that is over is replaced on use.
                logger.LogWarning(exception, "Removing expired rate-limit counters failed; trying again shortly.");
            }
        }
    }
}
