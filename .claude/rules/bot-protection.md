---
paths:
  - "src/AuthService.Api/**/*.cs"
  - "src/AuthService.Web/**/*.cs"
  - "src/AuthService.Web/**/*.razor"
  - "deploy/**"
---
# Bot and abuse protection

- Use the shared limiter: `RequireSharedRateLimit(policy)` with a case in `RateLimitPolicies.Resolve`. Counters live in PostgreSQL and fail
  closed (decision 0008). Don't add ASP.NET Core's in-memory limiter beside it.
- The client address comes only from `Connection.RemoteIpAddress` after trusted-proxy handling. Never read `X-Forwarded-For` directly.
- An IPv6 client usually controls a whole /64, so count IPv6 by its /64 prefix, and map IPv4-mapped addresses to IPv4.
- Limits are settings, checked at startup to be at least 1. Return 429 with `Retry-After`.
- An endpoint that sends email also needs a limit per recipient. One that creates tenants, users or invitations needs a limit per person or tenant.
- Give separate actions separate counters, so asking for a reset link can't use up the budget for completing the reset.
- Products call `/token` and `/apikeys/validate` from a few server addresses. Limit those by product after it is identified, not only by address.
- Answers must not reveal whether an email has an account. That includes status codes, the response body and timing, at the public API as well as in the console.
- A CAPTCHA (for example Cloudflare Turnstile) is verified on the server: success, hostname, action, single use. Add its host to the
  Content-Security-Policy. The API is public too, so a check only in the console protects nothing.
- Prefer growing delays or a challenge over a fixed lockout: anyone who knows an email can lock that account.
- Large DDoS attacks must be stopped at the edge (Cloudflare), not in the app.

Tests: request N+1 gets 429; a forged `X-Forwarded-For` does not reset the counter; two addresses in one IPv6 /64 share a counter;
known and unknown emails get the same answer.
