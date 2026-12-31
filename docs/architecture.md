# Architecture

OpenBedside is an ICU device-integration platform: it takes data from bedside devices, makes it clinically
useful (scores, alarms, trends) and delivers it to clinicians and hospital systems. This document explains
how it is built and how it grows. The decisions behind it are recorded in [`docs/adr`](adr/).

> Synthetic data only. The device protocols are fictional, and this is not a medical device.

## Contents

1. [System context](#1-system-context)
2. [Containers](#2-containers)
3. [Inside a gateway](#3-inside-a-gateway)
4. [Data flows](#4-data-flows)
5. [Integration events](#5-integration-events)
6. [Scaling](#6-scaling)
7. [Failure modes](#7-failure-modes)
8. [Security](#8-security)
9. [Observability](#9-observability)
10. [Deployment options](#10-deployment-options)
11. [Code map](#11-code-map)

## 1. System context

```mermaid
flowchart LR
    subgraph Unit["ICU (one per unit or hospital)"]
        M[Patient monitors]
        V[Ventilators]
        P[Infusion pumps]
    end
    HIS[(HIS / ADT)]
    EMR[(EMR / interface engine)]
    FHIR[(FHIR R4 server)]
    N([Nurses, physicians,<br/>clinical engineers])
    O([Operations / command centre])

    M -- "BSP · TCP push" --> GW
    V -- "VNT · UDP push" --> GW
    P -- "IPX · serial, polled" --> GW
    HIS -- "ADT^A01/A02/A03 · MLLP" --> GW
    GW[OpenBedside Gateway] -- "ORU^R01 / ORU^R40 · MLLP" --> EMR
    GW -- "transaction Bundle · HTTPS" --> FHIR
    GW -- "live UI · SignalR" --> N
    GW -- "integration events" --> HUB[OpenBedside Hub]
    HUB -- "enterprise view" --> O
```

The gateway is the system of record for *live* state: which device sits at which bed, the latest vitals
and the alarm state. The HIS is the source of truth for *who* lies in the bed, and the EMR for the chart.
OpenBedside never guesses a patient. Device data with no ADT association is counted, never charted.

## 2. Containers

```mermaid
flowchart TB
    subgraph Site A
        GA[Gateway A<br/>.NET 10, Kestrel]
    end
    subgraph Site B
        GB[Gateway B]
    end
    subgraph "Site C (strict firewall)"
        GC[Gateway C]
    end
    MQ{{RabbitMQ<br/>topic exchange<br/>openbedside.events}}
    H1[Hub replica 1]
    H2[Hub replica 2]
    LB[[Load balancer]]
    OT[(OTLP collector<br/>Jaeger / Tempo / Azure Monitor)]

    GA -- AMQP --> MQ
    GB -- AMQP --> MQ
    GC -- "HTTPS POST /api/ingest<br/>(per-site API key)" --> LB
    MQ --> H1
    MQ --> H2
    LB --> H1
    LB --> H2
    GA & GB & GC & H1 & H2 -. "traces · metrics · logs" .-> OT
```

| Container | Responsibility | State | Scales by |
|---|---|---|---|
| **Gateway** | Device and HL7 adapters, clinical processing, the outbound queue, the unit's UI and API | In memory, plus the outbound queue on disk | **Partitioning**: one gateway per unit or hospital |
| **Hub** | Enterprise read model: sites, patients at risk, alarm feed | In memory, rebuilt from events | **Replicas** behind a load balancer |
| **RabbitMQ** | Durable, at-least-once event transport between sites and services | Queues | Clustering, quorum queues |
| **FHIR server** (external) | Longitudinal clinical record | Database | Out of scope |

## 3. Inside a gateway

The gateway is a modular monolith. Each folder is one layer, and dependencies point inward toward the
domain library (`OpenBedside.Core`):

```mermaid
flowchart LR
    subgraph Gateway process
        direction LR
        I[Ingestion<br/>DeviceListener · VentilatorListener<br/>PumpPoller · AdtListener · ProtocolTap]
        C[(Bounded channel<br/>10k, drop-oldest)]
        P[Processing<br/>ObservationPipeline · AlarmService<br/>Forecast · Analytics · Workflows]
        S[(State<br/>WardState · AlarmEngine)]
        D[Delivery<br/>Hl7Outbound · FhirExporter · HubForwarder]
        B{{IEventBus}}
        A[Api<br/>REST · FHIR facade · SignalR hub]
    end
    I --> C --> P --> S
    P --> D
    P --> B --> D
    S --> A
```

- **Ingestion** speaks the device protocols. Its only job is framing, checksums, resynchronisation and
  connection life-cycle. Waveforms go straight to SignalR, because latency matters more than processing.
  Vitals go into a bounded channel. Under back-pressure it drops the *oldest* frames, because fresh vitals
  are worth more than stale ones.
- **Processing** runs on a single reader, so per-bed state needs no locks. It computes NEWS2, evaluates
  the IEC 60601-1-8 alarm rules, runs arrhythmia analysis and trends, and emits the HL7 cadence.
- **Delivery** never blocks Processing:
  - HL7 uses store-and-forward with head-of-line ordering, backoff and dead letters ([ADR 0003](adr/0003-hl7-store-and-forward.md)).
  - FHIR and the hub consume integration events.
- **`OpenBedside.Core`** is a dependency-free domain library (protocols, HL7, clinical rules, simulation),
  so it can be unit-tested without a host.

## 4. Data flows

### A vital sign, from device to chart

```mermaid
sequenceDiagram
    autonumber
    participant Mon as Monitor (BSP/TCP)
    participant In as DeviceListener
    participant Pipe as ObservationPipeline
    participant UI as Browser (SignalR)
    participant Q as Hl7Outbound
    participant EMR
    participant Bus as IEventBus
    participant F as FhirExporter
    Mon->>In: frame (sync AA 55, CRC-16)
    In->>Pipe: VitalsEvent via bounded channel
    Pipe->>Pipe: NEWS2, limits, trend point
    Pipe-->>UI: "bed" update (≈1 Hz)
    Note over Pipe: every Hl7IntervalSeconds, admitted patients only
    Pipe->>Q: ORU^R01 (OBX-11 = R, device id in OBX-18)
    Q->>EMR: MLLP, wait for ACK
    EMR-->>Q: MSA|AA
    Pipe->>Bus: VitalsObserved
    Bus->>F: (throttled to one set per bed per minute)
    F->>F: transaction Bundle: Patient PUT (conditional), Observations POST (ifNoneExist)
```

### An alarm, from bedside to command centre

`AlarmService` evaluates every bed once a second. On a transition it does four things:

1. Pushes the change to the unit's browsers over SignalR.
2. Queues an ORU^R40 for the EMR.
3. Schedules an ECG strip.
4. Publishes `AlarmChanged`.

The hub receives the event over AMQP or HTTPS and adds it to the network feed. With OpenTelemetry on,
the alarm's trace continues across the broker (W3C `traceparent` header), so one trace shows bedside → hub.

## 5. Integration events

The bounded contexts exchange *facts*, never commands, defined in `OpenBedside.Contracts`. That
assembly has no dependencies, so any .NET service can reference it.

| Event | When | Typical consumers |
|---|---|---|
| `VitalsObserved` | Scored vitals set, at the HL7 cadence | FHIR export, data lake, research |
| `AlarmChanged` | Raised, cleared or acknowledged | Hub feed, paging, alarm analytics |
| `AdtOccurred` | Admission, transfer or discharge accepted | Hub feed, bed management |
| `SiteHeartbeat` | Every 5 s per gateway | Hub read model |

Rules ([ADR 0002](adr/0002-integration-events-and-transports.md)):

- **Routing key** `{site}.{event-type}`. Bind `*.alarm.changed` for all sites, or `site-a_icu-1.#` for one site.
- **At-least-once delivery**. Every event has an `Id`, and consumers de-duplicate. The FHIR export is
  idempotent by construction (conditional create).
- **Additive evolution**. Within a `SchemaVersion`, fields are only added, and consumers ignore unknown
  members (this is tested). A breaking change gets a new event type.
- **One queue per subscriber name**:
  - Same name means competing consumers (scale out).
  - Different names mean fan-out.
  - Failing messages are dead-lettered to `{queue}.dead` instead of being redelivered forever.

## 6. Scaling

| Dimension | Approach | Why |
|---|---|---|
| More beds in one unit | Vertical: one gateway handles hundreds of device connections. The pipeline is a single reader over a bounded channel. | Device sockets are sticky. A unit is a natural partition, with no shared state between units. |
| More units or hospitals | **Add gateways**: one per unit or site, each with its own `Messaging:Site`. | No coordination is needed between gateways. A gateway failure is contained to one unit. |
| More enterprise users | **Hub replicas** behind a load balancer. Each replica builds its own read model from a non-durable, per-replica queue. | Stateless and rebuilt from events, so there is no database to scale or migrate. |
| More event consumers | New subscriber names on the exchange. The publisher is unchanged. | Fan-out is free for the producer. |
| Heavier consumers (e.g. FHIR export) | Same subscriber name on N instances: competing consumers. | The broker distributes the work. |
| Broker throughput | RabbitMQ cluster with quorum queues. Queue length limits on telemetry-style queues. | Standard RabbitMQ operations. |

**What is deliberately *not* done:**

- Running several gateway replicas for the same unit. Devices hold a TCP session with one gateway. High
  availability for a unit is an active/passive pair with the device-side failover address, not load balancing.
- A Redis backplane for SignalR. Each browser talks to the gateway that owns its unit, so there is nothing
  to fan out across nodes. If the UI were split from the gateway later, the backplane (or Azure SignalR
  Service) is a one-line addition. See [ADR 0002](adr/0002-integration-events-and-transports.md).

## 7. Failure modes

| Failure | Effect | Behaviour |
|---|---|---|
| Device frame corrupted | One frame lost | CRC or LRC check, resync on the next sync bytes, `errors` and `lost` counters per link |
| Device goes silent | Technical alarm | `*_OFFLINE` alarm after `OfflineAfterSeconds`. Physiological alarms for that bed are cleared rather than left stale. |
| EMR down or slow | Charting delayed | Store-and-forward queue, persisted to disk, exponential backoff, strict order. `/health/ready` reports **Degraded** above 200 queued. |
| EMR rejects a message (AE/AR) | One message parked | Moved to the dead-letter list so it cannot block the line. Can be resent or discarded from the UI (audited). |
| Gateway restarts | Brief gap | Outbound queue restored from disk. Device and HIS clients reconnect with backoff. |
| RabbitMQ down | Hub view goes stale | Gateways keep monitoring. Events are buffered in a bounded outbox (50k, oldest shed and counted), and the in-flight event survives reconnects. Readiness reports **Degraded**, not Unhealthy, so the orchestrator does not restart a working gateway. |
| RabbitMQ down, seen from the hub | Broker-connected sites go stale; HTTPS sites stay live | The hub applies HTTPS-ingested events locally before republishing them. When the broker returns, each hub replica redeclares its non-durable queues and the next heartbeat (≤ 5 s) restores every site. Alarms published while the hub's queues did not exist are not in the hub feed: the hub is a live overview, and the unit gateway and the EMR stay the record. Verified with Docker: broker stopped, 63 events buffered on one gateway, 0 dropped, drained after reconnect. |
| Hub unreachable over HTTPS | Hub view goes stale | Heartbeats are superseded every 5 s. Alarms and ADT are retried with backoff. |
| A consumer throws | That message only | In-process: logged and counted, and other consumers are unaffected. RabbitMQ: nack without requeue, goes to `.dead`. |
| FHIR server returns 4xx | One vitals set not charted | No retry for validation errors (except 408 and 429), surfaced in `/api/interfaces`. 5xx and timeouts are retried. |
| Late or duplicate events at the hub | None | Heartbeats are applied only if newer. Alarm and ADT events are de-duplicated by id. |

## 8. Security

This is a demonstrator. The controls below show *where* production controls go. They are not a claim
of compliance.

- **Network zoning.** Device protocols (TCP, UDP, MLLP) belong on an isolated medical-device VLAN.
  Only HTTPS and AMQPS leave the unit.
- **Identity.** Cookie authentication with role-based policies (Nurse, Physician, Biomed). Every change
  to limits, validation, dead letters or EMR mode is audited with the signed-in name. In production,
  replace the demo personas with OIDC (Entra ID, Keycloak) or SMART on FHIR.
- **Hub ingestion.** Each site has its own API key, compared in constant time. A key is valid only for
  the site the event claims, so one site cannot impersonate another.
- **Transport.** Use `amqps://` and HTTPS end-to-end. FHIR push supports a bearer token. Use SMART
  Backend Services (client-credentials JWT) for real EHRs.
- **HTTP hardening.** `nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer` and
  `Permissions-Policy` on every response.
- **Data minimisation.** Integration events carry what a consumer needs (MRN, name, coded values), and
  heartbeats carry summaries, not waveforms. See [`SECURITY.md`](../SECURITY.md) and
  [`docs/compliance.md`](compliance.md).

## 9. Observability

| Signal | Where |
|---|---|
| Prometheus metrics | `GET /metrics`: device links per protocol, HL7 counts, outbound queue, event bus (published, consumed, dropped, failed, buffered, connected) |
| Health probes | `GET /health/live` (process) and `GET /health/ready` (event bus, HL7 outbound), JSON detail, with Degraded distinct from Unhealthy |
| Traces, metrics, logs | OpenTelemetry over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Covers ASP.NET Core, HttpClient, runtime, and the `OpenBedside.*` sources. Messaging spans follow the OTel semantic conventions, with context propagated through RabbitMQ. |
| Protocol tap | `/api/tap`: live byte-level view of every device link, for commissioning |

## 10. Deployment options

| Option | Use | How |
|---|---|---|
| Single binary | Laptop demo, one unit | `dotnet run --project src/OpenBedside.Gateway` |
| Windows Service or systemd | Hospital server | [`deploy/install-windows-service.ps1`](../deploy/install-windows-service.ps1), [`deploy/openbedside.service`](../deploy/openbedside.service) (`Type=notify`) |
| Docker, one unit | Evaluation | `docker compose up` (root `docker-compose.yml`) |
| Enterprise topology | 3 hospitals, hub, RabbitMQ, optional HAPI FHIR and Jaeger | [`deploy/enterprise/docker-compose.yml`](../deploy/enterprise/docker-compose.yml) |
| Enterprise without Docker | Same topology over HTTPS forwarding | [`deploy/enterprise/run-local.sh`](../deploy/enterprise/run-local.sh) |
| Kubernetes | Production-like | One Deployment per gateway (replicas: 1, device ports via a LoadBalancer or hostNetwork on the device VLAN). Hub as a Deployment with N replicas. Probes on `/health/live` and `/health/ready`. |

Images are published to GHCR on every `v*` tag (`linux/amd64` and `linux/arm64`).

## 11. Code map

```
src/
  OpenBedside.Contracts/        integration events: the public, versioned API between services
  OpenBedside.Core/             domain: device protocols, HL7 v2, NEWS2, alarms, arrhythmia, forecast, simulation
  OpenBedside.Messaging/        IEventBus + InMemory and RabbitMQ transports, health check, tracing
  OpenBedside.ServiceDefaults/  OpenTelemetry, health endpoints, security headers (shared by every service)
  OpenBedside.Gateway/
    Ingestion/                  device and ADT adapters, protocol tap
    Processing/                 pipeline, alarms, forecast, analytics, clinical workflows, event publishing
    Delivery/                   HL7 store-and-forward, FHIR facade and push, hub forwarding, health
    State/                      ward and bed state, options
    Api/                        REST endpoints by area, auth, metrics, DTOs
    Hosting/                    composition root (AddOpenBedsideGateway)
    Simulation/                 the embedded ICU (real sockets, no hardware)
    wwwroot/                    central-station UI (vanilla ES modules, canvas, SVG)
  OpenBedside.Hub/              enterprise read model, HTTPS ingest, UI
  OpenBedside.Simulator/        stand-alone device simulator for an external gateway
tests/
  OpenBedside.Tests/            unit, protocol, clinical, messaging, FHIR, full-gateway integration, RabbitMQ (CI)
  OpenBedside.Hub.Tests/        read model and ingest security
```
