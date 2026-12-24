---
paths:
  - "src/**/*.cs"
  - "src/**/*.razor"
  - "deploy/**"
---
# Authentication and data protection

## Keep these properties
- Passwords: `PasswordPolicy` is the only rule, used at sign-up, reset and invitation. No composition rules, no trimming.
- Sign-in: same answer and similar time for unknown email, wrong password and locked account. The dummy hash must cost the same as a real one,
  so if the hasher settings change, create `DummyHash` with the configured hasher.
- Emailed links and refresh tokens: 256-bit random, stored hashed, single use, claimed with one conditional update.
- Refresh: rotate on each use. Reuse revokes the family.
- Anything that ends sessions (reset, reuse, disable, a future "sign out everywhere") must also stop a refresh or sign-in that is in progress.
  Lock the user row first in every one of these flows, including the code that issues tokens.
- Token validation: ES256 only, issuer and lifetime checked, key chosen by `kid`. Identity tokens have no audience and must be refused by
  product and tenant endpoints, and the reverse.
- Platform admin is read from the database on each request and is never a claim. The policy sits on the whole admin group.
- Signing keys and webhook secrets are encrypted with `KeyEncryption`. The fixed development key must never work outside Development and Testing.

## Web console
- The browser holds only the session cookie. Tokens stay in `ISessionStore`. Never render a token, except the product hand-off (decision 0007).
- `MapPost` endpoints in `src/AuthService.Web/Security` use `AllowAnonymous` and check by hand. Each must validate antiforgery first, then the signed-in user,
  then open the console session, and let the API enforce the permission. Each needs a test without a token and a test signed out.
- Return addresses go through `LocalRedirect.Safe`.
- Keep the Content-Security-Policy strict: no `unsafe-inline` or `unsafe-eval`. Inline scripts carry the nonce.
- Pages are static server-rendered today. Before using an interactive render mode, plan how a live circuit notices that a session has ended.

## MFA, when it is built
- Passkeys (WebAuthn) or TOTP through a maintained library. Platform admins and Owners first. No SMS.
- Store the TOTP secret encrypted. A code works once. Recovery codes are shown once and stored hashed. Limit tries per challenge.
- A right password alone must return no usable token when MFA is on. Password reset must not switch MFA off.
- Ask for fresh authentication before changing MFA or password, rotating signing keys or product secrets, or creating an API key.

## Audit log
- `Detail` is a short code, never free text, and never personal data or a secret. New actions go in `AuditActions` and get a label in the console.
