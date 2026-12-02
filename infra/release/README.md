# Controlled beta deployment acceptance

This directory contains deployment verification, not an Internet-facing
installer. The existing infra/dev stand is disposable and must stay
private. Choose the supported host, domain, jurisdiction, backup policy
and operator before exposing any service.

## External preflight

From an independent client network, with the normal OS trust store:

```sh
python3 infra/release/preflight.py \
  --issuer https://identity.example.net/realms/locus \
  --api https://api.example.net --schema 36 --mode read-only
```

Replace the example domains and expected schema with the actual deployment.
The probe verifies public DNS, direct HTTPS and certificate trust without
redirects or environment proxies, exact Keycloak issuer/PKCE endpoints,
public signing keys, schema readiness, one bounded public catalog page,
anonymous denial of private/account/moderation routes, read-only gate and
denial of public Keycloak admin paths. It sends no player credentials.
Use --private for a private DNS/loopback pilot; TLS verification is unchanged.
The private mode deliberately does not assert public DNS or admin isolation.

The external probe is not a security audit: it does not prove that every
admin route is inaccessible, every proxy path is canonical, storage and
worker permissions are safe, or authenticated play works. It must run from
the intended external client network after every deployment change.
Use independent authenticated two-account acceptance as well.

## Before exposing the pilot

- Use separate identity/API origins with publicly trusted TLS, private
  PostgreSQL and worker networks, firewall-denied admin access, and a
  reverse proxy with bounded connections, request sizes and bandwidth.
- Keep the API out of the Docker daemon trust boundary. The current
  single-host storage implementation requires its object-root owner UID;
  do not treat same-UID API and rootful-Docker scheduler as a production
  isolation boundary. Separate runtime security/credentials and verify
  cross-service access on the chosen host before enabling public writes.
- Provision dedicated capacity, quotas and backup/restore; keep all secret
  material off the release artifact. Build the Windows client with the
  trusted CMake origin pair for this deployment.
- Keep Registration__InvitesEnabled and Publication__HttpEnabled off
  until approved. Maintenance__ReadOnly=true allows preflight without
  mutation admission. Stop both API and scheduler for schema migration
  and offline backup; read-only HTTP is not enough.
- Approve legal/content/privacy/support and recovery processes before
  inviting real users. No public deployment is performed by this probe.
