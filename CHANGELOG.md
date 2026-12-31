# Changelog

All notable changes are documented here. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versioning: [SemVer](https://semver.org/).

## [1.0.0] — 2026-12-31

### Architecture
- Gateway restructured into layers (`Ingestion`, `Processing`, `Delivery`, `State`, `Api`, `Hosting`) with a
  36-line composition root.
- `OpenBedside.Contracts`: versioned integration events (`VitalsObserved`, `AlarmChanged`, `AdtOccurred`,
  `SiteHeartbeat`).
- `OpenBedside.Messaging`: `IEventBus` with an in-process transport and a RabbitMQ transport (topic exchange,
  durable per-subscriber queues, dead-lettering, publisher confirms, bounded outbox, reconnect with backoff,
  W3C trace propagation).
- `OpenBedside.ServiceDefaults`: OpenTelemetry (OTLP), `/health/live` and `/health/ready`, security headers.
- Architecture document with C4 and sequence diagrams; six ADRs.

### Added
- **OpenBedside Hub**: enterprise view across many gateways — sites, patients at risk across all sites, network
  alarm feed. Fed over RabbitMQ or HTTPS ingest with per-site API keys.
- **FHIR R4 push**: idempotent transaction Bundles (conditional Patient update, conditional Observation create,
  vital-signs and BP profiles), throttled and retried.
- **Hub forwarding** for firewalled sites; enterprise `docker-compose` with three hospitals, RabbitMQ, optional
  HAPI FHIR and Jaeger; `run-local.sh` for the same topology without Docker.
- Readiness checks for the event bus and the HL7 outbound queue; event-bus Prometheus metrics.
- Simulator seeds so several simulated hospitals have different patients.
- Release workflow: multi-arch images on GHCR for every `v*` tag.

### Earlier work (pre-1.0)
- Central station, bed view with waveforms, NEWS2, IEC 60601-1-8 alarms, ECG strips, arrhythmia analysis,
  flowsheet validation (OBX-11 R → F), SBAR handover, audit trail, role-based sign-in.
- HL7 v2 store-and-forward with an embedded EMR simulator; read-only FHIR R4 facade; protocol lab.
- Design engine (four themes), command palette, isometric ward map, unit analytics, trajectory forecast, guided tour.
