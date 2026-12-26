# AuthService

Shared identity, tenant-scoped roles and per-product permissions for several products. A flaw here exposes every
product that trusts this service, so when security conflicts with speed or convenience, choose security.

## Where the truth is
- `docs/reference/README.md`: how each feature works, "Highest-risk areas", and a symptom index. Read the part for a feature before changing it.
- `docs/decisions/`: why the big choices were made. Never go against an accepted record silently: propose a new one that supersedes it.
- The tests are the most exact statement of the rules. Folder names are story codes (`Ten02`, `Tok04`).
- If code and docs disagree, trust the code, say so, and fix the doc.

## Stack and layout
.NET 10, ASP.NET Core minimal APIs, EF Core 10 + Npgsql (snake_case), PostgreSQL 17, Blazor Web App, xUnit v3,
Testcontainers, Shouldly. Central package versions in `Directory.Packages.props`. Warnings are errors.

- `src/AuthService.Api`: one folder per feature in `Features/` (`*Endpoints.cs` routes, `*Service.cs` logic, `*Contracts.cs` DTOs),
  plus `Tokens/`, `RateLimiting/`, `Email/`, `Observability/`, `Common/`
- `src/AuthService.Infrastructure`: `AuthDbContext`, entities, configurations, migrations
- `src/AuthService.Web`: the console. Only a client of the API: no database, no business rules
- `src/AuthService.Authorization`, `src/AuthService.Entitlements`: public NuGet packages. Their public API and the claim
  names are a contract: a breaking change needs a new major version

## Commands
```bash
dotnet tool restore
dotnet build
dotnet test                                      # needs a running Docker engine
dotnet test tests/AuthService.Web.Tests          # no Docker needed
dotnet format --verify-no-changes --include <changed files>
node docs/reference/verify-reference.js          # after changing docs/reference, or renaming code
dotnet ef migrations add <Name> --project src/AuthService.Infrastructure --startup-project src/AuthService.Api --output-dir Persistence/Migrations
```

## How to work
1. Read the reference part, the code and its tests first. Follow the patterns already there; don't add a library or layer without asking.
2. For a change to sign-in, tokens, tenancy, permissions, schema, rate limits or a package's public API: give a short plan with
   the threats it touches, then wait for approval.
   In a scheduled agent run, the `agent-ready` label on the Jira ticket is that approval, for the design written there and nothing more.
   The PM adds it only as `docs/agent-workflow.md` allows, never for the changes listed there as needing the owner.
3. One logical change per branch and commit. Mention unrelated problems; don't fix them in the same change.
4. Name tests after their Test Case ID, like `TOK04_EveryEndpointIs...`. Security behaviour needs a negative test: wrong tenant,
   missing permission, expired or reused token, two requests at once.
5. Commit messages follow `.gitmessage` (`AUTH-nn Summary`). Pull requests follow the template. Ask for the ticket number if you don't have it.

## Never
- Write your own cryptography, password hashing or token format. Use `IPasswordHasher<User>`, `SecretToken`, `KeyEncryption` and `IdentityTokenService`.
- Commit a secret or real personal data. This repository is public, so anything committed must be treated as leaked and rotated.
- Log, return or audit a password, token, link, cookie, API key, hash or email address. Name people by user id.
- Take the tenant, user or permission from a request body, route, query or header as proof of authority.
- Weaken a check, limit, analyzer or test to get a build green. Never add to `AnonymousEndpoints` in `EndpointInventoryTests` without asking.
- Apply migrations on startup (decision 0003), edit an applied migration, or run anything against a shared or production database.

## Definition of done
Show the real command results. If something could not run, say so.

- [ ] `dotnet build` and `dotnet test` pass, and changed files are formatted
- [ ] Every new endpoint has a policy (`RequireTenantPermission`, `RequireTenantContext`, a named policy), or is a reviewed anonymous one
- [ ] Every anonymous, guessing, sending or expensive endpoint has `RequireSharedRateLimit`
- [ ] Every query on tenant data has the tenant condition, and a cross-tenant test expects 404
- [ ] Security events are recorded with `AuditLog.Record` in the same transaction as the change
- [ ] The matching part of `docs/reference/` is updated and `verify-reference.js` reports 0 problems
- [ ] For sign-in, tokens, tenancy, permissions or public endpoints: the `security-auditor` agent reviewed the diff, with no Critical or High open

## Agent team
Three scheduled tasks work from Jira: PM, Developer and Solution Architect. The workflow, labels and limits are in
`docs/agent-workflow.md`. Only the Architect agent merges, and only what
`docs/agent-workflow.md` allows; the owner merges the rest.

## Audits
- Each security-relevant change: the `security-auditor` agent on the diff. Monthly and before each release: `/security-audit full`.
- Weekly and on pull requests: `.github/workflows/security.yml`.
- Reports: `docs/security/audits/`. They are public with this repository, so describe an unfixed Critical or High without attack steps.
- Accepted risks: `docs/security/accepted-risks.md`, each with an owner and an expiry date. Only the user can accept a risk.

Detailed rules load from `.claude/rules/` with matching files. Use Microsoft's `dotnet/skills` plugins for C#, ASP.NET Core, Blazor,
EF Core and test work when installed. If a skill conflicts with this file or the rules, these win.
