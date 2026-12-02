# Private identity provider

Keycloak 26.8.2 is the selected **development** OIDC provider. It is not
part of the game executable or the API process. The realm has no committed
users, credentials, signing keys or administrative access for the API.
The development image tag and registry digest are pinned for reproducibility;
review security releases and verify image provenance before deploying. The production provider may be
changed without changing the desktop protocol or scoring engine.

## Local development

Install Docker Compose and obtain a local TLS certificate trusted by your
OS/browser with IP SAN 127.0.0.1. Put the certificate and private key in
a private directory outside the repository as tls.crt and tls.key. Give
the container's non-root user read access to the files (prefer restricted
group permissions); never commit or publicly distribute private keys.
Do not disable TLS certificate checks.

Set LOCUS_IDENTITY_TLS_DIR to the absolute directory, and
LOCUS_IDENTITY_ADMIN / LOCUS_IDENTITY_PASSWORD to unique local bootstrap
credentials via your shell or local secret manager. From this directory:

```sh
docker compose up -d
```

The admin console is https://127.0.0.1:5444/admin/. The issuer is
https://127.0.0.1:5444/realms/locus. Create an invited test user in the
locus realm and set a password via Keycloak. Copy the user's immutable
ID (subject), not their username or email. For an existing local dev
PostgreSQL database, apply migrations then provision a new server player:

```sh
export Auth__Issuer=https://127.0.0.1:5444/realms/locus
export Auth__Audience=https://api.locus.test
dotnet run --project ../../server -- provision-player SUBJECT TestPlayer
dotnet run --project ../../server
```

The provision command creates a new player and identity in a single
transaction. Duplicate names or subjects fail without modifying existing
players. The operator must verify the subject in the trusted realm
before provisioning. Do not use the player's local desktop ID.

Native client contract: public client locus-desktop, authorization code
with mandatory S256 PKCE, loopback IP redirect with ephemeral port,
scope locus.player (OAuth API access; no openid in the desktop request).
The callback must include the exact issuer (RFC
9207). Native C++ PKCE/state/nonce generation and callback parsing now exist;
a one-shot Windows loopback listener with bounded HTTP parsing and
cancellation now exists. The independent WinHTTP adapter enforces HTTPS,
OS certificate validation, origin-bound requests and response budgets.
Discovery and browser code exchange now exist; identity is established only
through the validated HTTPS game API /me response, not an ID token. The session worker now schedules refresh before expiry, requires a new
refresh token and unchanged player ID, supports cancellation and best-effort
revocation on explicit logout, and exposes credential-free snapshots.
The Windows worker stores only the refresh credential and expected player
ID in Credential Manager, scoped to the configured issuer/API/client,
and holds a per-Windows-user session lease across processes. Restore consumes
the saved credential before refresh, validates the server player and saves
only the rotated token. A crash or network failure may require login again.
The Windows desktop wires startup restore and a separate Home online
account control when the trusted operator configuration is supplied.
Set the following environment variables before starting LOCUS (PowerShell):

```powershell
$env:LOCUS_ONLINE_ISSUER = 'https://127.0.0.1:5444/realms/locus'
$env:LOCUS_ONLINE_API = 'https://127.0.0.1:5445'
```

The API origin above is an example: configure a trusted HTTPS endpoint
at that address (or substitute your actual TLS ingress). No trailing slash.
Client ID is locus-desktop. Start the game in this environment; the Home
online control allows sign-in, cancellation and sign-out. The local profile
and existing local results remain separate. Without these variables the
game starts offline and creates no account worker. The private API must also have a trusted HTTPS listener or
TLS ingress for the native client; the current HTTP smoke endpoints are not
valid native transport targets. The native flow validates state and issuer,
uses the system browser and binds the listener to loopback only. An OIDC flow consuming an ID
token would also need nonce and ID-token validation. No password grant, client secret, implicit
grant, service-account token or token exchange. Access tokens use RS256,
at+jwt, separate API audience and 120-second lifetime; refresh rotation
allows zero reuse. ID tokens are not API credentials. The dedicated player
scope explicitly maps the immutable Keycloak subject into the access token;
replacing default client scopes otherwise removes the built-in subject mapper.
For an existing realm, add the Subject (sub) protocol mapper to the
locus.player client scope (access token and introspection enabled). This
preserves existing user IDs; do not reset the database merely to update a mapper.

Registration is closed to the public. Private subject-bound invitation
redemption is opt-in via Registration__InvitesEnabled=true in the API;
operators create the identity in this realm and issue an invitation, not
a database player, for the first native sign-in.
The local provider uses Keycloak dev mode and a disposable embedded
database; the named volume retains realm state between restarts. Import
does not overwrite an existing realm; inspect configuration after any
upgrade. For a disposable reset, docker compose down -v deletes all
identity data and invalidates existing subject mappings. Do not use this
command on a real account database.

## Production gates

Do not deploy this compose file publicly. Production needs optimized
Keycloak start mode, dedicated PostgreSQL database/role, real TLS and
hostname, restricted admin ingress, secret rotation, backups, MFA policy,
verified email and recovery, registration abuse protection, monitoring
and a tested update procedure. Bootstrap credentials must be removed
after setup. Revocation of refresh credentials ends future issuance;
already issued JWTs remain valid until expiry plus clock skew unless
LOCUS disables/unlinks the player. A session-specific immediate
revocation design is still pending. No public release is authorized by
this development setup.

References: [Keycloak server guide](https://www.keycloak.org/server/),
[OIDC native redirect](https://www.keycloak.org/securing-apps/oidc-layers),
[RFC 8252](https://www.rfc-editor.org/rfc/rfc8252),
[OAuth security BCP](https://www.rfc-editor.org/rfc/rfc9700).

### Account settings and recovery

HOME / ACCOUNT SETTINGS / MANAGE SIGN-IN opens the configured Keycloak
realm's HTTPS account console in the system browser, even before native
sign-in. No LOCUS token, password or account identifier is included in
the URL. The account console owns password/email changes and provider
session management. Native sign-out still revokes the refresh token;
real-provider integration tests verify subsequent refresh rejection.
Already-issued API JWTs can survive until expiration plus clock skew;
immediate per-session access-token revocation is not implemented.

For a real beta realm, the operator must configure working authenticated
TLS SMTP, verify delivery to an owned test mailbox, enable Verify Email
and Forgot Password in Keycloak, and verify password recovery and session
revocation on two separate test accounts. Keep self-registration disabled
for invite-only admission, and require verified recovery addresses before
issuing invitations. Do not copy fixture email addresses into production
or enable reset on the disposable realm without mail delivery. Recovery
messages/passwords stay in Keycloak. Never change a user's immutable
subject or bind a different subject by email during recovery. The private
fixture deliberately has recovery disabled; SMTP credentials, delivery
and real-user recovery acceptance are not provided by the repository.

For a controlled Windows beta build, set both CMake cache values
`-DLOCUS_RELEASE_ISSUER=https://identity.example/realms/locus` and
`-DLOCUS_RELEASE_API=https://api.example` (replace example hosts with
your verified deployment). The pair is compiled into locus.exe and cannot
be overridden by LOCUS_ONLINE_ISSUER/API at runtime. Use a separate fresh
build directory for each deployment; ordinary development builds leave
both values empty. This embeds only public HTTPS addresses, not secrets
or certificate trust exceptions. Real DNS, certificate validation and
release acceptance still apply.

A separate versioned production template is now in
../release/identity with the private realm generator
../release/render_identity.py. See ../release/README.md. This keeps the
development realm disposable; do not copy fixture credentials into
the production configuration.
