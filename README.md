# AuthService

Shared identity, tenant-scoped RBAC and per-product permission enforcement for the multi-product SaaS platform.
This service is deployed on its own and owns its own PostgreSQL database.

## Stack

- .NET 10 (LTS), ASP.NET Core
- EF Core 10 with Npgsql, snake_case naming
- PostgreSQL 17
- Tests: xUnit v3, Testcontainers, Shouldly

## Layout

```
src/AuthService.Api/               ASP.NET Core host
src/AuthService.Infrastructure/    AuthDbContext, shared DB registration, EF Core migrations
src/AuthService.Authorization/     The package a product installs to enforce Auth Service tokens (published from a version tag)
src/AuthService.Entitlements(.Testing)/ The package a product installs to know each organisation's plan and limits, and its test kit (ENT-07)
samples/SampleProduct(.Tests)/     A product API that installs the packed package, as a product outside this repository does
src/AuthService.Web/               The Blazor web console (setup only so far)
Dockerfile, deploy/                API, web console and migration images (published to ghcr.io from a v* tag), and a docker-compose with HTTPS for one Ubuntu server
tests/AuthService.IntegrationTests/ Real-database integration tests (Testcontainers)
tests/AuthService.Web.Tests/       Tests of the web console (no database needed)
```

Deploying it (images, settings, first run, releases): [docs/deployment.md](docs/deployment.md).
Connecting another app to it: the [quickstart](docs/quickstart.md) is the short path (the admin registers it in the console, the product team sets two values), and the [integration guide](docs/integration-guide.md) has everything (registration, sign-in patterns, token checks, webhooks, API keys).

## Prerequisites

- .NET 10 SDK (see `global.json`)
- A running Docker engine (Docker Desktop, Rancher Desktop or Podman with the Docker API)
- The `docker` CLI on your PATH (used by `TST_TC5`)

## Running the tests

```bash
dotnet tool restore
dotnet test
```

Each test run:

1. starts one throwaway `postgres:17-alpine` container. It is never reused and is removed at the end of the run, even if the run crashes.
2. applies the real EF Core migrations once to a template database (`auth_template`).
3. gives each test class its own copy of that template database. The copy is dropped when the test class finishes.

The first run pulls the Postgres image, so it takes longer.

## The web console (`src/AuthService.Web`)

A Blazor Web App ([decision 0002](docs/decisions/0002-blazor-web-app-for-ui.md)) that is one more client of the API. Its screens (the
public pages, the picker, the organisation console and the platform console) are built; [docs/reference/06-web-console.md](docs/reference/06-web-console.md)
is the current description and this section is older, so trust that file where they differ. The bullets below describe how it was set up.

```bash
dotnet run --project src/AuthService.Web      # http://localhost:5090, expects the API at http://localhost:5080
```

What is in place:

- **The API address** is `AuthService:Api:BaseUrl` (`AuthService__Api__BaseUrl`), with `TimeoutSeconds` (default 15). It is required:
  a missing or malformed address stops the app starting, naming the setting. `appsettings.Development.json` points at the local API.
- **`AuthApiClient`** is the one way pages call the API. It turns every API error into an `ApiProblem` (status, stable `code`,
  per-field messages, `Retry-After`) instead of throwing, reports an unreachable API or a timeout as `api_unreachable`, never follows
  redirects, and never lets exception text or a proxy's error page reach a person. It holds no token itself.
- **Three page shells**: `AuthLayout` (signed-out pages: brand panel on desktop, a centred card on tablet, the form full width on
  mobile), `TenantLayout` (tenant console) and `PlatformLayout` (platform admin console, labelled so an operator knows where they are).
  The tenant and platform shells are still empty. Each has a skip link and a `main` landmark.
- **The design system** (`wwwroot/app.css`): the Signal Indigo tokens in light and dark (system preference, or `data-theme` on `<html>`),
  buttons, fields, alerts and the public shell. Shared components are in `Components/Shared` (`AlertBanner`, `TextField`,
  `PasswordField`, `Icon`). `wwwroot/app.js` only adds a show/hide password button, a busy button on submit and the rate-limit
  countdown; every page works without it. Inter is named first in the font stack but not loaded from a font host, so no page calls a third party.
- **`/login`** (UI01_T3), a server-rendered form with one wording for each answer of `POST /api/auth/login`: wrong email or password,
  email not verified, account disabled, rate limited (with a live countdown from `Retry-After`) and API unreachable. A successful
  sign-in starts the session below and goes back to the page the person wanted (`?returnUrl=`, a path on this site only).
- **`/signup`** (UI01_T2): full name, organisation name (the API creates the organisation at signup and it cannot be renamed), work
  email and password, with the password rule (8 to 128 characters, the API's own) ticking over as the person types. Success shows
  "Check your email" with a resend button that waits 60 seconds. An email that already has an account gets **the same screen**, so the
  page never says whether an address is registered; field reasons from the API, a rate limit (live countdown) and an unreachable API
  each have their own message.
- **`/verify-email`** (UI01_T4), the page the verification email opens. The link's token is held only in a form field: `app.js` takes it
  out of the address bar and the history entry, then sends the form (a POST, so an email scanner that only fetches the page cannot
  use the link up; without scripts the person presses the button). The result is shown on a clean address: verified (continue to
  sign in), or "this link can't be used" with an email box to get a new one (same neutral confirmation for any address, a resend
  button that waits 60 seconds, a rate-limit message with the wait). An unreachable API keeps the link on the page for another try.
  Pages send `Referrer-Policy: no-referrer` and are never cached, and the token is never logged.
- **`/forgot-password` and `/reset-password`** (UI01_T5). Forgot: one email box, and the same "check your email" screen whatever the
  API answers (so it never says whether an account exists), a 60-second resend button, a rate-limit wait, a calm message when the API is
  down. Reset: the emailed link's token is held only in the form and taken out of the address bar and history as the page loads (the
  form posts to a clean `/reset-password`); new password with its rule and a confirm box, the API's reasons beside the field (the link
  stays usable, because the API checks the password before it touches the link), then "Your password is changed" and on to sign in,
  or "This link can't be used" with a way to ask for a new one. There is no separate "checking your link" screen here: the API has
  no way to check a reset link without using it, so the form shows at once and the link is only used when the password is sent.
- **`/accept-invitation`** (UI01_T6). A new person chooses a password (with the rule and a confirm box) and joins; a person who already
  has an account accepts while signed in, as themselves, with no password. The API cannot say whether the invited email is new, so the
  page asks anonymous visitors for a password and, if the API answers "this email has an account", sends them to sign in and back. The
  link's token is held only in the form (taken out of the address bar and history by `app.js`) and, while the person signs in, in an
  encrypted, HttpOnly, one-hour cookie (`invitation_pending`), so it never travels in the login address; the cookie is cleared as soon
  as the invitation is used or can never work. Signed in as the wrong person: it says so and offers "Sign out and switch account",
  which returns to this page after the next sign-in. Expired, used or withdrawn invitations, rate limits and an unreachable API each
  have their own message. Success leads to `/` until the organisation picker exists.
- **Secrets on the pages** (UI01_T7): the three email-link pages (`/verify-email`, `/reset-password`, `/accept-invitation`) keep the token only
  in one hidden field, post to a clean address, have `app.js` remove it from the address bar and history, send
  `Referrer-Policy: no-referrer` and `Cache-Control: no-store`, and never log it. A password field never renders a value, so a form that is
  shown again (a validation error, a rate limit) cannot send a password back into the page, and each password field says whether it
  holds an old (`current-password`) or a new (`new-password`) password. `LinkTokenSecurityTests` covers each page.
- **`/choose-organisation`** (UI05_T1), the page everyone lands on after signing in (`/` sends signed-in people there). It reads the
  person's organisations from `GET /api/auth/users/me` as them (their access token is renewed first when needed) and lists them by name:
  Active ones open the product picker (`/choose-product?tenantId=...`, the next ticket); Invited and Disabled ones are shown with why
  they can't be opened and are not links. Someone in exactly one active organisation is sent straight on (`?change=1` shows the list
  anyway); someone in none sees an empty state with the create form open; "Create another organisation" is a plain `<details>` form
  (`POST /api/auth/tenants`). A list that cannot be loaded shows a calm error with a short reference; a session the API no longer
  accepts goes back to sign in. The shell is `PickerLayout` (logo, an account menu with sign-out, one centred column). The API sends
  no role per organisation, so rows show status only.
- **The tenant console** (`/console/{tenantId}/...`, UI-02), starting with **Members** (UI02_T1). `ConsoleSession` opens an organisation for the signed-in
  person: they must be an active member (`users/me`), then their sign-in is traded for a token for the Auth Service's own product
  (`POST /api/auth/token/exchange`, application `00000000-0000-7000-8000-00000000a07a`), kept on the server in `ConsoleTokenCache` until a minute
  before it expires and never shown or logged. What the token allows (`permissions`, `key:Level`) decides what the shell and pages show:
  navigation lists only built pages the person can read; a change they may not make is a disabled button with a tooltip naming the
  permission, and the API still enforces it. `TenantLayout` is the shell (sidebar, a drawer on small screens, header with the
  organisation and the person's menu). **Members** lists name, status, roles and products (cards on small screens), with search and a status
  filter, and enables or disables people: disabling asks first and says what it does; the change is a plain POST (`ConsoleEndpoints`) that
  redirects back with a notice (with Undo) or an error code the page explains in plain words (last Owner, only an Owner can disable an
  Owner, not accepted yet, no free seat in named products, no permission, API down). Active organisations in the picker have a Manage
  link.
- **Invitations** (`/console/{tenantId}/invitations`, UI02_T2 and T3). The pending list shows email, status (expired ones first and flagged), roles, products
  (named when the person may read subscriptions, counted otherwise), who invited, when it was sent and when it expires. **Resend** (needs
  `members.invite:Full`) shows the API's one-minute wait as a live countdown worked out from when it was last sent; resending too soon, an
  invitation already accepted, an expired one whose product has filled up, and a missing invitation are each explained. **Withdraw** (same
  permission) asks first, naming the person (`?revoke=`), then removes the invitation. **Invite people** opens a dialog (`?invite=1`, plain HTML): one or
  many addresses (a line or comma each, up to 20), 1 to 10 roles from the role list (Owner only offered to an Owner), and optional product access
  with seats shown (full or unsubscribed products can't be chosen). Each address is invited in turn; a refusal (already a member, Owner
  role restricted, product not subscribed, no free seat in named products, role gone, API down) is explained and only the addresses that still
  need sending stay in the box. Inviting needs `members.invite:Full` and `roles.read`.
- **Roles** (`/console/{tenantId}/roles`, UI02_T4). Lists the organisation's roles (the built-in Owner first and locked), with how many people hold each and a
  one-line permission summary. **Delete** asks first; a role nobody holds says what deleting does, and a role someone still holds says how many people hold it
  and what to do next (give them a different role, with a link to Members) instead of offering the button. A refusal from the API is explained in the
  same terms. Create and Edit link to the role editor (the next ticket); without `roles.manage:Full` those buttons are disabled with the permission named.
- **Role editor** (`/console/{tenantId}/roles/new` and `/roles/{id}`, UI02_T5). A name, then one section per product the organisation uses (the Auth Service itself first) with a
  level for every permission: no access, view only, view and create, full access. The sections come from `GET /api/auth/tenants/me/permissions`, so every
  choice offered is one the API accepts. Saving sends only the permissions above no access (`POST` to create, `PATCH` to replace the set). A name already
  used, the API's own reasons and an unreachable API are explained and the choices are kept; permissions of a product that is no longer active are flagged
  (saving removes them); the built-in Owner role can't be edited. `app.js` warns before leaving a form marked `data-unsaved-guard` once it has been changed.
- **Assigning roles** (`/console/{tenantId}/members/{id}/roles`, UI02_T6), reached from a Roles action on each member. The roles the person holds are ticked; 1 to 10 can be
  chosen and the choice replaces what they have (`PUT`). The Owner role is only for an Owner to give or remove: for anyone else it is disabled, and if the member already
  holds it, it is sent along unchanged so it is not removed by accident. Choosing none is refused with a pointer to disabling the member; the API's refusals (a member needs
  a role, only an Owner can do that, the last Owner can't step down, something changed) are explained in plain words with the choices kept. The page says a change reaches
  the person within about 15 minutes. Needs `roles.assign:Full` plus read access to members and roles.
- **Product access** (`/console/{tenantId}/access`, UI02_T7). One card per subscribed product: its status, a seat meter ("3 of 5 seats used", **Almost full** from 80%, **No seats left** at the
  limit, "no seat limit" when unlimited; the numbers come from the subscriptions list), who has access, and a way to give it. **Give access** offers only people who don't have it and
  aren't disabled (a disabled person keeps their access row but uses no seat); a full product disables it with the reason; a suspended or cancelled product can't be given to anyone.
  **Remove access** asks first (seat freed; takes effect at their next token, within about 15 minutes). Both are plain POSTs that redirect back with a notice or an error code
  explained in plain words (no seat, disabled member, product not active, member gone, no permission, API down). Needs `access.manage:Full` to change, and read access to
  subscriptions and members to see.
- **Permission-aware console** (UI02_T8). The console token's permissions decide what each page offers: an admin who may only read sees the lists but every write is a disabled button with a
  tooltip naming the permission, or absent; a forced `?disable=`, `?delete=`, `?revoke=` or `?invite=1` link shows no confirmation or dialog; the editor pages say which permission is
  needed; a list the API refuses with 403 reads as "you can't see this", not a broken page; and a forced write the API refuses comes back as "You don't have permission to do that"
  naming the permission, never a raw code. The server is still the authority. `PermissionAwareConsoleTests` runs these across every console page.
- **API keys** (`/console/{tenantId}/api-keys`, UI03_T1). Lists keys masked, with product, permission count, status (active, expiring, expired, revoked) and dates. **Create API key**
  opens a dialog: a name, which product the key is for (a plain form that reloads the permission list), and a level for each permission, limited to what the creator holds
  (for the Auth Service itself; the API checks other products). The key's raw value comes back once: `OneTimeSecrets` keeps it on the server for the creating session for two
  minutes and the redirect carries only a random reference, so it is never in an address, never logged, and a reload or another person finds nothing. It is shown in a dialog
  with the warning "You won't see this again", a read-only field, a Copy button that appears once scripts load, and one button, "I've saved it".
  **Rotate and revoke** (UI03_T2): an active key's row has Rotate and Revoke, a key being rotated out (Expiring) only Revoke, and a finished key nothing. Rotate asks how long the old
  key keeps working (not at all, 1 hour, 24 hours suggested, 3, 7 or 30 days), then shows the new value in the same once-only dialog, with a note saying when the old key stops.
  Revoke is a confirmation naming the key and what happens; both are plain posts, anti-forgery checked, and the dialogs only open for someone who may manage keys. The API's reasons
  (not active, not found, no permission, down) are explained in plain words.
- **Subscriptions** (`/console/{tenantId}/subscriptions`, UI03_T3). One row per product the organisation uses: a status badge (Active, Suspended, Cancelled) with a sentence on what it
  means for people, and seats used against the limit as the API reports them (a meter with "Almost full" at 80% and "No seats left" at the limit, or "no seat limit"). Working
  products come first. Active products link to Product access (for someone who may manage it); a banner says how many products aren't active. Read-only: subscriptions are
  created and changed by the platform administrator, so there are no actions here. Each product also shows its **plan** and its **limits** in words ("Reachable contacts:
  75,000 contacts", "Unlimited", "On"/"Off" for a feature), with "Customised for Acme Ltd" beside a limit an override sets (ENT-06); the reason for an override is never shown.
- **Organisation in the header** (UI03_T5). Every console page reads `GET /api/auth/tenant/me` with the console token and shows the organisation's name with its status as a badge (Active,
  Trial, Suspended; "Status unknown" if the profile can't be read, the page still works), and in the menu for small screens. A suspended organisation gets a banner on every page saying
  what is blocked: people can't open its products, its API keys have stopped working and no new products can be added.
- **Audit log** (`/console/{tenantId}/audit`, UI03_T4). The organisation's own entries, newest first: when (UTC), who, what in plain words (action codes have readable names; a code with no
  name reads as its last words) and the source address, with the entry's detail underneath. Filters: what happened, from, up to and including, and "Only this person" on any entry. **Load more**
  asks the API for 50 more, up to 200 (the most it allows), then says to narrow the filters. The organisation always comes from the token, never the address; reading the log is itself recorded by
  the API. The API returns only an id for who did something, so a person other than you reads as "A person (a1b2c3d4)"; you are "You" and a product is named when the organisation has it.
- **Platform console** (`/platform`, UI04_T6 and UI04_T7). For the people who run the platform, never linked from an organisation's console. A dark header always says "Platform admin"
  and the console is desktop only ("Use a larger screen" below 1024 px). **The API decides who may enter**: the web app makes one cheap read that only platform admins may make
  (`GET /api/auth/admin/webhooks?limit=1`, which is not recorded in the audit log) with the person's own sign-in token, and never trusts a claim, cookie or address from the browser.
  If the API says no, the shell shows a plain "You don't have access to this page" (status 403) with no navigation, and the page behind it is never drawn, so no admin data is read;
  until the API has answered, nothing of the page is drawn either (fail closed). An ended sign-in goes to sign-in, and an API that can't answer is a calm error, not "not allowed".
  `/platform` leads to the first part that exists. **Audit log** (`/platform/audit`): every organisation, newest first, with the organisation and a readable event name; filters for
  what happened, organisation id, a date range and "Only this person" / "Only this organisation"; Load more up to 200. Viewing it is itself recorded.
- **Organisations** (`/platform/organisations`, AUTH-268). Every organisation by name with a status badge (Active, Suspended), how many people it has and when it was created, and a name search. **Suspend** and **Reactivate** each ask first, in a dialog naming
  the organisation and what it does (a suspension: nobody there can open products or manage it, even when signed in, its API keys stop, and nothing is deleted), and need a reason from a short list, which goes into the audit log with the admin's name.
  Without a reason nothing is sent and the question comes back. An organisation that is not in the list, or is already in the state asked for, opens no question. Needs a platform admin.
- **Limits** (`/platform/products/{id}/limits`, ENT-06). A product's limits by key: label and description, unit ("On or off" for a `flag`) and default ("Unlimited" when it has
  none). **Add a limit** and **Edit** use one dialog (key, label, description, unit, default or "Unlimited by default"); when editing, the key is shown but can't be changed. The page
  says a limit is kept for good and that a new limit or default reaches every organisation at once. Typing mistakes are explained before the API is asked; the API's reasons
  (bad key, 100 limits, no permission, down) are shown in the dialog.
- **Plans** (`/platform/products/{id}/plans`, ENT-06). Each plan with its status and every limit's value ("default (…)" when the plan leaves it out). **Create a plan**,
  **Edit**, **Copy** (a new plan starting from this one's values, with a new key to choose), **Activate**/**Deactivate**, and **Delete** only for a plan never given to an
  organisation (it asks first). The editor has one row per limit: a number, "Unlimited", or empty for the default. **Saving an edit first shows how many organisations it
  changes** ("12 of the 40 organisations on Growth get new limits", from the API's preview) and asks again; an edit that changes nobody's numbers is saved straight away.
- **An organisation's products** (`/platform/organisations/{id}`, the **Products** button on the organisations list): each product it uses with status, plan and seat limit.
  **Plan and limits** (`/platform/organisations/{id}/products/{productId}`) shows every limit with its value and where it comes from (Override, Plan, Default), an override's reason,
  who set it and when; **Change plan** (active plans only, or no plan), **Override** a limit (value or Unlimited, and a reason of up to 200 characters, required), and **Clear** an
  override (asks first). The product is told about every change (ENT-04).
- **Plan history** (`/platform/entitlement-history`, ENT-06). Every change to limits, plans, plan assignments and overrides, newest first: when, what changed in words, the product
  and organisation by name, from and to, why, and who (a platform admin, the product, or Auth Service). Filter by product, organisation and plan key; Load more up to 200.
- **Webhook events** (`/platform/webhooks`, UI04_T4). What the platform has tried to tell products about, newest first: product, the event in plain words, a status badge (Pending, Delivered,
  Failed), attempts, what happened or happens next (delivered at, next try, gave up at) and the short reason such as `HTTP 503`. Filter by status and product; Load more up to 200. A
  **Failed** event offers **Send again**, which asks first, naming the event and product, then calls the API as the signed-in person. The API's reasons (not failed any more, not found, no
  permission, down) are explained in plain words. Callback addresses and secrets are never shown, and a person the API doesn't accept as a platform admin changes nothing.
- **Signing keys** (`/platform/signing-keys`, UI04_T5). Lists the public keys the platform publishes (`GET /.well-known/jwks.json`: key id, type, algorithm, use; the page reads them without a
  sign-in because they are public). **Rotate now** is an emergency action and cannot be set off by accident: it opens a question that says plainly what happens (a new key signs at once, every
  earlier key leaves the list so every token already issued stops working, people have to sign in again including you, it can't be undone and is audited under your name) and asks for the word
  ROTATE to be typed. Anything else rotates nothing and the API is not asked; the question stays open with a message. The JWKS has no schedule, so none is shown.
- **Products** (`/platform/products`, UI04_T1 and UI04_T2). Every product on the platform from the admin list, available or not: name and key, a status badge (Available, or Not available with
  what to do next), how many permissions it has, and where it opens. **Register a product** (name, key, token audience) shows the new client id and secret **once** in the same server-held,
  session-bound, two-minute, take-once dialog as API keys, and says it isn't available yet. **Make available** is offered only for a product with permissions; **Withdraw** asks first and says
  nobody can open it and nobody can subscribe until it is available again, and that subscriptions and seats are not changed. **Opens at** sets or clears the launch address (an https address with no
  sign-in details or fragment; the API's reasons are shown in the dialog). **Replace secret** asks how long the old secret keeps working (not at all, 1 hour, 24 hours suggested, 3, 7 or 30 days),
  then shows the new secret once with when the old one stops, in plain words. Every change is a plain post, anti-forgery checked, that asks the API whether the person may be there first; the API's
  reasons (key or audience taken, no permissions yet, gone, no permission, down) are each explained. **Permissions** (`/platform/products/{id}/permissions`, UI04_T3) lists a product's permission catalog by key (key, label, description, date added), and **Add permissions** takes several at once, one per line as `key | Label | optional description` (lines that aren't a key and a label are explained before the API is asked, and the API's own reasons appear in the dialog with what was typed kept). The page says the list **only grows**: a permission is never removed because a role may grant it, and adding a key that is already there changes its label and description. After a registration the dialog offers **Add its permissions**, and a product that has permissions but isn't available offers **Make available** right there.
- **Choosing a product** (`/choose-product?tenantId=…`, UI05_T2 and UI05_T6). After choosing an organisation: the organisation with a "Change" link, then the products the person can open there, from
  `GET /api/auth/users/me/applications`. A product they have a seat in has an **Open** button; the others are greyed out with their own reason ("You don't have a seat. Ask an admin at Acme Ltd for access.",
  "Not included in Acme Ltd's subscription.", "…subscription to X is suspended.", "…has ended.", or "It isn't ready to open yet" when no address is set). When **exactly one** product can be opened, and the person
  has no admin console to choose either, it **continues by itself** ("Opening Acme Ltd · Helpdesk…", with Choose another); `stay=1`, an admin console or a failure always show the list instead, so it can never loop.
  Anyone who may read any part of the admin console also gets the **Admin console** entry (the first part they may read) and **Connect a product** (the names of connectable products and how connecting works).
  A suspended organisation says so, plainly, instead of "no access". Other members see "Nothing to open here yet" when there is nothing.
- **Opening a product** (UI05_T4, [decision 0007](docs/decisions/0007-hand-the-token-to-a-product-with-a-form-post.md)). Open is a `POST /choose-product/open` (anti-forgery checked). The web app takes the product's
  **launch address from the API's own answer**, never from the request, makes a fresh token exchange for that organisation and product, and answers with a small page whose form **posts the token to the launch address
  in the request body** (`access_token`, `token_type`, `expires_in`). That response carries `Referrer-Policy: no-referrer`, `Cache-Control: no-store` and a `form-action` that allows this site and exactly that one
  origin; every other page keeps `form-action 'self'`. The token is in no address, link or log. **A product receives it** at its launch address with a handler like:
  `app.MapPost("/signed-in", async (HttpRequest r) => { var form = await r.ReadFormAsync(); var token = form["access_token"].ToString(); /* check signature (JWKS), audience and expiry; start your session */ return Results.Redirect("/", false); });`
  then answers with a redirect (303) to its own page so the token is not left in history.
- **Names and suspensions in the console** (UI-06). Both audit logs show the actor's name when the API gives one ("Priya Shah", "Helpdesk") and fall back to "A person (a1b2c3d4)" only when it doesn't. When the
  API says an organisation is suspended (`tenant_suspended`, told only to its active members), every console page says "Acme Ltd is suspended" and what that means, through one shared component, instead
  of "You don't have access"; any other refusal reads as before and never mentions a suspension. On the product picker an admin with nothing to open is pointed at connecting a product, the reasons avoid
  possessives on organisation names, and the Open button is a full 44px touch target on a phone.
- **The signed-in session** (UI01_T1, [decision 0006](docs/decisions/0006-signed-in-session-kept-on-the-server.md)): the browser gets one
  `HttpOnly` cookie with a session id and never a token; the tokens stay on the server in an `ISessionStore` (in memory by default).
  The access token is renewed a minute before it runs out, one request at a time per session, because each refresh token works once.
  A session the API will not renew sends the person to `/login?reason=expired`; an unreachable API does not sign anyone out.
  `POST /logout` (form with an anti-forgery token) ends it here and at the API. `/account` is the first page that needs sign-in
  (`[Authorize]`). **One copy of the web app only** until a shared store and shared data-protection keys exist. Settings:
  `AuthService:Session:CookieName`, `RememberedDays` (30), `DefaultHours` (12), `RefreshBeforeSeconds` (60). Nothing logs a password,
  token or session id.
- **Accessibility** (AUTH-213): an automated check in the web tests covers 30 main screens (labels, names, headings, dialogs, ids, tab order)
  and the design tokens' contrast in light and dark; dialogs take focus when they open, keep Tab inside, and close on Esc. Sign-in, inviting a
  member and creating a role were checked with the keyboard alone.
- **Security headers** on every response: `Referrer-Policy: no-referrer`, `X-Content-Type-Options`, `X-Frame-Options: DENY`, a
  `frame-ancestors`/`form-action` policy, a script policy (`script-src 'self' 'nonce-…'`: scripts only from this site, the inline ones
  carry a new nonce per response; AUTH-271) and `Permissions-Policy`; HTML pages are `Cache-Control: no-store`. `Security__ScriptPolicyReportOnly=true`
  reports the script policy instead of enforcing it, for a first rollout.
- **`GET /healthz`** answers `ok` while the app runs, and says nothing about the API.
- **Not yet:** a shared session store for more than one copy of the console, a script-source content policy, and the Figma designs. (The auth screens,
  the picker, both consoles and the container image exist.)

`tests/AuthService.Web.Tests` tests it with no database and no Docker (`dotnet test tests/AuthService.Web.Tests`).

## Writing integration tests

Derive every API test class from `AuthApiTestBase` (`tests/AuthService.IntegrationTests/Infrastructure`). Each test gets
the real service running in-process, its own migrated database copy, and an `HttpClient` (`Client`) that calls it.
Call the same HTTP endpoints as a real client, not internal service methods.

```csharp
public sealed class MyTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    [Fact]
    public async Task TEN_TC1_Something() =>
        (await Client.GetAsync("/", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
}
```

## Continuous integration

`.github/workflows/ci.yml` runs on every pull request and every push to `main`: restore, build in Release (warnings are
errors), then the whole test suite against a throwaway PostgreSQL started by Testcontainers. A failing test fails the
**Build and test** job. Failing tests are shown by name, including their Test Case ID (e.g. `TST_TC6_...`), as
annotations on the pull request and in the workflow run's summary; the TRX results are kept as the `test-results`
artifact for 14 days.

**The merge gate is a repository setting, not part of the workflow.** To make a failing test block merging, require the
`Build and test` status check on `main` (Settings → Branches → branch protection, or a ruleset) and require pull
requests. GitHub offers this on private repositories only with a paid plan (GitHub Pro, Team or Enterprise); on the Free
plan the repository must be public. Until that is enabled, a red check is advisory only.

**The sample product.** The `sample-product` job packs `AuthService.Authorization`, `AuthService.Entitlements` and `AuthService.Entitlements.Testing`
and runs `samples/SampleProduct.Tests` against them, so the packages are exercised the way a product uses them, with no project reference. Locally:
`dotnet pack` each of the three into `artifacts/packages` with one version (`-p:Version=0.0.0-dev.1 -p:EntitlementsVersion=0.0.0-dev.1`), then
`dotnet test samples/SampleProduct.Tests -p:AuthorizationPackageVersion=0.0.0-dev.1 -p:EntitlementsPackageVersion=0.0.0-dev.1` (a new version each
time, because NuGet caches a version once restored). Releasing is a separate workflow per package, triggered by a tag; see the packages' READMEs.
The sample's `/contacts/import` refuses an import past the organisation's `contacts.reachable` limit, which arrives by signed webhook.

## Configuration

| Setting | Meaning |
|---|---|
| `ConnectionStrings:AuthDb` | PostgreSQL connection string. Set in `appsettings.Development.json` for local runs. |
| `Auth:Tokens:KeyEncryptionKey` | The secret that encrypts signing keys before they are stored: 32 random bytes, base64 (`openssl rand -base64 32`). **Required outside Development and Testing**: the API refuses to start without it. Pass it as a secret (`Auth__Tokens__KeyEncryptionKey`), never in a committed file. **Losing it means losing every stored signing key.** |
| `Auth:Tokens:SigningKeyRotationDays` / `SigningKeyPrePublishHours` / `SigningKeyPostRetireHours` | How long a key signs (default 90 days), how long before that it is published (24 h), and how long it stays published after (24 h). |
| `Auth:Audit:RetentionDays` / `RetentionCheckSeconds` / `RetentionEnabled` | How long audit entries are kept (default 365 days, at least 30), how often the cleanup job runs (default every 86,400 s, once a day, and once at startup), and whether it runs at all. |
| `Auth:Cleanup:Enabled` / `IntervalSeconds` / `*Days` | The hourly cleanup of finished rows (AUTH-270): refresh tokens 7 days after they expire (a revoked one waits too, for reuse detection), verification and reset links 7 days after use or expiry, sent emails 14 days, delivered webhook events 14 days and failed ones 30, previous product secrets 7 days after they stop working. Batches of 500; one instance at a time. |
| `Auth:Tokens:SigningKeyRefreshSeconds` | How often each instance reloads the keys and checks whether it is time to rotate. Default 60, at most 86400. |
| `Auth:Tokens:Issuer` | `iss` claim of issued tokens. Default `AuthService`. |
| `Auth:Proxy:TrustedProxies` / `TrustedNetworks` / `ForwardLimit` | The reverse proxies in front of the service: addresses (`10.0.0.5`) and/or ranges (`10.0.0.0/8`), as arrays (`Auth__Proxy__TrustedProxies__0`). Only from these is `X-Forwarded-For` believed, and then the client address replaces the proxy's in per-IP rate limits and audit entries; from any other address the header is ignored. `ForwardLimit` (default 1, 1 to 10) is how many hops, counted from the right, to believe. **Leave unset if nothing sits in front, and set it whenever something does**: a typo stops the service from starting. |
| `Observability:AllowedNetworks` | Ranges allowed to read `/metrics` besides loopback, as an array of CIDR ranges (`Observability__AllowedNetworks__0=10.0.0.0/8`). Anyone else gets a plain 404. Blank values are ignored; a typo stops the service from starting. |
| `Auth:Tokens:AccessTokenMinutes` | Identity access token lifetime. Default 15. |
| `Auth:Tokens:RefreshTokenDays` | Refresh token lifetime. Default 30. |
| `Auth:TokenExchange:UserLimit` / `UserWindowMinutes` | How many token exchanges one signed-in person may make per window before they get 429 with `Retry-After`. Default 30 per 1 minute. |
| `Email:Provider` | Who sends email: `Brevo`, `File` (writes each email to a file) or `InMemory` (tests). **Required outside Development and Testing**, where it defaults to `File` and `InMemory`. |
| `Email:BrevoApiKey` | Brevo API key. **Required for `Brevo`.** A secret: pass it as `Email__BrevoApiKey`. |
| `Email:FromAddress` / `Email:FromName` | Sender of every email. `FromAddress` must be a sender verified with Brevo. |
| `Email:PublicBaseUrl` | Address that links in emails point at (the page that handles `/verify-email`, `/reset-password`, `/accept-invitation`). |
| `Email:FileDirectory` | Where the `File` provider writes emails. Default `artifacts/emails` under the API project. |
| `Email:MaxAttempts` / `Email:RetryDelaySeconds` | How often a failing email is tried (default 5 attempts, waiting 30 s, 2 min, 10 min, 1 h between them). |
| `Email:DispatchIntervalMilliseconds` / `Email:DispatcherEnabled` | How often the background worker looks for emails to send, and whether it runs at all. |
| `Auth:LoginProtection:MaxFailedAttempts` / `LockoutMinutes` | Wrong passwords in a row after which an account is locked, and for how long. Default 5 and 15, at most 100 and 1440. |
| `Auth:Tokens:ServiceTokenMinutes` | How long a product's service token is valid. Default 10. |
| `Auth:Tokens:ProductTokenMinutes` | How long a product token (token exchange) is valid. Default 15. It bounds how stale the permissions inside can get. |
| `Auth:Invitations:TokenDays` / `ResendCooldownSeconds` | How long an invitation link works (default 7 days), and how long after a link is emailed it cannot be emailed again (default 60 seconds). |
| `Auth:ApiKeys:RotationGraceHours` | How long an API key keeps working after it is rotated. Default 24. |
| `Auth:Webhooks:RetryWindowHours` / `RetryDelaySeconds` / `TimeoutSeconds` | How long a webhook is retried (default 24 hours), the delays between tries (default 1 min, 5 min, 30 min, 2 h, 6 h, 12 h) and how long to wait for a product to answer (10 s). |
| `Auth:Webhooks:SecretOverlapHours` | How long a rotated-out webhook secret keeps signing (SUB-07). Default 24; a rotation can ask for 0 to 720. |
| `Auth:Webhooks:AllowPrivateAddresses` | Allows plain `http` and private callback addresses. Development and tests only; default off. |
| `Auth:Webhooks:DispatcherEnabled` | Turns the webhook worker off, so events wait. Default on. |
| `Auth:Applications:SecretGraceHours` | How long a product's old client secret keeps working after a rotation. Default 24. |
| `Auth:RateLimit:Store` / `CleanupSeconds` | Where the rate-limit counters are kept (PLT-04): `Postgres` (default; shared by every instance, in the `rate_limit_counters` table) or `Memory` (per process, for development, tests and one instance). Expired counters are removed every `CleanupSeconds` (default 60). If the shared store cannot be reached the limited endpoints answer **503** `rate_limit_unavailable` and never let the request through. See `docs/decisions/0008-rate-limit-counters-in-postgresql.md`. |
| `Auth:Applications:TokenIpLimit` / `TokenIpWindowMinutes` | How many service-token requests one IP may make per window, across all products, before getting 429. Default 60 per minute. |
| `Auth:LoginProtection:IpLimit` / `IpWindowMinutes` | How many login requests one IP may make per window, across all accounts, before getting 429. Default 20 per minute. |
| `Auth:EmailVerification:TokenHours` | How long a verification link works. Default 24. |
| `Auth:EmailVerification:ResendCooldownSeconds` | An account sent a link less than this long ago is not sent another. Default 60. |
| `Auth:EmailVerification:ResendIpLimit` / `ResendIpWindowMinutes` | How many resend requests one IP may make per window before getting 429. Default 10 per 10 minutes. |
| `Auth:PasswordReset:TokenMinutes` | How long a password reset link works. Default 60. |
| `Auth:PasswordReset:RequestCooldownSeconds` | An account sent a reset link less than this long ago is not sent another. Default 60. |
| `Auth:PasswordReset:IpLimit` / `IpWindowMinutes` | How many forgot or reset requests one IP may make per window before getting 429. Default 10 per 10 minutes. |

**Local secrets.** In Development, keep secrets such as the Brevo API key out of the repository with .NET user secrets (read in
Development only, so the tests never see them):

```bash
dotnet user-secrets set "Email:BrevoApiKey" "<your key>" --project src/AuthService.Api
dotnet user-secrets set "Email:FromAddress" "<a sender verified in Brevo>" --project src/AuthService.Api
```

Then run with `ASPNETCORE_ENVIRONMENT=Development` and `Email__Provider=Brevo`. Do not run `dotnet user-secrets list` where others can
see your screen: it prints the values.

### Signing keys and the JWKS

Tokens are signed (ES256) with keys the service creates and keeps itself, in the `signing_keys` table, so every instance agrees
on them. The private half is encrypted (AES-256-GCM) with `Auth:Tokens:KeyEncryptionKey` and is never stored or logged in plain
text. In Development and Testing a fixed, publicly known encryption key is used, so a development database survives restarts;
it is worthless for anything real, which is why production must set its own.

The public keys are published, with no authentication, at **`GET /.well-known/jwks.json`**, so product APIs can check a token's
signature locally. The `kid` in a token's header names the key that signed it.

Keys rotate on a schedule, and the timing is chosen so no token is ever signed by a key a product has not been told about, and no
token already issued suddenly stops validating:

1. A new key is **published 24 hours before it starts signing**. Every instance reloads the keys about once a minute, so all of
   them, and every product that caches the JWKS (5 minutes), know the key long before a token carries it.
2. Every **90 days** the new key takes over signing.
3. The previous key **stays published for 24 hours after** it stops signing, so tokens issued just before the switch still validate
   (identity tokens last 15 minutes).

If rotation is overdue (the service was down), the next key still waits the full 24 hours before signing. An **emergency
rotation** replaces the key immediately and removes the old one from the JWKS at once, invalidating the tokens it signed. It
is triggered by a platform admin with `POST /api/auth/admin/signing-keys/rotate` (see "Platform admins" below).

Changing `KeyEncryptionKey` makes the stored keys unreadable. Re-encrypting them under a new secret is not built yet.

### Health checks and metrics

Three endpoints, none of which needs a login, so a platform's probes can use them (PLT-05, AUTH-202):

| Endpoint | Answers |
|---|---|
| `GET /health/live` | `200` `{"status":"alive"}` while the process runs. It checks nothing else, so a database outage does not get the service restarted. |
| `GET /health/ready` | `200` when the database is reachable with every migration applied and a signing key can sign right now; otherwise `503`. The body is `{"status","checks":{"database","signingKey"}}` with `ok` or `failed` and nothing about why (no connection string, no error text); the reason is logged as `Not ready: ...`. A release started before its migration stays `503` until the migrate job has run. |
| `GET /metrics` | Prometheus text, only from loopback and the networks in `Observability:AllowedNetworks`; anyone else gets `404`. |

The metrics are request counts and a latency histogram by method, route **template** and status (`auth_http_requests_total`,
`auth_http_request_duration_seconds`), refused logins by reason (`auth_login_failures_total`), what waits in the email and webhook
outboxes and for how long (`auth_email_outbox_messages`, `auth_webhook_outbox_messages`, `..._oldest_pending_age_seconds`), and the age
of the signing key (`auth_signing_key_age_seconds`). No label holds an email address, a name, an id or a token. Setup and suggested
alerts are in [docs/deployment.md](docs/deployment.md), "Health checks and metrics".

### Email

Email is never sent inside a request. A feature queues it in the `email_outbox` table, in the same transaction as the
change that caused it, and a background worker sends it through the configured provider. A failing email is retried with
growing delays and logged; after the last attempt it is marked `Failed`. Switching provider is a configuration change only.

Logs mention an email's id, template and attempt number, never its address, token or link. The `email_outbox` row keeps the
token only until the email is sent or given up on. In Development, open the files the `File` provider writes to follow a
verification link.

### Login protection

Login is protected against password guessing in two ways:

- **Per account:** each wrong password is counted. The fifth in a row locks the account for 15 minutes. A locked account is
  refused even with the right password, with exactly the same 401 as a wrong password, so an attacker learns nothing. Attempts
  during a lock neither count nor extend it, and a right password clears the count. The check costs the same time whether or
  not the account is locked or exists.
- **Per IP address:** one address may make a limited number of login requests per minute across all accounts, then gets 429
  with `Retry-After`. Behind a reverse proxy, list the proxy in `Auth:Proxy` (see Configuration) so this is the client's address and not the
  proxy's.

The lockout is logged by user id, never by email. The audit log (AUD-01) records it too (`auth.login.failed`, `auth.account.locked`), and
password reset (TEN-10) clears the count.

### Audit log

Security events are recorded in the `audit_entries` table so who did what, when and in which tenant can always be traced. Each
entry has **who** (user, product, API key, the system, or anonymous), **what** (a stable code such as `auth.login.succeeded`),
**when**, the **tenant** if there is one, the caller's **IP address**, and an optional short code of detail (`wrong_password`).

What is recorded: signup, tenant creation, login success and failure (with the reason: wrong password, unknown account, locked,
disabled, email not verified), lockouts, email verification, completed password resets, refresh-token reuse, signing-key creation and
rotation, platform-admin actions (registering a product, its catalog, activation and secret rotation, reading the log), subscriptions,
suspensions and seat-limit changes, organisation suspensions and reactivations, role creation, changes and deletion, member role, access and status changes, invitations sent, accepted, resent and withdrawn, and
reads of the tenant's own log. API-key events are recorded when those stories land. The codes live in `AuditActions`.

- **Written with the action, not after it.** An entry is saved in the same transaction as the action it records, so it exists if
  and only if the action happened. A signup that rolls back leaves no entry.
- **No secrets, by construction.** The only free text is a short code of up to 128 characters (lowercase letters, digits, dots,
  underscores and hyphens, such as a membership id and a product key), so a
  password, token or address cannot be recorded by mistake. A failed login for an unregistered email records nothing about the
  email that was tried.
- **Append-only, enforced by the database.** Triggers refuse every `UPDATE`, every `TRUNCATE`, and every `DELETE` except the
  retention job's, which switches on a setting that lasts only for its own transaction. No endpoint edits or deletes entries.
  A database user that owns the table can still change the triggers. With the restricted role that `deploy/db-roles.sql` makes,
  the API cannot: it has no `UPDATE` or `DELETE` on this table, and retention goes through a database function that keeps the
  last 30 days.
- **Kept for a year.** A daily job deletes entries older than `Auth:Audit:RetentionDays` (365, at least 30).
- **The IP is the caller's**: the connection's address, or, behind a proxy listed in `Auth:Proxy`, the client address it forwards; if the
  proxy is not listed, the proxy's own address.

A platform admin reads the whole log with `GET /api/auth/admin/audit` (see "Platform admins" below).

**A tenant admin reads their own tenant's entries** with `GET /api/auth/tenants/me/audit`, called with a **tenant-admin token** (see
"Working on a tenant") that holds `audit.read` at `ReadOnly` (the Owner does).

- The tenant is the token's `tid`; a `tenantId` in the query string is ignored, and entries that belong to no tenant (such as failed
  logins) are never shown. Another tenant's entries cannot be reached.
- Every entry carries **`actorName`** (AUD-02), on both reads: a person's display name or, without one, their email; a product's name; `null` for an anonymous or system actor. A tenant admin is only told the name of a person who belongs to **their own** organisation, so someone from another organisation (or a platform admin acting from outside) stays unnamed and their email is not shown; a platform admin sees every name.
- It pages exactly like the platform read: newest first, `limit` 1 to 200 (default 50), filters `action` and `actorId`, and the
  returned `next` values passed back as `before` and `beforeId`.
- Reading the log is itself recorded (`auth.tenant.audit_read`), after the query, so a read never lists itself.

### Paging (PLT-08, AUTH-205)

Every list endpoint answers a page, not the whole list: **`{ "items": [...], "next": ... }`**. `next` is where the following page starts,
and `null` on the last page. The lists are: members, roles, pending invitations, API keys and subscriptions of a tenant
(`/api/auth/tenants/me/members`, `/api/auth/roles`, `/api/auth/tenants/me/invitations`, `/api/auth/apikeys`,
`/api/auth/tenants/me/subscriptions`), the products a person can connect or open (`/api/auth/applications`,
`/api/auth/users/me/applications`) and, for a platform admin, `/api/auth/admin/applications` and a product's permissions. The audit log and
the webhook list were already paged this way.

- **`limit`** is 1 to 200 and defaults to 50. With no paging parameters the first page is returned, and a non-null `next` says more exist.
- **The cursor** is passed back exactly as returned. A list ordered by name (members by email, roles with the built-in ones first, products
  and permissions by name) returns `next: { after, afterId }` and takes `after` and `afterId`. A newest-first list (pending
  invitations, API keys) returns `next: { before, beforeId }` and takes `before` and `beforeId`, like the audit log.
- **The order is stable and total** (the sort key, then the row's id), so no row is skipped or repeated while paging. A row added between
  two requests appears only if it belongs after the cursor.
- **A bad `limit`, or half a cursor (only `after`, only `beforeId`), is a 400.** A cursor is only a position in the list, never a tenant or a
  row, so a cursor from another tenant just starts somewhere in the caller's own rows and shows nothing of that tenant's.
- The web console reads whole lists with `AuthApiClient.GetAllAsync`, which follows `next` (200 rows a page, up to 50 pages) and fails the
  whole read if any page fails.

### Platform admins

A few operations belong to whoever runs the platform, not to any tenant: rotating the signing keys, reading the whole audit log,
and registering products. They live under **`/api/auth/admin/*`** and need a **platform admin**: a user with the
`is_platform_admin` flag set.

- **The flag can only be set in the database.** No endpoint and no request field can change it, and no request or response type
  has a field for it. Everyone starts as `false`. To make someone an admin, run SQL against the database, for example
  `UPDATE users SET is_platform_admin = true WHERE email = 'ops@example.com';`.
- **It is checked on every request, not stored in the token.** Granting or revoking it takes effect immediately, even for a token
  already issued, and no token can carry the privilege.
- **It opens the admin area and nothing else.** An admin is an ordinary user everywhere else, and gets no access to any tenant's data.
- **The policy is applied to the whole `/api/auth/admin` group**, so an endpoint added there cannot be left open by accident. A test
  checks that every endpoint under that path requires it.
- No token gets 401. A token that is not an identity token (it carries an audience) or whose user is not an admin gets 403.
- Every admin action is audit-logged under the admin's own identity.
- **Suspending an organisation** (AUTH-268) is an admin action too: `PUT /api/auth/admin/tenants/{id}/status` with `{"status": "Suspended" | "Active", "reason": "<code>"}`.
  The reason is required and is one of `non_payment`, `abuse`, `security`, `customer_request`, `resolved`, `other` (a code, not free text: the audit log keeps
  only short codes). A real change is audited (`auth.tenant.suspended` / `auth.tenant.reactivated`: the admin, the organisation, the reason code); setting the status it
  already has changes nothing. An unknown organisation is **404** `tenant_not_found`, a bad status or reason **400**. While an organisation is suspended it is
  refused where it is used, all with the code `tenant_suspended`: token exchange (**403**), **every tenant-admin request** (**401**, checked against the organisation
  on each call, so a token issued before the suspension stops working at once and works again after reactivation, and the console then shows "is suspended"),
  accepting an invitation (**403**; the link is not used up), subscribing and a product changing the seat limit (**409**), and API-key validation (**401**
  `invalid_api_key`). Nothing is deleted. See decision 0013.

| Endpoint | What it does |
|---|---|
| `POST /api/auth/admin/signing-keys/rotate` | Emergency rotation: a new key signs now and the old one leaves the JWKS at once, so tokens it signed stop validating (including the caller's own). |
| `GET /api/auth/admin/audit` | The whole audit log, newest first, across all tenants. Filters: `action`, `tenantId`, `actorId`. Paging: `limit` (1 to 200, default 50), then pass the returned `next` values back as `before` and `beforeId`. Reading it is itself audited. |
| `GET /api/auth/admin/tenants` | Every organisation by name (AUTH-268): `id`, `name`, `status` (`Active` or `Suspended`), `memberCount` (memberships in any status), `createdAt`. Paged like the other lists. |
| `PUT /api/auth/admin/tenants/{id}/status` | Suspend or reactivate an organisation, with a reason code (see "Suspending an organisation" above). `200` with the organisation. |
| `GET /api/auth/users/me/applications?tenantId={id}` | (Identity token, not admin.) The products the signed-in person can open in one organisation (APP-09): every active product by name with `state` (`Available`, `NoAccess`, `NotSubscribed`, `SubscriptionSuspended`, `SubscriptionCancelled`) and `launchUrl`, which is only given when `Available`. Needs an active membership in an organisation that is not suspended, else `403 tenant_access_denied`. `Cache-Control: no-store`. |
| `GET /api/auth/admin/applications` | List every product, active or not (APP-06): `id`, `key`, `name`, `isActive`, `permissionCount`, `launchUrl`, `createdAt`, by name. The built-in product is left out, and no secret, audience, client id or webhook address is returned. |
| `POST /api/auth/admin/applications` | Register a product (see "Applications" below). It can carry the product's `launchUrl`, its `permissions` and `activate: true` too, so it is ready in one call, saved all or nothing (ONB-01). |
| `POST /api/auth/admin/applications/{id}/subscriptions` | Subscribe an existing organisation to a product as the platform admin (`{"tenantId", "maxSeats"}`; ONB-02), see "Subscriptions". |
| `POST /api/auth/admin/applications/{id}/test-organisations` | Create an organisation owned by an existing verified person and subscribe it to a product (`{"name", "ownerEmail", "maxSeats"}`; ONB-02), see "Subscriptions". |
| `GET` / `PUT /api/auth/admin/applications/{id}/role-templates` | Read, or set (the whole set; `{"roles": [...]}`), the roles a product ships with (ONB-04), see "Roles a product ships with". |
| `POST /api/auth/admin/applications/{id}/role-templates/apply` | Copy the product's role templates into every organisation with an active subscription that lacks a role of that name (ONB-04). |
| `PUT /api/auth/admin/applications/{id}/name` | Change a product's display name (`{"name": "…"}`; ONB-01). Its key and audience never change. Recorded in the audit log. |
| `PUT /api/auth/admin/applications/{id}/launch-url` | Set (`{"url": "https://…"}`) or clear (`{"url": null}`) where the web console sends a person who chooses the product (APP-08). Absolute `https` only (plain `http` for localhost), no user name or password, no `#` fragment, at most 2000 characters. Recorded in the audit log. Also shown in the admin product list. |
| `GET /api/auth/admin/applications/{id}/permissions` | Read a product's permission catalog (APP-07): `key`, `label`, `description`, `createdAt`, `updatedAt`, by key, whether or not the product is active. Unknown and built-in products are `404 application_not_found`. |
| `POST /api/auth/admin/applications/{id}/permissions` | Register or update a product's permission catalog. |
| `PUT /api/auth/admin/applications/{id}/active` | Make a product available to subscribe to (`{"isActive": true}`), or withdraw it. |
| `POST /api/auth/admin/applications/{id}/secret/rotate` | Replace a product's client secret; the old one keeps working for a grace period (see "Product client credentials"). |

### Applications (products)

A **product** (for example WhatsApp SaaS) is registered by a platform admin with `POST /api/auth/admin/applications`, sending a
`key`, a display `name` and a `jwtAudience`.

- **`key`** is a short stable name: lowercase letters, digits and hyphens, up to 63 characters, starting and ending with a letter
  or digit. It is trimmed and lowercased, and unique across the platform (a duplicate gets **409** `application_key_taken`).
- **`jwtAudience`** is the `aud` value its tokens will carry. It is unique too (**409** `audience_taken`), so no two products can
  ever accept each other's tokens.
- A new product is **inactive** until its permission catalog is registered (APP-02): a tenant cannot subscribe to a product that has
  nothing to grant.
- Registration also issues the product's **client ID** (`cl_...`) and **client secret**. The secret is in that one response and
  **nowhere else, ever**: only its hash is stored (in its own table, so rotation can keep an old secret alive for a grace period),
  it is never logged or audited, and the response is sent with `Cache-Control: no-store`. A lost secret is replaced by rotation, not
  recovered (see "Product client credentials" below).
- The same registration call can also send `launchUrl`, `permissions` (the catalog entries below) and `activate: true`: it then saves
  the product, its catalog and its launch address and makes it available in one step, all or nothing (`activate` needs at least one
  permission). Callers that send only the three fields get what they always got. The console's Register a product dialog does this, and
  also takes the permissions as pasted JSON or from a file.
- A product's display name can be changed afterwards with `PUT /api/auth/admin/applications/{id}/name`; its key and audience can't.
- Registration is audit-logged under the admin, with the product's key as the detail.

#### Roles a product ships with

A product can come with roles, such as Marketer or Agent (ONB-04), so every organisation does not rebuild them. A platform admin keeps them
with `PUT /api/auth/admin/applications/{id}/role-templates` and a body of
`{"roles": [{"name", "description", "permissions": [{"key", "level"}]}]}` (the whole set: templates left out are removed, and an empty list
removes them all), or sends `roles` in the registration call beside `permissions`. A grant names a key of the product's own catalogue and a level
(`None`, `ReadOnly`, `CreateRead` or `Full`); an unknown key, a bad level, a repeated name (case ignored) and the name `Owner` are `400`, naming
the entry by position. At most 50 roles of 500 grants each.

- **The first time an organisation subscribes** (the product's own call, a platform admin's, or a test organisation), each template becomes an
  ordinary custom role in it, with the same name and grants. It is a **copy**: its admins edit or delete it freely, and changing a template
  later changes no copy. A role the organisation already has under that name (case ignored) is left exactly as it is, and subscribing
  again after a suspension or a cancellation adds nothing, so a role its admins deleted stays deleted. The audit log records
  `auth.application.role_templates_applied` (the organisation, the product key, and whoever subscribed it).
- **`POST .../role-templates/apply`** copies the templates into every organisation with an **active** subscription that lacks a role of that name,
  for those that subscribed before the templates existed. It answers `{"organisations", "rolesCreated", "rolesSkipped"}`. Nothing is overwritten;
  asking twice creates nothing the second time. A role created by someone at the same moment is `409 role_name_conflict` with nothing changed.
- The console's Roles page for a product (`/platform/products/{id}/roles`) lists them, edits the whole set as JSON and copies them to organisations.

#### Permission catalog

A product owns a **catalog** of the actions it can control, such as `campaign.create`. A platform admin registers it with
`POST /api/auth/admin/applications/{id}/permissions` and a body of `{"permissions": [{"key", "label", "description"}]}` (1 to 200
entries per request).

- A **key** is 1 to 100 lowercase letters, digits and `. _ -`, trimmed and lowercased. It is unique **within its product**, not
  across the platform, so two products can both have `report.export`. A key repeated inside one request, or any invalid entry,
  rejects the whole request with **400** and registers nothing.
- The call is an upsert. A new key creates a permission (**201** when the request added any). An existing key is **updated in
  place**, keeping its id, which is what roles will refer to, so grants of it survive a relabel (**200** when nothing new was added).
  An unchanged entry is left untouched.
- Registering **never removes** a permission. A key a product stops using stays in the catalog, because a role may still grant it.
  The response lists the whole catalog after the change, with how many entries were created, updated and unchanged.
- An unknown product id gets **404** `application_not_found`. Registrations of one product are serialised with a row lock, so two
  simultaneous ones cannot insert the same key twice.
- `PUT /api/auth/admin/applications/{id}/active` with `{"isActive": true}` activates the product, but only once it has at least one
  permission (otherwise **409** `no_permissions_registered`). `false` withdraws it. Repeating either is harmless, and only real
  changes are audited.
- Registering permissions, activating and deactivating are each audit-logged under the admin, with the product's key as the detail.

#### Limit definitions (plans and entitlements)

The first step of plans and entitlements (epic AUTH-277, ENT-01). A product names the numbers it limits, such as `contacts.reachable`; plans and
per-tenant overrides will give them values in the next stories. The Auth Service stores and hands out the numbers; the product enforces them and
counts its own usage.

A platform admin adds or changes limits with `POST /api/auth/admin/applications/{id}/limits` and a body of
`{"limits": [{"key", "label", "description", "unit", "defaultValue"}]}`, and reads them back with `GET` on the same route (paged by key).

- **Keys** follow the permission-key rules (lowercase letters, digits and `. _ -`, up to 100 characters, lowercased on the way in) and are unique
  within the product. A product can have at most **100** limits (`409 too_many_limits` past that).
- **`defaultValue` is required:** a whole number of at least 0, or `null` for unlimited. It is what a tenant gets when its plan says nothing. Leaving it
  out is **400**, so a forgotten field can never mean "unlimited".
- **`unit`** is display text only (`contacts`, `MB`). The unit **`flag`** marks an on/off feature, whose default must be `0` or `1`.
- **`seats`** is special: it will become the subscription's seat limit, so its value is at least 1 or `null`, never 0 (in limits and plans).
- Like permissions, the call is an upsert: a key is updated in place and **never removed or renamed**. Send the whole limit each time, because a left-out
  description or unit is cleared. **201** when something was added, **200** otherwise; only a real change is audited
  (`auth.application.limits_registered`).
- The product reads its own limits with its service token: `GET /api/auth/applications/me/limits`.

#### Plans

A **plan** is a named template of limit values for one product, such as Growth or Scale (ENT-02). A tenant's subscription will point at a plan
(ENT-03); each limit the plan sets applies to the tenant unless it has an override, and a limit the plan leaves out takes the limit's default.

| Call | What it does |
|---|---|
| `POST /api/auth/admin/applications/{id}/plans` | Creates a plan: `{"key", "name", "description", "isActive", "values": {"contacts.reachable": 50000, "journeys.live": null}}`. **201**. |
| `GET .../plans`, `GET .../plans/{planKey}` | Lists the product's plans by key (paged) or reads one. |
| `PUT .../plans/{planKey}` | Replaces the name, description and the **whole** set of values; a limit no longer listed falls back to its default. |
| `PUT .../plans/{planKey}/active` | `{"isActive": false}` stops the plan being newly assigned; tenants that have it keep it. |
| `DELETE .../plans/{planKey}` | **204**, but only for a plan that was never assigned; otherwise **409** `plan_in_use` (deactivate it instead). |
| `GET /api/auth/applications/me/plans` | The product reads its own plans with its service token. |

- Plan keys follow the limit-key rules and are unique within the product (**409** `plan_key_taken`). At most **20** plans per product (**409** `too_many_plans`).
- `values` must be sent, even as `{}`, so forgetting it never wipes a plan. Each value is a whole number of at least 0 or `null` (unlimited). A key that
  is not a limit of the product is **400** `limit_unknown`; an on/off (`flag`) limit only takes 0 or 1 (**400** `value_invalid`).
- Each answer has `canDelete`, false once the plan has ever been assigned. Creating, changing, activating, deactivating and deleting are audited
  (`auth.plan.*`, detail `<product key>.<plan key>`); a repeat with no change is not.


#### A tenant's plan, overrides and effective limits

A platform admin puts a tenant's subscription on a plan and can give the tenant exceptions (ENT-03, decision 0014). The tenant's **effective**
value for each limit is its override if it has one, otherwise its plan's value, otherwise the limit's default; every limit of the product is
always listed.

| Call | What it does |
|---|---|
| `GET /api/auth/admin/tenants/{tenantId}/subscriptions/{applicationId}/entitlements` | Plan, `version`, `maxSeats`, every limit with its `value` and `source` (`Default`, `Plan`, `Override`), and the overrides with reason, who and when. |
| `PUT .../plan` | `{"planKey": "growth"}` (an active plan; **409** `plan_inactive` otherwise) or `{"planKey": null}` for no plan. |
| `PUT .../overrides/{limitKey}` | `{"value": 75000, "reason": "Goodwill after the outage"}`. `value` must be sent (null is unlimited); the reason is required, up to 200 characters. At most 100 per tenant. |
| `DELETE .../overrides/{limitKey}` | Removes the override; the value falls back to the plan or the default. |
| `GET /api/auth/admin/entitlement-history` | Every change to limits, plans, assignments and overrides, newest first; filter with `applicationId`, `tenantId`, `planKey`. |

- **Versions:** each subscription has a `version` that rises by one only when its effective set changes (a value, or which limits are overridden).
  A plan edit that a tenant's override hides leaves that tenant alone. A new subscription starts at 1. Products will use it to ignore old or
  repeated events (ENT-04).
- **Seats:** when the product has a `seats` limit, the effective `seats` value is the subscription's seat limit (`maxSeats`), always. The
  product's existing `PATCH .../seats` call, and a `maxSeats` sent while subscribing, then become a `seats` override marked as set by the product.
- A plan that was ever assigned can never be deleted, only deactivated. A deactivated plan stays on the tenants that have it.
- Override reasons are kept in the entitlement history, which only platform admins read; the audit log records `auth.subscription.plan_assigned`,
  `auth.subscription.override_set` and `auth.subscription.override_cleared` with the product's key.


### Working on a tenant (the built-in Auth Service product)

A tenant's own people (roles, members, subscriptions, invitations) are managed through endpoints under `/api/auth/tenants/me/...`
and `/api/auth/tenant/me`. These do not take a tenant from the request. They take a **tenant-admin token**: an ordinary product token
(see "Token exchange") for the **Auth Service's own product**, so the service protects itself the way every other product does.

1. Log in, then call `POST /api/auth/token/exchange` with your `tenantId` and the built-in product's fixed id,
   `00000000-0000-7000-8000-00000000a07a`.
2. Send the returned token as `Authorization: Bearer ...`. Its `aud` is `auth-service-tenant`, its `tid` is the tenant, and its
   `permissions` list what your roles allow in the Auth Service (`key:Level`, as for any product).

- **No subscription and no seat are needed.** Any Active member of a tenant can get this token; what they may do is decided by their
  roles. The built-in **Owner** role holds Full on the whole catalog.
- The tenant of every such request is the token's `tid`. A tenant id in the path, query string or body is never read, so it cannot be
  tampered with. An identity token, another product's token or a service token is refused (403).
- The product is stored by the service itself at startup (its catalog lives in code and is synced, add-only, like the signing
  keys). It is not in `GET /api/auth/applications`, has no client credentials, and the admin API treats it as not found, so it
  cannot be edited, deactivated or given a secret. Its key `auth-service` and audience `auth-service-tenant` cannot be registered by
  anyone else.
- A tenant-admin token, like any product token, is not revoked early: a disabled membership or changed role applies at the next
  exchange (within 15 minutes).

`GET /api/auth/tenant/me` (TEN-05) is the first such endpoint: it returns the profile (`id`, `name`, `status`, `createdAt`) of the
tenant in the token, and needs no permission beyond belonging to it.

### Token exchange (product tokens)

A logged-in person gets into one product, in one tenant, by trading their identity session for a **product token**:
`POST /api/auth/token/exchange` with an identity access token and a body of `{"tenantId": "...", "applicationId": "..."}`. The
reply is `{"accessToken", "tokenType": "Bearer", "expiresIn": 900}`, sent with `Cache-Control: no-store`. A product token, a
service token or no token cannot be exchanged (403 / 401), and who is asking comes only from the verified token.

It is refused with **403** `exchange_denied` unless **all** of these hold, read fresh from the database on every exchange:

1. The caller has an **Active** membership in the tenant (none, Invited and Disabled are refused) and the tenant is not suspended.
2. The tenant has an **Active subscription** to the product, and the product is active.
3. The membership has an **access grant** (a seat) for the product. Roles that grant permissions are not enough on their own.

Every refusal is the same response, so a caller cannot tell a real tenant or product from an invented one. A missing id is **400**.

The one exception (TOK-05): an **Active member of a suspended tenant** is refused with **403** `tenant_suspended` instead, for the Auth Service's own product and for every other product. They already know the tenant exists and is theirs, so it reveals nothing new, and it lets the web console explain why nothing opens. A person whose membership is not Active, an outsider and an invented tenant still get the plain `exchange_denied`. `GET /api/auth/users/me/applications` answers the same way (`tenant_suspended` for an active member, `tenant_access_denied` for anyone else).

**Rate limit.** Each exchange reads the person's membership, subscription and roles from the database, so exchange is limited **per
signed-in person**: 30 a minute by default (`Auth:TokenExchange:UserLimit`), after which the answer is **429** `rate_limited` with
`Retry-After` and no token. Refused exchanges count too, so guessing tenant or product ids is limited as well, and an exchange for
the Auth Service's own product shares the same budget. A person is not penalised for sharing an address with others, and a caller
with no valid token is limited per IP address instead. A token lasts 15 minutes, so a real person needs a handful an hour.

**The token** lives 15 minutes (`Auth:Tokens:ProductTokenMinutes`) and is signed with the same key as every other token, so a
product validates it locally against the JWKS. It is for exactly one product and one tenant:

| Claim | Value |
|---|---|
| `aud` | the product's JWT audience (and no other) |
| `tid` | the tenant (and no other) |
| `sub` | the person |
| `permissions` | an array of `key:Level` strings for **this product only**, for example `["campaign.create:Full", "campaign.read:ReadOnly"]`; permissions at level `None` are left out |
| `iss`, `iat`, `nbf`, `exp`, `jti` | as for other tokens |

Levels are `None`, `ReadOnly`, `CreateRead` and `Full`, widest last. A person with several roles gets the **highest** level any of
them grants for each permission (there are no deny rules). The built-in **Owner** role holds `Full` on the product's whole
catalog as it is at exchange time, with no grants stored, so a permission added later is in the Owner's next token. Grants from
custom roles are merged in once roles exist (ROL).

Nothing is revoked early: a token already issued stays valid until it expires (a suspension, a revoked seat, a role change or a
logout take effect at the next exchange). That is by design; the 15-minute life bounds how stale it can get.

#### The authorization package (what a product installs)

A product does not write its own token checks. It installs the **`AuthService.Authorization`** package
(`src/AuthService.Authorization`, published as a NuGet package to this repository's GitHub Packages feed from a version tag, see
[decision 0009](docs/decisions/0009-publish-the-authorization-package-to-github-packages.md); its own
[README](src/AuthService.Authorization/README.md) has how to install it, how releases are made and the details), which checks a product token **locally**, against the keys in the JWKS, with no call to the Auth Service per request:

The simplest setup gives the package two things, where the Auth Service is and the client secret the platform admin gave the product, and
it learns the rest (the issuer, the product's own audience, where the keys are) from the Auth Service (ONB-03, package 1.1.0):

```csharp
builder.Services.AddAuthServiceProduct(options => builder.Configuration.GetSection("AuthService").Bind(options));
// AuthService__Url=https://auth.example.com   AuthService__ClientSecret=cl_….the-secret
```

It also registers `IAuthServiceClient` (`SubscribeTenantAsync`, `GetProductAsync`, `GetServiceTokenAsync`) for the calls a product makes as
itself, and the checks below are the same. To say the three things yourself instead, which reads nothing from the Auth Service at start,
use `AddAuthServiceAuthorization` (use one of the two, not both):

```csharp
builder.Services.AddAuthServiceAuthorization(options =>
{
    options.Issuer = "AuthService";
    options.Audience = "whatsapp-saas-api";   // the product's own audience, as registered
    options.JwksUrl = new Uri("https://auth.example.com/.well-known/jwks.json");
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/campaigns", (ClaimsPrincipal user) => List(user.RequireTenantId())).RequirePermission("campaign.read", AccessLevel.ReadOnly);
```

- **Accepted:** an ES256 signature from a published key, the Auth Service's issuer, the product's **own audience**, and an unexpired
  token (30 seconds of clock skew). Everything else is a plain **401** `application/problem+json` (`code: unauthorized`) that says
  nothing about why: another product's token, an identity or service token, a tampered, expired, unsigned (`alg: none`), HMAC-signed or
  malformed token, or no token.
- **Permissions** are checked by level, never by role name: `RequirePermission("campaign.create", AccessLevel.CreateRead)` is met by
  `CreateRead` or `Full` on that permission, and anything else is **403** `forbidden`. **The tenant** is `User.RequireTenantId()`, the
  token's `tid`, and must be taken from nothing else.
- **Keys** are fetched once and refreshed every `KeyCacheMinutes` (10) and when a token names a key the product does not have (at
  most every `MinimumRefreshSeconds`, 30), which is how a rotation is picked up with no restart. If a refresh fails the last good keys
  are kept; if the first fetch fails every token is refused (401) and the Auth Service is retried at that interval, not per request.
- **A forgotten policy fails a test.** `EndpointPolicyAudit.FindEndpointsWithoutPermissionPolicyAsync` lists any endpoint of the
  product that is not covered by a permission policy, for a test that asserts the list is empty (health checks are passed as exempt).
- The JWKS URL must be https (`AllowInsecureJwksUrl` is for local development), and a missing audience or URL stops the product at
  startup rather than at the first request.

The claim contract (`sub`, `tid`, `aud`, `permissions` as `key:Level`) and the package's public API are versioned together under
semantic versioning (first release 1.0.0; see the Packages page of the repository for the current one): a breaking change to either is a new major version. The package judges token lifetimes on a
`TimeProvider` the product registers (the system clock otherwise), so a test can move time. The tests run a small product API in the
test process against the running Auth Service (`tests/AuthService.IntegrationTests/Tok03`).

#### Isolation tests (always run)

`tests/AuthService.IntegrationTests/Tok04` runs on every build and fails it if tenants or products stop being separate:

- **Tenant A's token never reaches tenant B's data.** Every tenant-scoped read is checked for B's ids, names and people, every attempt
  to address B's role, member, seat or key is a `404` that leaves B's data unchanged, and a request that names another tenant in its
  query, header or body is served from the token's tenant only.
- **One product's token is rejected by another** (`aud`), and a tenant-admin token does not work at a product or the reverse.
- **A person in two tenants** cannot use the token for one to act in the other, and being Owner of A gives nothing in B.
- **A role downgrade** is in the next token the person gets; the token issued before it works until its 15 minutes run out (the
  documented bound) and is refused after that. Removing a seat stops new tokens at once.
- **An endpoint inventory**: every endpoint is either on the short reviewed list of anonymous ones or carries an explicit rule, every
  tenant-scoped one requires a tenant-admin token and takes its tenant from it (never a route value), and everything under
  `/api/auth/admin` needs a platform admin. A new endpoint added without a decision fails this test.

### Subscriptions

A tenant gets to use a product through a **subscription**. A product subscribes a tenant to itself with
`POST /api/auth/tenants/{tenantId}/subscriptions`, called with its **service token** (see "Product client credentials"), typically
from its own onboarding or checkout flow. The body is optional: `{"maxSeats": 3}` limits how many people can have access (at least
1; left out means unlimited). The product is always the caller's own, from the verified token, so a product can only subscribe
tenants to itself. A tenant's own people cannot subscribe themselves (403).

A **platform admin** can bring an organisation onto a product too (ONB-02), without the product's service token, which is what the
console's **Subscribe organisation** and **Test organisation** actions use:

- `POST /api/auth/admin/applications/{id}/subscriptions` with `{"tenantId": "…", "maxSeats": 5}` (seats optional) subscribes an
  existing organisation, with the same rules, the same responses (201 new, 200 already active or active again, 400
  `application_not_active`, 404 `tenant_not_found`, 409 `tenant_suspended`) and the same `ApplicationSubscribed` event as the product's
  own call. The audit log names the admin as the actor. The built-in product and an unknown product are `404 application_not_found`.
- `POST /api/auth/admin/applications/{id}/test-organisations` with `{"name": "…", "ownerEmail": "…", "maxSeats": 3}` creates a new
  organisation owned by someone who already has a verified account, and subscribes it at once, so that person can sign in and open the
  product straight away. An email with no account is `404 owner_not_found`, an unverified one `409 owner_email_not_verified`, and a
  person whose access was removed `409 owner_disabled`. The product must already be available (`400 application_not_active`), and that
  is checked before anything is created. The audit log gets `auth.tenant.created` and `auth.subscription.subscribed`, both by the admin.

- **201** with the subscription (`status`, `maxSeats`, `seatsUsed`) for a new one. A product that is not active gets **400**
  `application_not_active`, an unknown tenant **404**, and a suspended tenant **409** `tenant_suspended`.
- **Idempotent.** Subscribing a tenant that is already Active returns **200**, creates no second row, queues no second event and
  leaves the seat limit alone (changing it is SUB-04's call). A tenant that was Suspended or Cancelled and subscribes again is
  Active again on the limit it sends, reusing its one row.
- **The Owner gets access at once**, and counts as the first seat. Other members get access later (SUB-05).
- **An `ApplicationSubscribed` event is queued for the product** in the `webhook_outbox` table, in the same transaction as the
  subscription: if the subscription fails, no event exists. Its id is the event id the product deduplicates on. Delivery is
  described under "Webhooks to products" below.
- Subscribing is audit-logged with the product as the actor and the tenant it concerns.

#### Entitlement events

Products learn a tenant's limits from events, never from the token (ENT-04). Two events carry them, both with `"schemaVersion": 1`:

- **`EntitlementsChanged`** is sent once each time a subscription's `version` rises: a plan assigned or edited, an override set or cleared, a
  limit added or its default changed. A plan edit sends one to each tenant whose numbers changed, and none to a tenant whose override hides it.
- **`ApplicationSubscribed`** now carries the same fields, so a newly subscribed tenant needs no second call and gets no separate
  `EntitlementsChanged` for the same moment. Its existing fields (`eventId`, `eventType`, `occurredAt`, `tenantId`, `applicationId`, `maxSeats`)
  are unchanged; `maxSeats` is now the effective seat limit.

```json
{
  "eventId": "…", "eventType": "EntitlementsChanged", "occurredAt": "2026-11-10T18:30:00Z", "schemaVersion": 1,
  "tenantId": "…", "applicationId": "…", "planKey": "growth", "planName": "Growth", "version": 7,
  "entitlements": { "contacts.reachable": 75000, "journeys.live": 20, "seats": 5, "storage.assets": null },
  "overridden": ["contacts.reachable"]
}
```

- `entitlements` is always the **complete** set (every limit of the product), never a difference, with keys in no particular order; `null` is unlimited.
- **Apply an event only if its `version` is higher than the one you hold.** Delivery is at-least-once and unordered, so an equal version is a
  duplicate and a lower one is old news. Drop duplicates by `eventId` too.
- Within schema version 1 only new optional fields are added; ignore fields you do not know.
- A product subscribing a tenant can pass `"planKey"` to `POST /api/auth/tenants/{tenantId}/subscriptions` (an active plan of the product:
  **404** `plan_not_found`, **409** `plan_inactive`); the answer then includes `planKey`, `entitlementsVersion` and `entitlements`. A platform
  admin subscribing from the console can pass it too. Re-subscribing an already active tenant still changes nothing, plan included.

#### Reading entitlements

Events can be missed (a product down for longer than the retry window, or a new product syncing for the first time), so a product can also read
entitlements with its service token (ENT-05). Each answer has the same fields as `EntitlementsChanged`, plus the subscription's `status` and its
`changeNumber`.

| Read | What it returns |
|---|---|
| `GET /api/auth/tenants/{tenantId}/subscriptions/me/entitlements` | One tenant, whatever its status. **404** `subscription_not_found` if it never subscribed to your product. |
| `GET /api/auth/applications/me/entitlements?after=&limit=` | Every tenant of your product as `{items, next}`, oldest change first. `limit` 1 to 500 (default 100). |

- **First sync:** call the list with no `after` and follow `next.after` until `next` is null.
- **Catching up:** keep the `changeNumber` of the last item you read, and pass it as `after` next time: you get only the tenants whose
  entitlements changed since. A change is never skipped: numbers become visible in the order they were given out (decision 0015).
- Apply a row only if its `version` is higher than the one you hold, exactly as for events. Suspending or cancelling does not change entitlements,
  so it does not move a tenant in this list; `status` is always current.

A tenant admin with `subscriptions.read` can see their own organisation's plan and limits, read-only:
`GET /api/auth/tenants/me/subscriptions/{applicationId}/entitlements` returns the product, the plan, and each limit's label, description, unit,
value and whether it is overridden (never the reason). A product the organisation never subscribed to, and the built-in one, are **404**.

#### Webhooks to products

When a tenant is subscribed (`ApplicationSubscribed`), or suspended or cancelled (`ApplicationUnsubscribed`, with the new `status`),
or its limits change (`EntitlementsChanged`, see "Entitlement events" below), the service tells the product. Events are written to the `webhook_outbox` table in the same transaction as the change, so an event
exists if and only if the change does, and a background worker delivers them.

**Registering where to send them.** A product calls, with its **service token**:

- `PUT /api/auth/applications/me/webhook` with `{"url": "https://hooks.example.com/auth", "rotateSecret": false}`. The URL must be
  **https** and a **public** address: `http`, `localhost`, private, link-local and `.internal` hosts, credentials and fragments are
  **400**, and the address is checked again when it is called, so a name cannot later be pointed inside a network
  (`Auth:Webhooks:AllowPrivateAddresses` relaxes this for development only). The first call creates the product's **signing
  secret** (`whsec_...`) and returns it **once**, with `Cache-Control: no-store`; later calls return none unless
  `"rotateSecret": true`, which replaces the secret and returns the new one, once. The old secret keeps signing for an **overlap**
  (see "Rotating the secret" below). Secrets are stored encrypted, never logged, and never recorded in the audit log.
- `GET /api/auth/applications/me/webhook` returns the URL, whether a secret exists and, while a rotated-out secret still signs,
  `previousSecretExpiresAt`.

**Rotating the secret (SUB-07).** A receiver cannot be switched to a new secret at the very moment the service starts using it, so a
rotation does not cut the old secret off:

- `PUT` with `"rotateSecret": true` keeps the **previous secret signing for `overlapHours`** (0 to 720; default
  `Auth:Webhooks:SecretOverlapHours`, 24). The response has the new secret, once, and `previousSecretExpiresAt`. During the overlap
  every event carries **a signature for each secret**, newest first.
- **Never more than two.** A second rotation inside an overlap drops the oldest secret and starts a new overlap for the one it replaces.
- **After the overlap** the old secret is discarded and signs nothing.
- **A leaked secret is cut off at once** with `"rotateSecret": true, "overlapHours": 0`: only the new secret signs from that moment.
- Each rotation is audit-logged (`auth.webhook.secret_rotated`, with the overlap in hours as its detail, never a secret).

**Verifying during an overlap.** `X-Auth-Signature` holds one or more `v1=<hex>` entries separated by commas. Outside an overlap it is
exactly one entry, as before. Accept the event if **any** entry equals the signature you compute with **any** secret you hold:

```
signatures = header("X-Auth-Signature").split(",")          # ["v1=ab12...", "v1=cd34..."]
for secret in [new_secret, old_secret]:                      # the old one only until you have switched over
    expected = "v1=" + hex(hmac_sha256(secret, timestamp + "." + body))
    if any(constant_time_equals(expected, s) for s in signatures): accept
reject
```

So a product can store the new secret as soon as it is rotated, keep the old one until the overlap ends, and lose no event in between.

**What the product receives.** A `POST` with the JSON body (it holds `eventId`, `eventType`, `occurredAt`, `tenantId`,
`applicationId` and the event's details) and these headers:

| Header | Value |
|---|---|
| `X-Auth-Event-Id` | The event id, the same on every retry. **Use it to drop duplicates**: delivery is at-least-once. |
| `X-Auth-Event-Type` | `ApplicationSubscribed`, `ApplicationUnsubscribed` or `EntitlementsChanged`. |
| `X-Auth-Timestamp` | When this attempt was made, in Unix seconds. Reject one that is too old to stop replays. |
| `X-Auth-Signature` | `v1=` and the lowercase hex HMAC-SHA256, with the signing secret, of `{timestamp}.{body}`. During a secret rotation's overlap, one such entry per secret, comma-separated (see above). |

Any **2xx** answer is success. Anything else (another status, a redirect, which is never followed, a timeout or a connection error)
is a failure.

**Retries.** A failed delivery is retried after 1 minute, 5 minutes, 30 minutes, 2 hours, 6 hours and then every 12 hours, until the
event's **24-hour deadline** (`Auth:Webhooks:RetryWindowHours`). One last attempt is made at the deadline and then the event is
marked **Failed**. An event whose product has registered no URL waits, and fails the same way if none arrives within the 24 hours.
Several instances can run at once without delivering one event twice at the same time. Logs name only ids and outcomes, never a URL.

**Tested against a real receiver (TST-04).** CI delivers to a real HTTPS server over real TLS and sockets (`tests/AuthService.IntegrationTests/Tst04`):
signature and headers as a product verifies them, a redirect that is not followed, a receiver slower than the timeout, a certificate
from an unknown authority or one that has expired (never sent the event), a name resolving to a loopback address refused at connect
time, and the retry schedule, 24-hour deadline and resend. Public DNS and a publicly trusted certificate are checked by hand before a
release: [docs/release-checklist.md](docs/release-checklist.md).

**Platform admins** see and resend them:

- `GET /api/auth/admin/webhooks` lists events newest first with `status` (Pending, Delivered or Failed), `attempts`, `lastError`
  (such as `HTTP 503`), times and the product. Filters `status` and `applicationId`; `limit` 1 to 200 and the returned `next` values
  as `before` and `beforeId` for paging.
- `POST /api/auth/admin/webhooks/{id}/resend` puts a **Failed** event back in the queue with a fresh 24 hours (anything else is
  **409** `webhook_not_failed`, an unknown id **404**). It is audit-logged (`auth.webhook.resent`).

### API keys

A tenant's own backend can call a product without a person logging in, using an **API key**. Keys are managed by a tenant admin with
a **tenant-admin token** (see "Working on a tenant") and checked by the product through the Auth Service.

**Creating a key.** `POST /api/auth/apikeys` (needs `apikeys.manage` at `Full`, which the Owner has):

```json
{ "name": "Billing backend", "applicationId": "...", "permissions": [ { "permission": "message.send", "level": "Full" } ] }
```

- The reply (**201**, `Cache-Control: no-store`) holds the **raw key**, such as `ak_3f9c...e1.Xk2...`, **once** and nowhere else.
  It is never returned again, logged or audited. Only a **salted SHA-256 hash** is stored (every key has its own salt), and the key is
  looked up by its public id (the 24 hex characters after `ak_`) and checked in constant time.
- **Scope** is chosen at creation and never grows. `applicationId` names the **one product** the key may be used with, and the tenant
  must be actively subscribed to it; `permissions` are keys from that product's catalog, each at a `level` (`ReadOnly`,
  `CreateRead`, `Full`; left out means `Full`). A product needs at least one permission. Leave out both and you get a key that only
  identifies the tenant and grants **nothing**. The Auth Service's own product cannot be used. An unknown or unsubscribed product, an
  unknown permission, a repeat or a bad level is **400**.
- **A key can never have more than the person making it.** Each permission must be within what that person's own roles grant, at
  that level or lower, otherwise **403** `scope_exceeds_permissions`.
- Audit-logged (`auth.apikey.created`, with the key's id).

**Seeing keys.** `GET /api/auth/apikeys` and `GET /api/auth/apikeys/{id}` (need `apikeys.read`) show name, a masked key
(`ak_3f9c1a2b...`), product, scope, `status` (`Active`, `Expiring` while being rotated out, `Expired`, `Revoked`) and times, never
the raw key. A key of another tenant, or an unknown id, is **404**, never 403.

**Revoking.** `DELETE /api/auth/apikeys/{id}` (needs `apikeys.manage`) ends a key at once (**204**; again is a no-op). Its next use is
refused. It touches no person's login: keys and sessions are separate credentials.

**Rotating.** `POST /api/auth/apikeys/{id}/rotate` (needs `apikeys.manage`; body optional `{"graceHours": 24}`, 0 to 720) returns a
**new raw key once** (**201**) with the **same scope**. The old key keeps working for the grace period (24 hours by default,
`Auth:ApiKeys:RotationGraceHours`) and then stops; `0` cuts it off at once, for a leaked key. Rotating again never extends an older
key's life. A revoked or expired key cannot be rotated (**409** `api_key_not_active`). Rotation is audit-logged (`auth.apikey.rotated`).

**Checking a key (for products).** A product sends what its client presented to
`POST /api/auth/apikeys/validate`, with its **service token**: `{"key": "ak_...", "permission": "message.send", "level": "Full"}`
(`permission` and `level` are optional; `level` defaults to `ReadOnly`).

- **200** returns `{tenantId, keyId, name, applicationId, permissions}`: whose key it is and what it may do. The product must use that
  tenant and nothing else.
- **401** `invalid_api_key` for a key that is malformed, unknown, revoked, expired, belongs to a suspended tenant, or was made for
  **another product**. It is one answer for all of them and means "no credential": a product must refuse the call, never treat it as
  an anonymous or tenant-less caller.
- **403** `outside_key_scope` when `permission` is not among the key's permissions at that level or above (a key for no product
  grants nothing), and `subscription_not_active` when the tenant's subscription to the product is no longer active.

### Roles

A tenant defines its own roles, and a role grants **permissions at a level**. `POST /api/auth/roles` creates one, called with a
**tenant-admin token** that holds `roles.manage` at `Full` (the Owner role does):

```json
{ "name": "Marketer",
  "permissions": [ { "applicationId": "...", "permission": "campaign.create", "level": "CreateRead" } ] }
```

- **Levels** are `None`, `ReadOnly`, `CreateRead` and `Full` (by name; numbers are refused). A grant is a level, never a yes or no.
  `None` is stored but gives no access.
- **Name:** required, up to 100 characters, trimmed, and unique **per tenant** ignoring case (**409** `role_name_taken`), so
  "support" cannot sit beside "Support", or "owner" beside the built-in Owner. Two tenants can use the same name.
- **Permissions** may be left out (a role that only carries access). Each is a product id plus a permission key from that
  product's catalog. The key is matched ignoring case. A grant is refused with **400**, creating nothing, if:
  - the tenant has no **Active** subscription to the product (Suspended and Cancelled do not count; the Auth Service's own product
    is always allowed), or the product id does not exist: both give the same answer, so ids cannot be probed;
  - the key is not in that product's catalog (a typo would otherwise be a role that silently does nothing);
  - it repeats a product and permission already in the request, or the level is not one of the four.
- The tenant and the person come from the token. The creation is audit-logged (`auth.role.created`, with the role id).
- **What a role is for:** a member who holds roles gets, in their next token exchange, every permission those roles grant for the
  requested product, at the **highest** level any of them grants (there are no deny rules). Nothing from another product or tenant
  is in the token.

**What can be granted.** `GET /api/auth/tenants/me/permissions` (a tenant-admin token holding `roles.read`) lists what a role can grant:
the `levels` (`ReadOnly`, `CreateRead`, `Full`) and, for the Auth Service itself first and then each product the tenant has an
**Active** subscription to, its `applicationId`, `key`, `name` and every permission with its `key`, `label` and `description`. It is
exactly the set a role grant is accepted for, so a role-building screen can offer only choices that will be accepted. A product
whose subscription is Suspended or Cancelled, and one the tenant never used, is not listed.

#### Inviting people

`POST /api/auth/tenants/me/invitations` (a tenant-admin token holding `members.invite` at `Full`) invites a person by email:

```json
{ "email": "new.person@example.com", "roleIds": ["..."], "applicationIds": ["..."] }
```

- **Roles are required: 1 to 10** of the caller's tenant (another tenant's role is **404**). Only an Owner can invite someone as an
  Owner (**403**). `applicationIds` is optional and gives the person access to those products straight away; an Invited person
  **takes a seat** until the invitation expires, so a full product refuses the whole invitation (**409** `no_seat_available`) and nothing is created, and a
  product the tenant is not actively subscribed to is **400**.
- The email is trimmed and lowercased. An email that already has a membership in this tenant, in any status and whatever its
  case, is **409** `already_member`. The reply (**201**, `membershipId`, `status: Invited`, roles, `expiresAt`) is the same
  whether the email was new to the platform or already had an account, and never contains the link, so inviting reveals nothing
  about other tenants.
- A person new to the platform gets a user **with no password**, who cannot log in (the same generic 401 as bad credentials) until
  they accept. The service emails a single-use link; the token is stored only as a hash and the link works for **7 days**
  (`Auth:Invitations:TokenDays`).

`POST /api/auth/invitations/accept` with `{"token": "...", "password": "..."}` (no login needed for a new person):

- **A new person** chooses a password (8 to 128 characters) and their email counts as **verified**, since the link proved they own
  it, so they can log in at once. A missing or bad password is **400** and the link stays usable.
- **A person who already has an account** must be **logged in as the invited email** (send their identity token): not logged in is
  **401** `login_required`, a different account **403** `wrong_account`, and a password in the body is **400**, since accepting
  never sets or changes one. A mistake does not use up the link. Their memberships in other tenants are untouched.
- An unknown, expired (after 7 days), already used or withdrawn link, or one whose membership is disabled, is always **410**
  `invitation_invalid`, and two simultaneous acceptances succeed only once. Accepting makes the membership **Active**.
- Inviting and accepting are audit-logged (`auth.invitation.sent` / `accepted`, with the membership id).

**Who has not accepted yet, and sending the link again.**

- `GET /api/auth/tenants/me/invitations` (`members.read` at `ReadOnly`) lists the invitations nobody has accepted, newest first: the
  `membershipId`, `email`, `roles`, `applicationIds`, who invited them (`invitedBy`), `invitedAt`, `lastSentAt`, `expiresAt` and
  `isExpired`. An accepted invitation is not listed; an expired one is, flagged, because that is the one to send again. Only the
  caller's tenant is ever listed.
- `POST /api/auth/tenants/me/invitations/{membershipId}/resend` (`members.invite` at `Full`) emails a **new** link (the old one stops
  working at once) and gives a full period again, so it also revives an expired invitation, which takes its seats back: if a product it gives access to is full by now, it is **409**
  `no_seat_available` and nothing is sent. The reply is the invitation as when
  it was sent (**200**). A person who has already accepted, or was never invited, is **409** `invitation_not_pending`; a
  membership of another tenant or an unknown id is **404**. Within 60 seconds of the last send (`Auth:Invitations:ResendCooldownSeconds`)
  it is **429** `resend_too_soon` with `Retry-After` and sends nothing, so it cannot be used to flood an inbox; simultaneous requests
  send one email. Resending is audit-logged (`auth.invitation.resent`, with the membership id).
- `DELETE /api/auth/tenants/me/invitations/{membershipId}` (`members.invite` at `Full`) **withdraws** an invitation nobody has accepted (**204**):
  the pending membership, its roles, product access and link are removed, so the link stops working (**410**), its seats are free at once, and
  the same address can be invited again. A person who exists only because of the invitation (no password, no other organisation) is removed
  too. It works on an expired invitation, and on a Disabled one that was never accepted. An accepted one is **409**
  `invitation_not_pending`; another tenant's or an unknown id is **404**. It is audit-logged (`auth.invitation.revoked`, with the membership id).
- **Seats and expiry.** An invitation that has expired no longer holds a seat: the seat count leaves it out, with no background job
  (decision 0012). It stays in the list, flagged `isExpired`, until it is sent again or withdrawn.

#### Members: listing, enabling and disabling

Called with a **tenant-admin token**; both act only on the token's tenant. A membership of another tenant, or one that does not
exist, is always **404**.

- **`GET /api/auth/tenants/me/members`** (needs `members.read`, ReadOnly) lists the tenant's people by email:
  `{membershipId, email, displayName, status, roles, applications, createdAt}`, where `applications` are the products they have a
  seat in. Invited people are included.
- **`PATCH /api/auth/tenants/me/members/{membershipId}`** (needs `members.manage`, Full) with `{"status": "Disabled"}` or
  `{"status": "Active"}`. Anything else is **400**; setting the status a member already has is a no-op.
  - **Only this tenant's membership changes.** The same person's memberships elsewhere are untouched, and their roles, product
    access and history are all kept, so enabling restores an accepted member as they were. A disabled member cannot exchange a token for this
    tenant (the next exchange is refused); tokens already issued run out within 15 minutes.
  - **Disabling frees their seats** in every product at once (a Disabled member's access row stays but uses no seat).
  - **Enabling someone who never accepted their invitation returns them to Invited** (**200** with `status: "Invited"`), not Active.
  - **Enabling re-checks every product they have access to against its seat limit** (except for a never-accepted invitation that has
    expired, which holds no seat; sending it again does the check). If any has no free seat the answer is **409**
    `no_seat_available`, naming the product(s), and the member stays Disabled. Free a seat or raise the limit, then try again.
  - An **Invited** person becomes Active by accepting the invitation, not by being enabled (**409** `membership_invited`). Disabling
    one only blocks the link while they are Disabled: enabling them again makes the same link work, if it has not expired. To withdraw
    an invitation for good use `DELETE .../invitations/{membershipId}`, which also works while it is Disabled, so there is no need to
    enable it first.
  - **Owners are protected, as with roles:** only an Owner can disable an Owner (**403** `owner_role_restricted`), and the last
    active Owner cannot be disabled (**409** `last_owner`).
  - Audit-logged (`auth.membership.disabled` / `enabled`, with the membership id).

#### Listing, changing and deleting roles

All three are called with a **tenant-admin token** and act only on the token's tenant. A role of another tenant, or one that does
not exist, is always **404** (never 403), so its existence is not confirmed.

- **`GET /api/auth/roles`** (needs `roles.read`, ReadOnly) lists the tenant's roles, the built-in Owner first and then by name:
  `{id, name, isBuiltIn, memberCount, permissions, createdAt}`. The Owner lists no permissions: it holds Full on every product's
  whole catalog. `roles.read` and `roles.manage` are separate permissions; one does not imply the other.
- **`PATCH /api/auth/roles/{id}`** (needs `roles.manage`, Full) changes the name, the permissions, or both. A field you leave out
  is left alone; `permissions` replaces the **whole** set (send `[]` to clear it), with the same checks as creating a role. Only the
  difference is written, so an unchanged grant keeps its row. A rejected change (400 or 409) changes nothing. Holders see the new
  permissions at their **next token exchange**; a token already issued keeps what it was given until it expires.
- **`DELETE /api/auth/roles/{id}`** (needs `roles.manage`, Full) deletes a role and its grants, but only when **no member holds it**
  (**409** `role_in_use`; move them to other roles first). It returns **204**.
- **The built-in Owner role can never be edited, downgraded or deleted**: any PATCH or DELETE of it is **403**
  `owner_role_immutable`.
- Updates and deletions are audit-logged (`auth.role.updated`, `auth.role.deleted`, with the role id).

#### Assigning roles to a member

`PUT /api/auth/tenants/me/members/{membershipId}/roles` with `{"roleIds": ["...", "..."]}` sets the **complete** set of roles a
member of the caller's tenant holds, atomically. It needs a tenant-admin token holding `roles.assign` at `Full`. The new set applies
from the member's **next token exchange**; tokens already issued are not changed.

- **1 to 10 roles.** An empty set is **409** `roles_required` (to remove someone's access, disable the membership instead), more than
  ten is **400**, and the same role named twice counts once. The member keeps their old roles whenever the call fails.
- **404, never 403, for anything outside the caller's tenant:** a membership or a role of another tenant, or one that does not exist,
  all give the same `not_found`, so ids are not confirmed.
- **Roles never change seats.** Product access is granted separately (SUB-05).
- **The Owner role is protected.** Only an Owner can give it or take it away (**403** `owner_role_restricted`), or anyone allowed
  to assign roles could make themselves an Owner. A change that would leave the tenant with no **active** Owner is refused
  (**409** `last_owner`); make someone else an Owner first. Changes in one tenant take turns, so two admins acting at once cannot
  break this.
- Audit-logged (`auth.membership.roles_changed`, with the membership id).

#### Giving members access to a product (seats)

Having a subscription is not enough for a person to use a product: they also need **access**, which takes one **seat**. Roles only
decide what they can do once they are in. A tenant admin holding `access.manage` at `Full` (the Owner does) calls, with a
tenant-admin token:

- `PUT /api/auth/tenants/me/members/{membershipId}/applications/{applicationId}` to give access.
- `DELETE` on the same path to take it away.

- **Granting** locks the subscription row, counts the seats in use (members who are **Active**, or **Invited** with an invitation that has not expired, and who have
  access) and returns **409** `no_seat_available` when none is free, creating nothing. Two requests for the last seat can never both
  succeed, and a change of the limit (SUB-04) takes turns with them. It returns **201** with `seatsUsed` and `maxSeats`;
  granting access a member already has is a no-op (**200**).
- The tenant must have an **Active** subscription to the product, otherwise **400** `application_not_subscribed` (an unknown
  product, an unsubscribed one, a suspended one and the Auth Service's own product all give the same answer). A **Disabled**
  membership cannot be given access (**409** `membership_disabled`).
- A membership of another tenant, or one that does not exist, is **404**, never 403.
- **Revoking** is always allowed, even on a suspended subscription, so seats can be freed. It returns **204**, also when there was
  nothing to revoke. It takes effect at the member's **next token exchange**, which is refused for a product without access.
- Changing a member's roles never changes seat usage; neither does editing what a role grants.
- Both calls are audit-logged (`auth.membership.access_granted` / `access_revoked`) with the detail `membership-id.product-key`.

#### Listing a tenant's subscriptions

A tenant admin sees the tenant's subscriptions with `GET /api/auth/tenants/me/subscriptions`, called with a **tenant-admin token**
(see "Working on a tenant") that holds the `subscriptions.read` permission (the Owner role does). The tenant is the token's `tid`:
`me` is not an id the client can change, and a `tenantId` in the query string is ignored.

Each item is `{applicationId, applicationKey, applicationName, status, maxSeats, seatsUsed, createdAt, updatedAt}`, ordered by product
name, and includes **every** status (Active, Suspended and Cancelled), so a tenant can see a subscription that was ended.

- **`seatsUsed`** counts members with access to the product whose membership is **Active**, or **Invited** with an invitation that has not expired. An expired invitation uses no seat (decision 0012). A Disabled member keeps
  their access row, so re-enabling restores it, but uses no seat. The same rule gives `seatsUsed` in the subscribe and seat-limit
  responses. `maxSeats` is null for unlimited.
- A member without the permission gets 403; an identity, service or other product's token gets 403; no token 401. The Auth Service's
  own built-in product is not a subscription and never appears.

#### Suspending and cancelling

A product stops a tenant's access with `PATCH /api/auth/tenants/{tenantId}/subscriptions/{applicationId}` and a body of
`{"status": "Suspended"}` or `{"status": "Cancelled"}` (not case sensitive), called with its **service token**. Anything else is
**400**, including `Active`: a tenant becomes Active again by being subscribed again (see above), not by this call.

- **New access stops at the next token exchange** (TOK-01 returns 403 for a Suspended or Cancelled subscription). Tokens already
  issued are **not** revoked; they run out within their short life and cannot be renewed. A product that must cut access sooner
  checks the subscription itself. This is by design, not a bug.
- **Everyone's seat is kept**, so subscribing the tenant again restores all of its people at once.
- An `ApplicationUnsubscribed` event (with the new `status`) is queued for the product in the same transaction as the change.
- Setting the status a subscription already has is a no-op: 200, no second event. Suspended can become Cancelled. **Cancelled
  cannot become Suspended** (**409** `subscription_cancelled`); it ends there until the tenant is subscribed again.
- Like the seat limit, the application must be the caller's own: another product's subscription, a tenant that never subscribed and
  an unknown tenant all get the same **404** `subscription_not_found`. A tenant user, an admin or a product token gets 403.
- Audit-logged (`auth.subscription.suspended` / `cancelled`) with the product as the actor and the tenant it concerns.

#### Seat limits

A product sets how many people may use it in a tenant, when the tenant's plan changes, with
`PATCH /api/auth/tenants/{tenantId}/subscriptions/{applicationId}/seats` and a body of `{"maxSeats": 25}`. Billing stays in the
product; only the number crosses. Called with the product's **service token**, never a user's: a tenant user, an admin or a
product token gets 403, no token 401.

- `maxSeats` must be in the body: a whole number of at least 1, or `null` for unlimited. A missing field, `0`, a fraction, a
  string or anything else is **400**, so a mistyped field name can never silently remove a tenant's limit.
- **Lowering it below current usage is accepted** (200): people who already have access keep it, and only new grants are blocked
  until usage is back under the limit (SUB-05). The call never fails because of how many seats are in use.
- The `applicationId` in the path must be the caller's own. Another product's subscription, a tenant that never subscribed and a
  tenant that does not exist all get the same **404** `subscription_not_found`, so a product learns nothing about the others.
- The change is audit-logged with the product as the actor and the tenant it concerns. It works on a Suspended or Cancelled
  subscription too, and changes only the limit.

#### Listing products for tenants

`GET /api/auth/applications` with any signed-in person's identity token returns the products a tenant can connect, for the "connect a
new product" screen: `[{"id", "key", "name"}]`, ordered by name. Only **active** products appear, so a product still waiting for its
permission catalog, or withdrawn, is not offered. It needs no subscription and no tenant. The product's audience and client
credentials are not included. No token is 401; service and product tokens are 403.

#### Product client credentials

A product calls the Auth Service as itself with the **client ID** and **client secret** it was given at registration (OAuth 2.0
client-credentials style).

```bash
curl -X POST https://auth.example.com/api/auth/token \
  -d grant_type=client_credentials -d client_id=cl_... -d client_secret=...
```

The body can be the form above or JSON with the same three fields. The reply is `{"access_token", "token_type": "Bearer", "expires_in": 600}`
(10 minutes; ask again when it expires), sent with `Cache-Control: no-store`.

**One string instead of two (ONB-03).** Registering a product, and replacing its secret, also return `credential`: the client id and the
secret joined by a dot, `cl_….<secret>`. That is what the console shows as the client secret, and what a product's team is given. The
token endpoint takes it as `client_secret` on its own (`-d client_secret=cl_….<secret>`, no `client_id`), so a product needs one value.
The old `client_id` plus `client_secret` pair keeps working. A product can then read its own record, with its audience and the keys of
its permission catalogue (`permissionKeys`), from `GET /api/auth/applications/me`.

**One address to start from (ONB-03).** `GET /.well-known/auth-service-configuration`, with no login, returns the `issuer`, `apiBaseUrl`,
`jwksUrl`, `tokenUrl` and `consoleUrl`: public things only. A product that knows the Auth Service's address and its client secret can
learn the rest from it. Set `Auth__Discovery__PublicBaseUrl` to the API's public address when it sits behind a proxy or is called by
an internal name (the compose file does); otherwise the document carries the address the request came to.

- Wrong secret, unknown client and an expired secret all get the **same 401** `invalid_client`, so the reply never says which. A
  missing field is **400** `invalid_request`, any other grant **400** `unsupported_grant_type`. Requests are rate limited per IP
  (`Auth:Applications:TokenIpLimit`, 429). Neither the client ID nor the secret is logged.
- A product that is still inactive can get a token: it has to be able to call the Auth Service before it is offered to tenants.
- A **service token** names the product (`app_id`, `client_id`, `token_use: service`) and carries the audience `auth-service`
  (reserved: no product may register it). Its `sub` is `app:<id>`, never a user id. So it is refused with **403** on every identity
  and admin endpoint, and an identity or product token is refused on the service endpoints. Which product it is comes only from
  the verified token, never from the request. `GET /api/auth/applications/me` returns the calling product's own record. The
  subscription, seat-limit and API-key endpoints of SUB and KEY use the same `ServiceToken` policy.
- A token already issued stays valid until it expires (10 minutes), even if its secret has since been rotated out.

**Rotating the secret.** A platform admin calls `POST /api/auth/admin/applications/{id}/secret/rotate`. It returns the new secret
once (never again, `no-store`) and `previousSecretsExpireAt`. The old secret keeps working until then: 24 hours by default
(`Auth:Applications:SecretGraceHours`), or `{"graceHours": n}` in the body (0 to 720). **`graceHours: 0` cuts the old secret off at
once, for a leaked secret.** Rotating again never extends an older secret's life. Unknown product is **404**. Rotation is
audit-logged under the admin with the product's key as the detail; no secret is ever recorded. Only hashes are stored.

### Calling protected endpoints

Endpoints that act as the logged-in person (for example `GET /api/auth/users/me`) take the **identity access token** that login
and refresh return, as `Authorization: Bearer <token>`. The service checks the signature (with its own signing key), the
issuer and the expiry (with 30 seconds of clock skew), and accepts only the algorithm it signs with.

- No token, a malformed one, an expired one, or one signed by another key or issuer gets **401** with code `unauthorized` and a
  `WWW-Authenticate: Bearer` header.
- A correctly signed token that carries an audience (a product token, TOK-01) is refused with **403** on identity endpoints.
- Who the caller is comes only from the token's `sub` claim, never from the path or query string, so a request cannot ask for
  someone else's data by passing an id.

### Password reset

Someone who forgot their password recovers it through an emailed single-use link:

1. `POST /api/auth/password/forgot` with an email always answers 202 with the same body, whether or not the email is
   registered, so it cannot be used to find out which addresses exist. If an account exists, a reset token (stored only as a
   hash, valid 60 minutes, single use) is saved and the email is queued, in the same transaction.
2. The link points at `Email:PublicBaseUrl` plus `/reset-password?token=...`. That page posts the token and a new password to
   `POST /api/auth/password/reset`: 200 on success, 410 for an unknown, expired or used link, 400 for a password that breaks
   the rules (8 to 128 characters), which does not use the link up.
3. A successful reset sets the new password, clears any lockout and run of wrong passwords, **signs the person out
   everywhere** (every refresh token is revoked), and retires their other outstanding reset links.

Both endpoints are limited per IP address (429), and an account is not sent a new link more often than the cooldown allows,
so a stranger cannot flood someone's inbox. A reset is logged by user id, never by email. The audit log (AUD-01) records
it too (`auth.password_reset.completed`).

### Email verification

A new account starts unverified and cannot log in (403 `email_not_verified`) until its email is verified:

1. Signup creates the account and, in the same transaction, a verification token (stored only as a hash, valid 24 hours,
   single use) and the queued email that carries it.
2. The link in the email points at `Email:PublicBaseUrl` plus `/verify-email?token=...`. That page posts the token to
   `POST /api/auth/email/verify`: 200 on success (and on an address that is already verified), 410 for an unknown,
   expired or used link.
3. `POST /api/auth/email/verify/resend` asks for a new link. It always answers 202 with the same body, whether or not the
   email is registered, so it cannot be used to find out which addresses exist. It is limited by a per-account cooldown
   and a per-IP rate limit (429).

Behind a reverse proxy, list the proxy in `Auth:Proxy` (see Configuration) so the per-IP limit sees the client's address and not
the proxy's.

## Adding a migration

```bash
dotnet ef migrations add <Name> \
  -p src/AuthService.Infrastructure \
  -s src/AuthService.Api \
  -o Persistence/Migrations
```

`TST_TC2` fails if the EF Core model changes without a matching migration.

## Rules

- **Migrations only; never use `EnsureCreated()`.** The test database is built from the same migrations as production.
- **The API never migrates on startup.** Migrations are applied explicitly.
- **Keep one Postgres version everywhere.** The test image is pinned in `tests/AuthService.IntegrationTests/Infrastructure/TestSettings.cs` and must match production.
- **Name tests after their Test Case ID.** Every test method name starts with its ID from the spec workbook (e.g. `TST_TC1_...`).

## History and decisions

- **Commits explain why, not what.** Start the subject with the ticket ID (`AUTH-33 ...`) and use the body for the
  problem and the approach. Enable the template once per clone: `git config commit.template .gitmessage`.
- **Pull requests** follow `.github/pull_request_template.md`.
- **Lasting decisions** (database, UI technology, team rules) are recorded in [docs/decisions](docs/decisions/README.md).
  Add a record when a choice is expensive to reverse; never rewrite an accepted one, supersede it with a new record.
- **Comments say why**, never what changed or when. Git history holds that.
