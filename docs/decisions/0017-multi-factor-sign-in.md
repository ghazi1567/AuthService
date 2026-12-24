# 0017. Multi-factor sign-in with authenticator codes and passkeys

- Status: Proposed
- Date: 2026-12-24
- Tickets: AUTH-293 (SEC-06). Blocks AUTH-294 (SEC-07). Related: AUTH-297, AUTH-298. Builds on [0006](0006-signed-in-session-kept-on-the-server.md).

## Context

Sign-in uses one password. Platform administrators can rotate signing keys and product secrets and suspend organisations, and Owners
control their organisation, so those accounts need a second factor. Clients call the sign-in API directly as well as through the web
console, and our `User` is not an ASP.NET Core Identity user. SMS is ruled out (`.claude/rules/auth-security.md`).

## Decision

**Offer both.** Build authenticator-app codes (TOTP, RFC 6238) with recovery codes first, then passkeys (WebAuthn) as a second
factor after the password. Require MFA for platform administrators first, then for Owners.

| | TOTP | Passkeys |
|---|---|---|
| Phishing | A code can be phished and relayed | Resistant: bound to the site |
| Clients | Any client of the API | Only pages on the registered domain (the console) |
| Server keeps | A shared secret, encrypted | A public key |
| Library | **Otp.NET** (MIT, a new dependency) | ASP.NET Core Identity's `IPasskeyHandler` (in .NET 10, no new package) |

- ASP.NET Core Identity has a TOTP provider, but it needs `UserManager` and does not by itself stop a code being used twice. With
  Otp.NET we store the last accepted time step and refuse it again. The secret is encrypted with `KeyEncryption`.
- The passkey handler needs a user store over our users table. Identity does not treat passkeys as a second factor, so we call the
  handler ourselves and keep its state on the server, single use and short-lived. The relying party is the console's domain.
  `fido2-net-lib` is the fallback if the handler does not fit.

**Who, and when.** (1) Anyone may turn MFA on. (2) Platform administrators must have it. (3) Active Owners must have it, after a
30-day notice period. MFA belongs to the account, so it applies in every organisation the person is in.

**Sign-in and the token API.**

- For an account with MFA, `POST /api/auth/login` with a right password returns **401 `mfa_required`** with a challenge and the
  available methods, and no token. The challenge is random, stored hashed, lasts 5 minutes, allows 5 tries and works once.
- `POST /api/auth/mfa/verify` takes the challenge with a code, passkey assertion or recovery code and returns today's login response.
  Wrong tries also count against the account, so asking for a new challenge does not reset them.
- A required but not yet enrolled account gets **403 `mfa_enrolment_required`** with a token that only opens enrolment, and must
  also confirm through an emailed link, so that a password alone cannot enrol.
- Identity access tokens gain `amr` and `auth_time`. Refresh tokens store both and rotation copies them, so refreshing never makes
  a sign-in look newer or stronger. Turning MFA on, off or resetting it ends the person's other sessions, under the user lock.
- The admin API refuses a platform administrator whose token lacks MFA, once requirement (2) is switched on by configuration.
- Product tokens, service tokens, token exchange and the published packages do not change.

**What existing clients must do.** Nothing until an account they sign in has MFA. From then on they must handle `mfa_required` by
asking for a code and calling the verify endpoint, and handle `mfa_enrolment_required` by sending the person to the console.
Clients that show every 401 as "wrong password" need this change before requirement (3).

**Enrolment, recovery and lost devices.** Enrolment needs a fresh password check and one working code or passkey before MFA is on.
The person then sees 10 recovery codes once; they are stored hashed and work once. Making new ones retires the old. A person who has
lost every method and code is reset by a platform administrator (never by themselves) after checking identity outside the service;
this is audited and emailed to the person. For the last platform administrator, the operator follows a documented database procedure.
A **password reset does not switch MFA off**, and the next sign-in still asks for the second factor.

**Fresh authentication.** Rotating signing keys or product secrets, registering a product, suspending an organisation, creating or
rotating an API key, resetting another person's MFA, and changing one's own MFA or password need a second-factor check (or the
password, for an account without MFA) within the last 10 minutes. Otherwise the answer is 403 `fresh_authentication_required`, and
`POST /api/auth/step-up` returns a new access token with a new `auth_time`.

Enrolment, use, failure, recovery-code use, reset and removal are audited, with codes only, never a secret or a code value.

## Implementation stories, in order

1. TOTP enrolment, recovery codes and their schema (API).
2. Two-step sign-in, `amr` and `auth_time`.
3. Console: enrolment, code entry and recovery pages.
4. Require MFA for platform administrators, with the enrolment and break-glass steps documented (AUTH-294 covers 1 to 4; split it).
5. Platform-administrator reset of another person's MFA.
6. Fresh authentication and `step-up`.
7. Passkeys, in the API and the console.
8. Require MFA for Owners, with notice.

## Alternatives considered

- **TOTP only.** Smaller, but leaves administrators open to phishing.
- **Passkeys only.** Strongest, but clients that call the API from another domain could not use MFA, and recovery is harder.
- **Passkeys instead of the password.** A larger change to sign-up and recovery. It can follow later.
- **Emailed codes.** The mailbox already resets the password, so it is not an independent factor.
- **An external identity provider for administrators.** Adds a second account system and a dependency for the whole platform.

## Consequences

- A stolen password is no longer enough for the accounts that matter most.
- Clients gain a second sign-in step, the database new tables and columns, and operators a recovery procedure.
- Losing `KeyEncryption`'s key would also lose every TOTP secret.
- Until administrators are asked to use passkeys, a phished code can still be relayed. Revisit requiring passkeys for them after story 7.
