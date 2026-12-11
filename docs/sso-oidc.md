# Single sign-on with OpenID Connect

BinStash can sign users in through any OpenID Connect identity provider (IdP): Keycloak,
Microsoft Entra ID, ADFS, Okta, Auth0 and others. SSO runs alongside password sign-in. It covers
the web app and the CLI.

## How it works

1. The login page shows a **Sign in with …** button for each active provider. The button goes to
   `GET /api/auth/sso/{provider}/login`.
2. The server starts an **authorization-code flow with PKCE (S256)**, using the standard ASP.NET
   Core OpenID Connect handler. The handler generates `state` (bound to a correlation cookie) and
   `nonce` (bound to a nonce cookie) and validates both on the way back. The IdP returns to
   `/api/auth/sso/{provider}/callback`. The handler then redeems the code over the back channel and
   validates the ID token's signature, issuer, audience and nonce. If the IdP advertises Pushed
   Authorization Requests, the handler uses them.
3. The validated identity goes into Identity's five-minute **external cookie**, never directly
   into a session. `GET /api/auth/sso/complete` applies the linking rules below.
4. On success the user gets exactly what a password sign-in gives:
   - **Web:** the `.AspNetCore.Identity.Application` cookie (persistent, the same as
     `/api/auth/login?useCookies=true`).
   - **CLI:** the BinStash access/refresh token pair. See [CLI](#cli).

IdP tokens are not stored (`SaveTokens = false`). BinStash only uses them to identify the person.

SSO logins are written to the instance audit log:

| Action | Meaning |
| --- | --- |
| `auth.sso.login.succeeded` | Login succeeded. Metadata: provider, issuer, subject, resolution. |
| `auth.sso.login.failed` | The linking rules refused the login. Metadata: `reason`. |
| `user.sso_provisioned` | A user was created just-in-time. |
| `user.external_login.linked` | An existing account was linked by verified email. |
| `auth.sso.cli_token.issued` | The CLI redeemed its code for tokens. |
| `auth.sso.cli_token.rejected` | A CLI code was refused. |
| `instance.sso_config.changed` | SSO settings changed. Keys only, never values. |

## Configuration

### Where settings live (source of truth)

SSO settings are ordinary configuration under `Auth:Oidc`. They resolve with the same precedence
as every other instance setting:

1. environment variables, e.g. `Auth__Oidc__Providers__entra__ClientSecret`
2. `appsettings*.json`
3. the `InstanceSettings` database table. This is what **Instance → Settings → Single sign-on**
   in the admin UI edits.

The **merged configuration is the source of truth**. Pin a value in the environment or
appsettings when it belongs to the deployment and should be immutable from the UI (typically
`ClientSecret`). Leave the rest to the UI. The UI shows externally pinned fields as read-only and
refuses edits to them, so an edit is never saved and then silently overridden. A provider that is
partly defined in the environment cannot be deleted from the UI.

Prefer supplying the **client secret through the environment or a secret store**. A secret saved
from the UI is stored in the database in clear text, the same as the SMTP password. It is masked
in the API and never written to the audit log.

### Restart required for connection settings

ASP.NET Core registers authentication handlers once, at startup. Changes to these settings
therefore need a **server restart**:

- adding or removing a provider
- `Authority`, `ClientId`, `ClientSecret`, `Scopes`
- `RequireHttpsMetadata`, `GetClaimsFromUserInfoEndpoint`
- the claim mappings

Until the restart, the admin UI shows a **Restart required** banner and a per-provider
`restart` badge, and the API reports `pendingRestart: true`. A new provider is not offered on the
login page until the restart.

These settings take effect on the **next login**, with no restart:

- `Enabled`
- `DisplayName`
- `AutoProvision`
- `TrustEmailWithoutVerifiedClaim`
- `DefaultTenantId`
- `AllowedEmailDomains`
- `DisablePasswordLoginForNonAdmins`

With several server replicas, a change made in the admin UI is only reloaded by the replica that
handled it. The others pick it up on their next restart, because the database configuration
layer has no cross-process change notification.

### Reference

| Key (`Auth:Oidc:…`) | Default | Meaning |
| --- | --- | --- |
| `DisablePasswordLoginForNonAdmins` | `false` | When at least one provider is active, only instance admins may use a password. See [Password sign-in](#password-sign-in). |
| `Providers:{key}:Enabled` | `true` | Offer this provider. |
| `Providers:{key}:DisplayName` | key | Button label. |
| `Providers:{key}:Authority` | — | Issuer URL. Discovery is read from `{Authority}/.well-known/openid-configuration`. |
| `Providers:{key}:ClientId` | — | |
| `Providers:{key}:ClientSecret` | — | Confidential client secret. |
| `Providers:{key}:Scopes` | `openid profile email` | Space- or comma-separated. `openid` is always added. |
| `Providers:{key}:RequireHttpsMetadata` | `true` | Setting it to `false` only works in the `Development` environment, e.g. for a local Keycloak on http. |
| `Providers:{key}:GetClaimsFromUserInfoEndpoint` | `true` | Also read the userinfo endpoint. |
| `Providers:{key}:EmailClaim` | `email` | Claim mappings. |
| `Providers:{key}:EmailVerifiedClaim` | `email_verified` | Claim mappings. |
| `Providers:{key}:GivenNameClaim` | `given_name` | Claim mappings. |
| `Providers:{key}:FamilyNameClaim` | `family_name` | Claim mappings. |
| `Providers:{key}:NameClaim` | `name` | Claim mappings. |
| `Providers:{key}:TrustEmailWithoutVerifiedClaim` | `false` | **Risk.** See [Linking rules](#linking-and-provisioning-rules). |
| `Providers:{key}:AutoProvision` | `true` | Just-in-time account creation. |
| `Providers:{key}:DefaultTenantId` | empty | The tenant new SSO users join as plain members. If empty: the instance default tenant in single-tenant mode, none in multi-tenant mode. |
| `Providers:{key}:AllowedEmailDomains` | empty (any) | Space- or comma-separated domains allowed to create or link an account. |

`{key}` is 1–32 lowercase letters, digits or hyphens, e.g. `keycloak` or `entra`. It appears in
the redirect URI:

```
https://<binstash-host>/api/auth/sso/{key}/callback
```

BinStash builds this URI from **`Domain:BaseUrl`** (Instance → Settings → Domain), the same
public origin it uses for email links. If `Domain:BaseUrl` is not set, it uses the scheme and host
of the incoming request. Behind a reverse proxy that terminates TLS or rewrites the host, **set
`Domain:BaseUrl`**: the server does not process `X-Forwarded-*` headers. The admin UI shows the
exact URI to register. Users must reach BinStash through that same origin, because the login
cookies are set on the host where the login started.

SSO start requests (`/login`, `/cli`) and the CLI token exchange share the
`RateLimiting:Authentication` budget with password logins. The default is 10 requests per minute
per client IP. Raise it if many users sign in from behind one NAT or proxy address.

The completion step (`/api/auth/sso/complete`) has its own, more generous budget,
`RateLimiting:SsoCompletion`: by default 60 requests per minute per client IP. A tight limit there
would discard logins the user has just finished at the IdP. Like every policy it is configured with
`PermitLimit` and `Window`, e.g. `RateLimiting__SsoCompletion__PermitLimit=120`.

Example environment for a container deployment:

```bash
Auth__Oidc__Providers__entra__DisplayName="Contoso account"
Auth__Oidc__Providers__entra__Authority="https://login.microsoftonline.com/<tenant-id>/v2.0"
Auth__Oidc__Providers__entra__ClientId="<application-id>"
Auth__Oidc__Providers__entra__ClientSecret="<secret>"
Auth__Oidc__Providers__entra__AllowedEmailDomains="contoso.com"
```

## Linking and provisioning rules

`ExternalLoginResolver` maps an IdP identity to a BinStash account. It tries these steps in order,
and stops at the first one that applies:

1. **Existing link.** If an external login with the same **(issuer, subject)** exists, that
   account signs in. The email is not consulted, so an address change at the IdP does not matter.
   The key is the validated ID token's `iss`, not the provider key. Repointing a provider key at
   a different IdP therefore cannot inherit the old IdP's users.
2. **Email must be trusted.** Without an `email`, the login is refused (`missing_email`).
   Otherwise the IdP must assert `email_verified=true`, unless the provider sets
   `TrustEmailWithoutVerifiedClaim` (default off). If it does neither, the login is refused
   (`email_not_verified`). This applies to linking and to provisioning.
3. **Domain allow-list.** If `AllowedEmailDomains` is set and the domain is not in it, the login
   is refused (`email_domain_not_allowed`).
4. **Link by verified email.** If a local account has that email, it is linked, with these
   exceptions:
   - **Unconfirmed local account:** refused (`unconfirmed_local_account`). Someone else may have
     pre-registered the address with a password they still know (account pre-hijacking).
   - **Instance admin or 2FA-enabled account:** refused (`privileged_account`). Implicit linking
     would let control of the IdP account replace a stronger local credential. These users keep
     signing in with their password. Admins in particular remain the break-glass path.
5. **Just-in-time provisioning** (`AutoProvision`, default on). The new account:
   - is email-confirmed, because the IdP vouched for the address;
   - has no password;
   - is linked to (issuer, subject);
   - joins the default tenant as a **plain member with no roles**. It does not use the
     registration path, which makes the first joiner of a single-tenant instance its admin.

   With `AutoProvision` off, unknown identities are refused (`provisioning_disabled`), but
   existing accounts can still be linked by verified email.

Every path then applies the checks a password login gets. A login is refused if the account is
disabled (`account_disabled`), locked out (`locked_out`), or Identity would not allow it to sign
in (`not_allowed`).

### Why `email_verified` matters

When BinStash links by email, the email is the credential. If the IdP lets users set an arbitrary
address without verifying it, anyone with an account at that IdP can claim
`victim@yourcompany.com` and be signed in as the victim. Requiring `email_verified=true` closes
this hole.

`TrustEmailWithoutVerifiedClaim` exists because some IdPs never send the claim. Microsoft Entra
ID is the main one. Only enable it when the IdP guarantees that users cannot choose their email,
and restrict `AllowedEmailDomains` to your own domains. The admin UI shows a warning while it is
on.

### Two-factor authentication

An SSO login does not ask for BinStash's local TOTP code. Multi-factor authentication is the
IdP's responsibility, so enforce it there (Conditional Access, Keycloak OTP policy). Accounts that
already have local 2FA are never linked implicitly, as described above.

## Password sign-in

Password sign-in stays enabled by default. `DisablePasswordLoginForNonAdmins` makes SSO mandatory
for everyone except instance admins:

- Non-admin password logins are refused with `403`. The refusal comes only after the password
  check, so it does not reveal anything to someone who does not know the password.
- The login page hides the password form behind an *Administrator? Sign in with a password* link.
- The setting has no effect while no provider is active, so users can never be locked out
  entirely.
- Non-admins cannot use self-service password reset either (see below).

### Self-service password reset

*Forgot password* (`/api/auth/forgotPassword`, `/api/auth/resetPassword`) is refused when:

1. `DisablePasswordLoginForNonAdmins` is in effect for the account: the same condition the
   password sign-in check uses (switch on, at least one provider active, account not an instance
   admin).
2. The account is **SSO-only**: it has no local password and at least one external login, which is
   what just-in-time provisioning creates. This applies regardless of the switch and of the
   account's roles. A local account that was later linked to an IdP keeps its password and is not
   affected.

`forgotPassword` then answers exactly as for an unknown address and sends no mail, so the refusal
does not reveal anything about the account. `resetPassword` answers exactly as for an invalid
reset code, including for a code that was issued before the restriction applied. Each refusal is
recorded in the audit log as `user.password.reset_requested` or `user.password.reset_completed`
with outcome `Denied` and a `reason` of `password_login_disabled` or `sso_only_account`.

A successful self-service reset revokes all of the account's refresh tokens, as the admin reset
does, and rotates the security stamp, so sessions from before the reset end on their next request.
A signed-in user changing their own password (`/api/auth/manage/info`) gets the same treatment,
audited as `user.password.changed`; only the browser session that made the change is kept.

**Break-glass:** an instance admin can still set a password on any account, including an SSO-only
one, with the `resetUserPassword` mutation (Instance → Users). That path is never blocked and is
audited as `user.admin.password_reset`.

## Setup: Keycloak

1. Create a realm, e.g. `binstash`, or use an existing one.
2. **Clients → Create client:**
   - Client type: OpenID Connect. Client ID: `binstash`.
   - Client authentication: **On** (confidential client).
   - Authentication flow: **Standard flow** only. Turn off direct access grants.
   - Valid redirect URIs: `https://<binstash-host>/api/auth/sso/keycloak/callback`.
   - Advanced → *Proof Key for Code Exchange Code Challenge Method*: `S256` (optional; BinStash
     always sends S256).
3. Copy the client secret from **Credentials**.
4. Users need an email. *Email verified* must be on for linking and provisioning to work. Under
   **Realm settings → Login**, *Verify email* makes Keycloak handle that.
5. Configure BinStash:
   - Authority: `https://<keycloak-host>/realms/binstash`
   - Client ID: `binstash`
   - Client secret: from step 3
   - Scopes: `openid profile email`

   Keycloak sends `email`, `email_verified`, `given_name`, `family_name` and `name` with these
   scopes, so the default claim mappings work.
6. Restart BinStash if you configured it from the UI.

## Setup: Microsoft Entra ID

1. **App registrations → New registration**
   - Supported account types: *Accounts in this organizational directory only*
     (single tenant). Multi-tenant apps are not supported: the issuer varies per tenant and
     BinStash validates a single issuer per provider.
   - Redirect URI: platform **Web**, `https://<binstash-host>/api/auth/sso/entra/callback`.
2. **Certificates & secrets → New client secret.** Note when it expires: rotating it is a
   `ClientSecret` change, which needs a restart.
3. **Token configuration → Add optional claim → ID → `email`** (and `given_name`/`family_name`
   if you want names).
4. **API permissions:** `openid`, `profile` and `email` (Microsoft Graph, delegated) are
   enough. Grant admin consent.
5. Configure BinStash:
   - Authority: `https://login.microsoftonline.com/<tenant-id>/v2.0`. Use the tenant-specific
     authority, not `common` or `organizations`.
   - Client ID: the *Application (client) ID*
   - Client secret: from step 2
   - Scopes: `openid profile email`
6. **Email claims:** Entra does **not** send `email_verified`, and `email` comes from the
   user's mail attribute, which can be edited in some tenant configurations. Choose one option:
   - Keep `TrustEmailWithoutVerifiedClaim = false`. Entra users are then only signed in through
     an existing link, and **cannot be provisioned or linked by email**. This is safe but not
     useful on its own.
   - Set `TrustEmailWithoutVerifiedClaim = true` **and** restrict `AllowedEmailDomains` to your
     verified corporate domains. This is the practical pilot setting. Accept the risk that a
     directory admin or a user who can change their mail attribute can claim another address in
     those domains.
   - Entra can also emit the optional claim `xms_edov` (email domain owner verified). Mapping
     `EmailVerifiedClaim` to `xms_edov` would avoid the trust flag. This has not been tested
     with BinStash; check Microsoft's current documentation for the claim's semantics first.
   - Alternatively, map `EmailClaim` to `preferred_username` (the UPN). It is unique within the
     tenant and not user-editable, but it is not always a deliverable mail address.
7. **ADFS** works the same way:
   - Authority: `https://<adfs-host>/adfs`
   - Create an *application group* with a server application and a web API.
   - Claim rules must emit `email`.
   - ADFS does not send `email_verified` either, so the same considerations apply.

## CLI

```bash
binstash auth login --sso --url https://binstash.example.com
binstash auth login --sso --provider entra --url https://binstash.example.com
binstash auth login --sso --no-browser --url https://binstash.example.com   # headless: open the printed URL elsewhere
```

The flow follows RFC 8252 (native apps):

1. The CLI starts a listener on `127.0.0.1:<random port>`. It generates a PKCE verifier/challenge
   pair and a random `state`.
2. It prints, and by default opens, `https://<server>/api/auth/sso/{provider}/cli?port=…&state=…&code_challenge=…&code_challenge_method=S256`.
3. After the usual browser login, the server redirects to
   `http://127.0.0.1:<port>/callback?code=…&state=…`. The server builds that address from the
   validated port number alone, so the redirect can never target another host. The `code` is a
   two-minute, single-use, Data-Protection-sealed value bound to the CLI's challenge. It is
   useless without the verifier, which never leaves the CLI process.
4. The CLI posts the code and verifier to `POST /api/auth/sso/cli/token`. It receives the same
   access/refresh token pair as `auth login`, and stores it in the same encrypted credential
   store.

The browser never sees a BinStash token.

Single use is enforced per server process. Across several replicas, a code could in theory be
redeemed twice within its two-minute lifetime, but only by someone who also holds the verifier.

## Operational notes and limitations

- **Deprovisioning is not automatic.** Disabling a user at the IdP stops new SSO logins, but
  BinStash does not hear about it: refresh tokens it already issued stay renewable for up to
  30 days. Disable the user in BinStash as well, under **Instance → Users → Disable account**
  (GraphQL `disableUser`, instance admins only, audited as `user.admin.disabled`). Disabling:
  - refuses every sign-in: password, two-factor, SSO (`AccountDisabled`) and the CLI's SSO code
    exchange;
  - revokes every refresh token and rotates the account's security stamp. Cookie sessions and
    access tokens are re-checked on every request, so they stop working on their next request,
    not when they expire. Requests already in progress finish, and long-lived connections (an
    open GraphQL subscription socket, a gRPC ingest stream) keep running until they close;
  - refuses API keys the account holds.

  **Enable account** (`enableUser`) lets the account sign in again, but none of its old sessions
  come back. An admin cannot disable their own account or the last active instance admin. An admin
  password reset does not re-enable a disabled account. (A JIT user cannot give themselves a local
  password through *Forgot password*; see [Self-service password reset](#self-service-password-reset).)
- **Erasure.** A disabled account can be anonymized (**Anonymize account**, `anonymizeUser`,
  irreversible). Its email, names, password, two-factor data, external (SSO) logins, roles,
  memberships, repository grants, refresh tokens and API keys are removed. The row stays, under a
  placeholder address, so audit entries and other references to its id stay valid. Audit entries
  written before the erasure keep the email address they recorded; they age out with the audit
  trail. Because the external login is removed, a provider with `AutoProvision` on creates a
  **new** account if the same person signs in through SSO again. Block them at the IdP first.
- No SAML or LDAP. ADFS and Entra are supported through OIDC.
- No IdP-initiated login, no front-channel or back-channel logout, and no group-to-role mapping.
  New users always start as plain members, and admins assign roles in BinStash.
- No self-service linking or unlinking of external logins, and no "linked logins" view on a
  profile page. The app has no profile page yet.
