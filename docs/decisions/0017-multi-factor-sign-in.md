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
30-day notice period. (2) and (3) are switched on by configuration. MFA belongs to the account, so it applies in every organisation
the person is in. An account that (2) or (3) applies to is a *required account*; this is read from the database when it is checked.

**Sign-in and the token API.**

- For an account with MFA, `POST /api/auth/login` with a right password returns **401 `mfa_required`** with a challenge and the
  available methods, and no token. The challenge is random, stored hashed, lasts 5 minutes, allows 5 tries and works once.
- `POST /api/auth/mfa/verify` takes the challenge with a code, passkey assertion or recovery code and returns today's login response.
- A required account that is not yet enrolled gets **403 `mfa_enrolment_required`** with an enrolment credential and no token.
- **The enrolment credential** is not a signed token, so no identity endpoint can accept it. It is random, stored hashed, lasts
  10 minutes, is accepted only by the enrolment endpoints and comes with no refresh token.
- Identity access tokens gain `amr` and `auth_time`. Refresh tokens store both and rotation copies them, so refreshing never makes
  a sign-in look newer or stronger. Token exchange copies them into the **built-in product's token only**. Other product tokens,
  service tokens and the published packages do not change.

**Guessing limits.** Failed second factors (verify and step-up, whatever the method) have their own counter and lock on the account,
changed by one conditional update. A right password does not clear them; only a completed second factor does. After 5 failures,
verify and step-up refuse for 15 minutes, twice as long each further time up to 24 hours, and the person is emailed. Verify,
step-up and each enrolment endpoint also have their own `RequireSharedRateLimit` policy, and sending the enrolment link is limited
per recipient. A wrong password at enrolment or step-up counts toward the sign-in lockout, and both refuse while the account is locked.

**Where the requirement is enforced.** A required account whose sign-in did not include a second factor is refused:

- by the admin API, and by token exchange for the built-in product (403), at once, including for sessions that already existed;
- by organisation creation (403), when (3) is in force, because it makes the person an Owner;
- by refresh, which ends the session (401). Refresh tokens issued before this change count as password-only.

Refresh also ends a password-only session of **any** account that has MFA, required or not.

Someone who becomes an Owner (accepting an invitation, being given the role, creating an organisation) is covered from that moment:
after the notice period there is no extra grace, and they enrol at their next sign-in. Product tokens already issued, and access
tokens used on other endpoints, last until they expire.

**What existing clients must do.** For an account with MFA: handle `mfa_required` by asking for a code and calling verify. For a
required account: handle `mfa_enrolment_required` by sending the person to the console. From story 6, clients that call sensitive
actions must handle `fresh_authentication_required`. Clients that show every 401 as "wrong password" need the first change before
requirement (3).

**Enrolment.** Every first enrolment, chosen or required, starts from an **emailed link** that works once and lasts 30 minutes. A
signed-in person, or one holding an enrolment credential, can only ask for the link. The secret is shown only to
someone who opens the link and enters the password, so a password alone cannot enrol, and opening a link never activates what someone
else started. MFA is on after one working code; the person then sees 10 recovery codes once (stored hashed, each works
once), and all their sessions end. The one risk left: whoever controls the mailbox of an account **without** MFA can reset the
password and then enrol. Accepting this record accepts that.

**Changing, recovery and lost devices.** Adding, removing or replacing a factor and making new recovery codes (which retires the old
ones) always need a second-factor check in the last 10 minutes, end all the person's sessions and are emailed to them. A required
account cannot remove its last factor. A passkey can be added only to an account that has TOTP, and TOTP cannot be removed while a
passkey remains, so every client of the API can always ask for a code. A person who has lost every method and code is reset by a
platform administrator (never by themselves) after checking identity outside the service; this is audited and emailed, and ends
their sessions. For the last platform administrator, the operator follows a documented database procedure. A **password reset does
not switch MFA off**, and the next sign-in still asks for the second factor.

**Fresh authentication** means a sign-in or step-up in the last 10 minutes (`auth_time`), with the second factor for an account that
has MFA and the password otherwise. It is needed for:

- every admin endpoint that is not a GET, applied on the group (signing keys, products and their secrets, launch URLs, permissions,
  activation, role templates, plans, limits, overrides, organisation status, webhook resends and MFA reset);
- in an organisation: inviting and resending, creating and changing roles, assigning roles, re-enabling a member, granting product
  access, and creating or rotating API keys;
- changing one's own MFA, and any future change-password endpoint.

Actions that only take access away (revoking a key or product access, withdrawing an invitation, disabling a member, deleting a role)
are left out, so responding to an incident is never held up. Otherwise the answer is 403 `fresh_authentication_required`, and
`POST /api/auth/step-up` returns a new access token with a new `auth_time`; the console then drops its cached product tokens.

**Concurrency.** Login (also when it only issues a challenge or enrolment credential), refresh, verify, step-up, password reset and
every MFA change take the user row lock first and read the account again inside it (disabled, unverified, locked, factors left).
Verify and step-up read the second-factor lock and check the code under that lock, and a failure is counted in the same transaction,
which commits although the answer is a refusal. Challenge use, enrolment links, the last accepted TOTP time step, recovery codes and
passkey state are each claimed by one conditional update. A password reset or MFA change cancels outstanding challenges, enrolment
credentials, links and pending enrolments. Each of these rules gets a two-requests-at-once test.

**Passkeys.** The relying-party domain and the exact allowed origin are settings, not taken from the request (the console calls the
API server to server), and user verification is required.

Enrolment, use, failure, lock, recovery-code use, reset and removal are audited, with codes only, never a secret or a code value.

## Implementation stories, in order

1. Schema, TOTP enrolment through the emailed link, recovery codes and the second-factor lock (API). Enrolment is switched off.
2. Two-step sign-in, `amr` and `auth_time` (including the built-in product token), `step-up`, and changing or removing factors,
   guarded by it from the start.
3. Console: enrolment, code entry, step-up and recovery pages. Enrolment stays off.
4. Platform-administrator reset of another person's MFA, which from the start needs a caller with MFA and a second-factor check in
   the last 10 minutes, and the documented break-glass procedure. Enrolment is switched on at the end of this story.
5. Require MFA for platform administrators (AUTH-294 covers 1 to 5; split it).
6. Fresh authentication for the sensitive actions above, in the API and the console.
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
