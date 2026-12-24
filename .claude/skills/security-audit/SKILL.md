---
name: security-audit
description: Security audit of AuthService - vulnerable packages, secrets, endpoint protection, tenant isolation, races and bot protection. Use before a release, for the monthly audit, or when asked to audit security.
argument-hint: "[diff | full]"
---
# Security audit

Mode: `$ARGUMENTS`. If empty, use `diff`: this branch against `origin/main`, plus uncommitted changes. `full` covers the whole repository.

Don't change source code. The only file to write is the report.

## 1. Automated checks
Record real results. If a tool is missing, write "not run" and why; never report it as passed.

1. `dotnet restore`, then `dotnet build --no-incremental -p:AnalysisModeSecurity=All -p:TreatWarningsAsErrors=false` - list CA2xxx, CA3xxx and CA5xxx warnings
2. `dotnet test` (needs Docker)
3. `dotnet list package --vulnerable --include-transitive` and `dotnet list package --outdated` - read the output; they exit 0 even with results
4. `gitleaks git . --redact` (full) or `gitleaks dir . --redact` (diff), if installed
5. `node docs/reference/verify-reference.js`

## 2. Coverage tables (full mode)
Build these from the code:

- Endpoints: route | policy or anonymous | shared rate limit | tenant condition | negative test
- Console `MapPost` endpoints: route | antiforgery | signed-in check | test
- Queries on tenant tables without a visible `TenantId` condition: location | why it is safe
- Flows that issue, revoke or count (tokens, seats, Owners, invitations): lock taken | two-connection test

Each empty cell is a candidate finding.

## 3. Review
Give the scope to the `security-auditor` agent. In full mode run it once per area: (a) sign-in, reset, invitations, tokens and sessions;
(b) tenancy, roles, API keys and seats; (c) rate limits and public endpoints; (d) console, webhooks, email, secrets, logging, `deploy/` and workflows.

Check every Critical and High against the code yourself before reporting it.

## 4. Report
Write `docs/security/audits/YYYY-MM-DD-<mode>.md`: verdict (PASS or BLOCK), counts by severity, check results, findings, tables, what wasn't
covered, and changes since the previous report (fixed, still open, new). Redact secrets. The repository is public: for an unfixed Critical or
High, give the title, area and fix only, and tell the user the attack details in chat. List an expired accepted risk as open again.

Then give the verdict and top findings in chat with a proposed fix order, and wait for approval. Fix one finding at a time, starting with a failing test.
