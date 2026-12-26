# 0018. PostgreSQL row-level security as a second layer of tenant isolation

- Status: Proposed
- Date: 2026-12-24
- Tickets: AUTH-300 (SEC-13). Depends on AUTH-299. Builds on [0001](0001-use-postgresql.md) and [0004](0004-global-identity-with-tenant-memberships.md).

## Context

Tenant isolation rests on a tenant condition written by hand in every query. The isolation tests (`Tok04`) prove the endpoints they
call, but one missing condition in a new query would give one organisation another's data. We want a second layer that still holds
when a query is wrong. Some work runs before a tenant is known or crosses tenants: signing in and listing a person's organisations,
invitation acceptance, API key validation, the product entitlement feed, platform administration and audit retention.

## Decision

**Use PostgreSQL row-level security (RLS) on the tenant-owned tables, after first adding a test that finds queries without a tenant
condition.** The hand-written conditions stay: RLS is the net under them, not a replacement. EF Core query filters are not adopted.

| | Row-level security | EF Core query filters | Test or analyzer |
|---|---|---|---|
| Covers | All SQL the API runs | LINQ and `FromSql` on a `DbSet`, not `ExecuteSql`, `SqlQuery` or `NpgsqlCommand`; can be switched off per query | What the tests execute (a test) or the code it understands (an analyzer) |
| When the tenant is missing | An error or no rows, as the policy says | Depends on how the filter is written | Fails the build |
| Cost | Database work, a setting per connection | A model change that alters existing queries | Little |

### Scopes

The API connects as a role that does not own the tables and cannot bypass RLS (`auth_app`, AUTH-299). Migrations keep the owner.
Each unit of work has one **scope** at a time, set by the server from a verified token, a matched secret or the code path. Where a
caller names the tenant (product and platform-admin routes), the scope is set only after the caller is authorized; it narrows the
query and grants nothing.

| Scope | Used by |
|---|---|
| `none` (default) | Anything that needs no tenant data: password reset, email verification, logout, webhook set-up |
| `user(id)` | Sign-in, refresh, current user; the membership check that starts exchange, "my applications" and creating an organisation |
| `tenant(id)` | Tenant-admin requests, including the suspended check during authorization; product calls naming one tenant (subscribe, seats, status, entitlements); the rest of exchange and "my applications" |
| `invitation(token hash)` | Finding an invitation by its link |
| `api_key(key id)` | Finding an API key |
| `product(application id)` | The product entitlement feed, which spans every tenant of one product |
| `platform` | Platform administration, after the database check of the admin flag |
| `retention` | The audit retention worker |

The scope changes inside a request, and inside an open transaction:

- Sign-up and creating an organisation: the server makes the tenant id and switches to `tenant(new id)` before saving.
- Accepting an invitation and validating an API key: look up in the narrow scope, then, once the token or secret has matched,
  switch to `tenant` of the row found. Subscribing uses `tenant` of the target from the start, before any subscription exists.
- Revoking an invitation asks whether the person has a membership in **any** tenant before deleting an account that has none:
  switch to `user(invitee)` for that statement, then back.

### Policies

"R" is read, "W" is insert, update and delete. `SELECT ... FOR UPDATE` needs the update policy too, so a scope that locks a row
needs W. A blank cell is refused.

| Table | `tenant` | `user` | Lookup and product | `platform` |
|---|---|---|---|---|
| `tenants` | RW own row | R where the user is a member | | RW |
| `tenant_memberships` | RW | R own | | RW |
| `roles`, `role_permissions`, `membership_roles`, `application_access` | RW | | | RW |
| `invitations` | RW | | `invitation`: R that row | R |
| `api_keys` | RW | | `api_key`: R that row | |
| `api_key_permissions` | RW | | | |
| `subscriptions` | RW | | `product`: R its own | RW |
| `subscription_overrides` (no `tenant_id`: follows its subscription) | RW | | `product`: R its own | RW |
| `audit_entries` | R and insert own | | `retention`: R, delete | R, insert |
| `entitlement_changes` | insert own | | | R, insert |

- **Rows without a tenant.** Any scope, `none` included, may insert an audit entry whose `tenant_id` is empty, so sign-in keeps
  saving its entry with the change. Only `platform` and `retention` may read them. Entitlement history without a tenant is written
  by `platform`.
- **A missing or wrong kind of scope is an error, not an empty result.** Some checks read "no rows" as permission
  (`AccountAccess.IsDisabled` returns false for no memberships; a seat count would read low). Policies are a `CASE` on the scope
  kind whose other branch calls a function (not `IMMUTABLE`) that raises. An empty setting means `none`. PostgreSQL runs a policy
  only on candidate rows, so a refused insert always raises, but a read or update that matches no row returns nothing: tests of the
  refusal seed a matching row. A wrong id also returns nothing, so each such check gets a test under the restricted role.
- **Not protected:** `users`, `refresh_tokens` and the verification and reset tokens belong to a person, not a tenant. The email
  and webhook outboxes are queues for the workers and platform admins. The product catalogue, plans, signing keys and rate-limit
  counters are not tenant data.

### Connections and cost

- Set every scope value each time EF Core opens a connection, again when the scope changes on an open one, and again after a
  rollback (which undoes settings made inside the transaction). A test must prove a scope does not survive return to the pool;
  `No Reset On Close` and a transaction-mode pooler must not be added.
- About one round trip per connection open and per change of scope. A `CASE` policy is a filter, not an index condition: indexes
  are used because of the hand-written conditions, and a query without one scans. Measure sign-in, exchange, API key validation
  and the member list before and after; this is not yet measured.

**Limit.** RLS set this way protects against a forgotten condition, not against SQL injection or a compromised API process, which
could set the scope itself. It does not decide which tenant a product or platform admin may name; the code still does. On product
routes naming one tenant, `tenant` also adds no separation between products: the code's `application_id` conditions do that.

## Implementation stories, and rollout order

AUTH-299 (the restricted role) must be deployed before story 3; without it the policies do nothing.

1. **Query check in tests.** A command interceptor fails a test when a LINQ, raw SQL, `ExecuteUpdate` or `ExecuteDelete` statement
   on a tenant-owned table has no tenant condition. It skips `CommandSource.SaveChanges`, whose updates and deletes are by primary
   key for rows already loaded. A statement that is correct without the condition gets one added or goes on a reviewed list.
2. **Scope on every connection** (no policies yet): every entry point and worker declares it, with the pooling tests. The
   integration tests run the API as `auth_app`.
3. **Policies on `api_keys`, `api_key_permissions`, `roles`, `role_permissions`, `membership_roles`**, a startup warning when the
   API's role owns the tables or can bypass RLS, and a test that every table with a `tenant_id` has RLS enabled or is on a list of
   pending tables, which stories 4 and 5 empty.
4. **Policies on memberships, invitations, subscriptions, overrides, product access and `tenants`**, with tests for the disabled
   check (sign-in, refresh, create organisation, admin test organisation), the orphan-account delete and the seat count.
5. **Policies on audit and entitlement history**, with tests for sign-in's audit entry and for retention.

Each policy story is its own migration, ships with a cross-tenant test that queries without a condition and gets nothing, and can be
rolled back by disabling RLS on those tables. Deploy the scope (story 2) everywhere before the first policy.

## Alternatives considered

- **EF Core named query filters.** Cheaper, and the familiar choice. But they sit in the same application as the query that forgot
  the condition, miss `ExecuteSql` and `SqlQuery` (the service uses both), and changing every existing query's meaning at once is
  its own risk.
- **Test or analyzer only.** Worth having, and it is story 1. It is not a second layer at run time.
- **A schema or database per tenant.** The strongest separation, but it breaks one global identity across tenants (0004) and
  multiplies migrations.

## Consequences

- A forgotten condition returns nothing instead of another tenant's rows, once a table has its policy.
- Every new path that touches tenant data must declare a scope, and every new table must be placed in the matrix above.
- Deployments that do not run the API under a restricted role get no protection, and are warned at startup.
- Operators querying as the owner are unaffected.
