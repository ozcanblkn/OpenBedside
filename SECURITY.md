# Security policy

OpenBedside is a demonstrator that runs on **synthetic data**. It is **not a medical device** and must not be
connected to real patients or real hospital networks without the engineering, validation and regulatory work
that requires.

## Reporting a vulnerability
Please use GitHub's **private vulnerability reporting** ("Security" tab → "Report a vulnerability") instead of a
public issue. Expect an acknowledgement within a week. Coordinated disclosure is appreciated.

## Supported versions
Only the latest release on `main` receives fixes.

## Known limitations (by design, for a demo)
| Area | Demo behaviour | Production replacement |
|---|---|---|
| Sign-in | Built-in personas (nurse, physician, biomed), cookie auth | OIDC (Entra ID, Keycloak) or SMART on FHIR; MFA |
| Device protocols | Plain TCP/UDP/MLLP on the local network | Isolated medical-device VLAN; TLS-wrapped MLLP where supported |
| Broker | `guest/guest` in the compose file | Per-service users, vhosts, `amqps://`, least-privilege permissions |
| Hub ingest keys | Static keys in configuration | Secret store (Key Vault, Vault), rotation; or mTLS per site |
| FHIR push | Static bearer token | SMART Backend Services (signed JWT client credentials) |
| Audit log | In memory | Append-only, tamper-evident store with retention policy |
| Content-Security-Policy | Not set (fonts and SignalR load from CDNs) | Self-host assets and set a strict CSP |

## Hardening already in place
- Role-based authorization on every state-changing endpoint, with the acting user recorded in the audit log.
- Per-site ingest keys compared in constant time; a key only authorises events for its own site.
- Security headers on every response (`nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`,
  `Permissions-Policy`).
- Bounded queues and request-size limits on parsers (protocol analyser input is capped).
- Containers run as the non-root `app` user; systemd unit uses `NoNewPrivileges`, `ProtectSystem=strict`.
- `TreatWarningsAsErrors` and nullable reference types across the solution.
