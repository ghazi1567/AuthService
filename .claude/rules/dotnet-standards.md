---
paths:
  - "**/*.cs"
  - "**/*.razor"
  - "**/*.csproj"
  - "**/*.props"
---
# .NET standards for this repository

- Microsoft's C# conventions, as this code already applies them: file-scoped namespaces, `sealed` by default, primary constructors for
  services, records for DTOs and results, collection expressions, nullable enabled.
- A service returns a closed result type (`abstract record XResult` with nested cases). The endpoint maps it to HTTP. Exceptions are for the unexpected.
- Errors use `ApiProblem.Create` with a stable `code`, or `Results.ValidationProblem`. No exception text, SQL or stack trace reaches a caller.
- Async all the way, passing `CancellationToken`. No `.Result`, `.Wait()` or `async void`.
- Time comes from the injected `TimeProvider`, never `DateTime.UtcNow`. IDs come from `Guid.CreateVersion7()`.
- Settings are options classes with a `SectionName`. A bad value stops startup: use `Problems()` as `RateLimitOptions` does, or `ValidateOnStart`.
  Document each setting in `docs/reference/07-configuration-reference.md`.
- Never bind or return an EF entity. Validate every input with a maximum length. Page every list with `PageQuery`.
- Comments say why, not what. Keep the existing style: plain words, with the ticket or decision number where it helps.

## Data
- Reads use `AsNoTracking` and projection. No N+1 queries.
- Decide a contested change in the database: one conditional `ExecuteUpdateAsync`, or a row lock (`FOR UPDATE`) in a fixed order. Never read, check, then write.
- Isolation is READ COMMITTED. An `UPDATE ... WHERE` does not see rows that another open transaction inserted, so "revoke all" or
  "count all" needs a lock that the inserting code also takes. Add a test with two connections.
- Raw SQL only through `FromSql`, `FromSqlInterpolated` or `ExecuteSqlInterpolatedAsync`. The `Raw` variants take constants only.
- Compute slow password hashes before opening the transaction. Do not add HTTP calls inside a transaction.
- Read a generated migration's SQL before committing it. Flag table locks and data loss. New code must run with the previous schema during a deploy.
- Packages: change versions only in `Directory.Packages.props`. Keep `dotnet-ef` in `.config/dotnet-tools.json` on the EF Core version.
