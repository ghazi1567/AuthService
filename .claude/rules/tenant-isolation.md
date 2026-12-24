---
paths:
  - "src/AuthService.Api/**/*.cs"
  - "src/AuthService.Infrastructure/**/*.cs"
  - "src/AuthService.Web/Security/**/*.cs"
  - "tests/AuthService.IntegrationTests/**/*.cs"
---
# Tenant isolation

There is no global query filter and no row-level security. Isolation rests on a tenant condition written by hand in every query,
so one missing condition is a cross-tenant data leak.

- The tenant is `caller.GetTenantId()` from the verified token. Only service-token and platform-admin routes may have `{tenantId}`.
- Every read, update, delete, join and raw SQL statement on tenant data filters by `TenantId`, including follow-up queries by id,
  existence checks, and rows reached through a membership, role or subscription.
- Ids sent by the client (roles, memberships, products, keys) are checked to belong to the tenant before use.
- Another tenant's resource is 404, never 403.
- New tenant-owned tables have a required `tenant_id`, composite foreign keys where possible, and `tenant_id` in unique indexes.
- Protect endpoints with `RequireTenantPermission(key, level)`. A write needs a permission, not only a tenant.
- Only an active Owner may give, remove, enable or disable the Owner role. A tenant always keeps one active Owner. Lock the tenant row first.
- Nobody can grant more than they hold (see `ApiKeyService`).
- Seats are per product subscription (`max_seats`, null means unlimited). Lock the subscription row before counting. Unexpired invitations hold a seat.
- In the console, never cache a token or data without both the session and the tenant in the key.

Every tenant endpoint needs a test in the style of `Tok04/TenantIsolationTests`: tenant A tries tenant B's id for read, change, delete
and list. `EndpointInventoryTests` must pass without being loosened.
