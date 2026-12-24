# 0018. PostgreSQL row-level security as a second layer of tenant isolation

- Status: Proposed
- Date: 2026-12-24
- Tickets: AUTH-300 (SEC-13). Depends on AUTH-299. Builds on [0001](0001-use-postgresql.md) and [0004](0004-global-identity-with-tenant-memberships.md).

## Context

Tenant isolation rests on a tenant condition written by hand in every query. The isolation tests (`Tok04`) prove the endpoints they
call, but one missing condition in a new query would give one organisation another's data. We want a second layer that still holds
when a query is wrong. Some work must cross tenants: signing in and listing a person's organisations, token exchange, invitation
acceptance, platform administration, product (service token) calls and the background workers.

## Decision

**Use PostgreSQL row-level security (RLS) on the tenant-owned tables, after first adding a test that finds queries without a tenant
condition.** The hand-written conditions stay: RLS is the net under them, not a replacement. EF Core query filters are not adopted.

| | Row-level security | EF Core query filters | Test or analyzer |
|---|---|---|---|
| Covers | All SQL the API runs, raw SQL included | LINQ only, and can be switched off per query | What the tests execute (a test) or the code it understands (an analyzer) |
| When the tenant is missing | No rows, if the policy is written so | Depends on how the filter is written | Fails the build |
| Cost | Database work, a setting per connection | A model change that alters existing queries | Little; no production change |

**How it works.**

- The API connects as a role that does not own the tables and cannot bypass RLS (`auth_app`, AUTH-299). Migrations keep the owner,
  which RLS does not restrict.
- Each request declares a **scope** on its database connection, from the verified token or the code path, never from client input:
  - `tenant` with a tenant id: tenant-admin requests, and service-token calls after the product's subscription has been checked.
  - `user` with a user id: sign-in, refresh, exchange and "my organisations", which may read that person's own memberships.
  - `system`: platform administration (after the database check of the flag), invitation acceptance by its token, and the workers.
- Policies allow a row when its `tenant_id` matches the scope. With no scope set, they return nothing. `system` is set in one place
  in code, and the list of callers is checked by a test.
- **Pooling.** The scope is set each time EF Core opens a connection and must not survive its return to the pool. Npgsql resets a
  connection by default; a test must prove it, and `No Reset On Close` or a transaction-mode pooler must not be added.
- **Performance.** Setting the scope costs about one round trip per connection open, and each policy adds a condition that the
  existing `tenant_id` indexes should serve. Measure sign-in, exchange and the member list before and after; this is not yet measured.

**Limit.** RLS set this way protects against a forgotten condition, not against SQL injection or a compromised API process, which
could set the scope itself.

## Implementation stories, and rollout order

1. **Query check in tests.** An EF Core interceptor in the test harness fails a test when a statement on a tenant-owned table has no
   tenant condition, with a reviewed list of the cross-tenant queries. This list is the inventory the policies are written from.
2. **Scope on every connection** (no policies yet), with tests for the pooling behaviour.
3. **Policies on the tables with the most sensitive data:** `api_keys`, `api_key_permissions`, `roles`, `role_permissions`,
   `membership_roles`.
4. **Policies on memberships, invitations, subscriptions, product access and `tenants`**, where the `user` scope matters.
5. **Policies on tables where `tenant_id` can be empty** (audit and entitlement history).

Each policy story is its own migration, ships with a cross-tenant test that queries without a condition and gets nothing, and can be
rolled back by disabling RLS on those tables. Deploy the scope (story 2) everywhere before the first policy.

## Alternatives considered

- **EF Core named query filters.** Cheaper, and the familiar choice. But they sit in the same application as the query that forgot
  the condition, miss raw SQL (the service has `ExecuteSql` statements), and changing every existing query's meaning at once is its
  own risk.
- **Test or analyzer only.** Worth having, and it is story 1. It is not a second layer at run time.
- **A schema or database per tenant.** The strongest separation, but it breaks one global identity across tenants (0004) and
  multiplies migrations.

## Consequences

- A forgotten condition returns nothing instead of another tenant's rows, once a table has its policy.
- Every new cross-tenant path must declare its scope; forgetting it shows as missing data, which tests must catch.
- Deployments that do not run the API under a restricted role get no protection, and should be told so at startup.
- Operators querying as the owner are unaffected.
