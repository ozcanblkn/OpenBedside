# OpenBedside

[![CI](https://github.com/ozcanblkn/OpenBedside/actions/workflows/ci.yml/badge.svg)](https://github.com/ozcanblkn/OpenBedside/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)
![HL7 v2](https://img.shields.io/badge/HL7-v2.5-0a7d8c)
![FHIR R4](https://img.shields.io/badge/FHIR-R4-e8562a)
![RabbitMQ](https://img.shields.io/badge/RabbitMQ-optional-ff6600)
![OpenTelemetry](https://img.shields.io/badge/OpenTelemetry-OTLP-425cc7)

**A whole ICU's device integration, open source and runnable in one command.** Simulated patient monitors, ventilators and infusion pumps speak three different device protocols (binary over TCP, ASCII over UDP, serial with polling). A .NET gateway decodes them, takes the patient list from the hospital system over HL7 ADT, scores NEWS2, raises IEC 60601-1-8 alarms, and publishes everything as HL7 v2, FHIR R4, Prometheus metrics and a live central station with ECG, pleth and ventilator waveforms. Several gateways (one per unit or hospital) feed an **enterprise hub** over RabbitMQ or HTTPS.

No hardware, no real patients, no vendor SDKs.

![15-second walk-through: central station, a deteriorating patient, the ward map and the enterprise hub](docs/demo.gif)

```bash
git clone https://github.com/ozcanblkn/OpenBedside.git
cd OpenBedside
dotnet run --project src/OpenBedside.Gateway     # → http://localhost:5080
```

or `docker compose up` → http://localhost:8080

Within seconds an HIS admits eight patients, and 18 devices connect over real sockets. Some patients stay stable. Others develop **sepsis** (the norepinephrine pump titrates against their blood pressure), **respiratory failure** (lungs stiffen, airway pressure climbs on the ventilator) or **bradycardia**, then recover in a loop, so there is always something to watch.

## Why

Device integration is the least visible part of hospital IT and one of the hardest to learn. Every vendor has its own protocol, the hardware is expensive, documentation is often missing, and the data can't leave the hospital. OpenBedside recreates the whole chain with synthetic patients and fictional, documented protocols. You can study it, test an interface engine against it, or demo how ICU connectivity actually works, in readable C# with 150+ tests, an [architecture document](docs/architecture.md) and [decision records](docs/adr/).

## What's inside

| | |
|---|---|
| **Three device protocols** ([spec](docs/protocol.md)) | **BSP**: binary frames over a TCP stream, CRC-16, resync after corruption. **VNT**: NMEA-style ASCII sentences over UDP, with sequence gaps tracked as lost datagrams. **IPX**: an RS-485 serial bus behind a serial device server; the gateway is the master, scans the bus and polls each pump. All three can be corrupted on purpose (`SimulatorCorruptionRate`) to exercise the recovery paths. |
| **Patient association via ADT** | An HIS simulator admits, discharges and updates patients over **HL7 ADT/MLLP** (A01/A02/A03/A08), and every message is ACKed `AA`/`AE`/`AR`. Devices know their bed, never the patient. Data from an empty bed is held back, never guessed. |
| **Physiology that responds** | Patient model with mean-reverting noise and intermittent NIBP. The ventilator is volume control on a single-compartment lung (`Paw = PEEP + V/C + R·Flow`), with a pressure–volume loop. The pumps do dose → rate conversion, near-end, KVO and occlusion, and **vasopressor titration to a MAP target**, fed back into the patient. The synthetic ECG, pleth and respiration share one beat clock. |
| **Clinical logic** | **NEWS2** (RCP 2017), boundary-tested for every band. **Alarm engine** with IEC 60601-1-8 priorities, alarm-condition delays against nuisance alarms, escalation from medium to high, acknowledgement, technical alarms (device offline, circuit disconnect, occlusion, battery) and audio patterns. |
| **HL7 v2** | ORU^R01 (IHE PCD-01 style) combining monitor, ventilator and pump observations with the device in OBX-18, IEEE 11073 MDC codes and UCUM units. ORU^R40 for every alarm raise and clear (PCD-04 style). Optional MLLP forwarding to an interface engine or EMR. Every message opens in [hl7lens](https://github.com/ozcanblkn/hl7lens) with one click. |
| **FHIR R4** | `Patient` (from ADT), `Device` (one per monitor, ventilator and pump rack), vital-signs `Observation`s coded with LOINC and MDC, blood pressure as a panel, NEWS2, and **history** from the trend store (`Observation?code=8867-4`). |
| **Arrhythmia analysis** | The gateway reads the raw ECG itself, separately from the monitor's numbers. QRS detection follows **Pan & Tompkins**: derivative, squaring, a 150 ms integration window, adaptive signal and noise thresholds, a 200 ms refractory period and searchback for missed beats. Each beat is correlated against the patient's own learned template and labelled normal (N) or ventricular (V). The analysis detects **PVCs** (per minute), **V-tach runs** (≥ 3 V beats above 100/min), **atrial fibrillation** (irregular RR between normal beats) and **asystole** (no QRS for 4 s). Each finding raises its own alarm, and strips show N/V labels with RR intervals. The bed view adds a **Poincaré plot** and an RR tachogram. On the synthetic ECG, sensitivity and positive predictivity are ≥ 99 %. |
| **Alarm strips (full disclosure)** | The gateway keeps the last 60 s of every waveform per bed. Each physiological alarm automatically cuts a strip from **10 s before to 5 s after** the event, which is how a clinician tells a real arrhythmia from a motion artefact. It is drawn on ECG paper (25 mm/s, 10 mm/mV, 1 mV calibration pulse) and can be printed. A *Record strip* button cuts one on demand. |
| **Per-patient alarm limits** | Limits are adjustable per patient and validated server-side: a limit sets medium priority, a fixed step beyond it sets high. They reset on admission and discharge, and every change is audited. Tailored limits are one of the most effective measures against alarm fatigue. |
| **Flowsheet with nurse validation** | The PDMS workflow. Device data is condensed into chart columns (hourly in an ICU, 1 minute in the demo) using the median, so an isolated spike is excluded and flagged as a probable artefact. IV intake is summed from the pumps, ignoring bag changes. Raw device data goes to the EMR as OBX-11 `R` (unverified). When a nurse validates a column, it goes out once more as OBX-11 `F`, with the nurse in OBX-16. |
| **SBAR handover** | A shift-handover report per bed or for the whole unit, built from live data, ADT and the alarm log. **S**: NEWS2 and active alarms. **B**: ventilator settings, infusions and custom limits. **A**: min, median and max over the last hour, IV intake and alarm burden. **R**: rule-based prompts, for example "MAP below target on norepinephrine", "Pplat > 30 cmH₂O", "pump near end" or "NEWS2 rose by 5 in an hour". Printable. |
| **Guaranteed HL7 delivery** | Outbound HL7 is **store-and-forward**, the way an interface engine does it. It uses one persistent MLLP connection and **FIFO with head-of-line blocking**, so the EMR never sees observations out of order. Failed sends retry with exponential back-off (1 s → 30 s). Application rejects (`AE`/`AR`) go to a **dead-letter queue**, where someone can resend or discard them. The queue is **persisted to disk** with atomic writes, so a gateway restart loses nothing. A built-in **simulated EMR** can be switched at run time to *down*, *slow*, *rejects all* or *flaky*: break it, then watch the backlog drain. Queue depth is exported to Prometheus. |
| **Role-based access** | Viewing is open; actions need a signed-in role. A **nurse** acknowledges alarms and validates the chart. A **physician** can also change alarm limits. A **clinical engineer** operates the interfaces. This is enforced on the server with cookie authentication (HttpOnly, SameSite=Strict) and ASP.NET Core authorization policies. The API answers 401 or 403, and the UI turns those into a sign-in prompt. The demo uses personas; swap them for OIDC or LDAP and the policies stay the same. |
| **Audit trail** | Who signed in, acknowledged which alarm, changed which limit, validated which column, recorded which strip or resent which HL7 message, and when. |
| **Ward map** | The unit as a live **isometric floor plan** in SVG. Rooms tint with NEWS2 risk, and the dome light above each door mirrors the highest active alarm, like the nurse-call lights in a real corridor. A high-priority alarm pulses on the floor, and each room shows only the equipment that is online. A watch list beside it ranks patients by risk and shows the next projected threshold crossing. |
| **Trajectory (early warning)** | For every patient the gateway projects NEWS2, MAP, SpO₂, HR and RR forward from the last 15 minutes. The slope is a robust **Theil–Sen** estimate, so a single artefact can't swing it. The band is a scaled median absolute deviation, and the projection never looks further ahead than twice the available history. The result is a sentence such as "MAP below 65 in ~11 min at the current rate", shown on the tile and in the bed view as a fan chart. It is clearly labelled as extrapolation, not a validated prediction model. |
| **Unit analytics** | The alarm-fatigue numbers an alarm-management committee asks for: alarm load per bed-hour, median and 90th-percentile time to acknowledge, the share of alarms that **cleared by themselves within 10 s**, and the noisiest conditions grouped by condition rather than value. A **NEWS2 heatmap** shows every bed, minute by minute, for the last hour, and rule-based suggestions point to delays or limits worth reviewing. |
| **Design engine** | Themes are generated from a few **OKLCH** parameters (hue, chroma, a lightness ramp, glow, glass dimming): *Night ward*, *Day ward*, *Night shift* (dim and warm for 3 a.m., with optional automatic switching from 23:00 to 07:00) and *High contrast*. One rule holds in all of them: the monitor glass stays dark, as on a bedside screen, and only the paper around it changes. Typography uses one variable family (Saira), with width carrying the hierarchy: condensed numerals and semi-condensed interface text. Comfortable and compact density. |
| **Command palette** | `Ctrl K` or `/` finds any bed by number, patient name or MRN, jumps to any view, switches theme, signs in as a role or sets the simulated EMR's mode. Fuzzy matching ranks word starts first. |
| **Made to be shown** | A **guided tour** walks a first-time visitor from the device byte to the EMR in thirteen steps. **Wall-display mode** (`F`) hides the chrome for the screen above the nurses' station. Trends shade alarm episodes, so cause and effect line up. |
| **Protocol lab** | A built-in wire tap: every frame from every link in hex, coloured by field (sync, header, payload, CRC), with a decoded summary. Next to it, a **protocol analyzer** that reverse-engineers an undocumented binary protocol from a raw capture: sync word, length field and endianness, sequence counter, and checksum algorithm out of 15 CRC/sum variants. A "mystery device" capture is included to crack. |
| **Enterprise hub** | One screen for many hospitals: every site's beds as risk-coloured squares with alarm rings and a heartbeat, a cross-site **"needs eyes now"** list (sickest first, with the concrete alarm or the projected crossing) and a network-wide alarm and admission feed. Sites connect over **RabbitMQ**, or over **HTTPS** with a per-site API key when the hospital firewall only allows outbound web traffic. The hub keeps no database: its view is rebuilt from events, so replicas scale behind a load balancer. |
| **Integration events** | Versioned facts (`VitalsObserved`, `AlarmChanged`, `AdtOccurred`, `SiteHeartbeat`) on a pluggable bus. **In-process** by default (zero dependencies), **RabbitMQ** by configuration: topic exchange, routing key `{site}.{event}`, durable per-subscriber queues (competing consumers or fan-out), dead-lettering, publisher confirms, a bounded outbox so the clinical path never waits for the broker, reconnect with back-off, and W3C trace propagation. |
| **FHIR R4 push** | Scored vitals go to any FHIR R4 server (HAPI, Azure Health Data Services, Google Cloud Healthcare) as **transaction Bundles**: the Patient by conditional update on the MRN, Observations by conditional create, so a redelivered event never creates a duplicate. Vital-signs and BP profiles, LOINC + MDC + UCUM. Throttled to a flowsheet cadence; 5xx retried, validation errors surfaced. |
| **Operations** | Prometheus `/metrics` (devices, HL7, outbound queue, event bus), Kubernetes-style `/health/live` and `/health/ready` (Degraded while buffering, not Unhealthy), **OpenTelemetry** traces, metrics and logs over OTLP (one trace from bedside through RabbitMQ to the hub). The same binary runs as a console app, a **Windows Service** or a **systemd** unit ([deploy/](deploy/)). Multi-arch images on GHCR, CI with a real RabbitMQ. |

![Central station](docs/central-station.png)

![Enterprise hub: three hospitals, every bed as a risk square, the sickest patients across all sites and a network alarm feed](docs/enterprise-hub.png)

![Ward map: live isometric floor plan with alarm dome lights and a risk-ranked watch list](docs/ward-map.png)

![Unit analytics: alarm fatigue and a NEWS2 heatmap of the whole unit](docs/analytics.png)

![Day ward theme: light paper, dark monitor glass](docs/theme-day.png)

![Command palette: find a bed by name, number or MRN](docs/command-palette.png)

![Bed view: monitor, ventilator with P–V loop, flowsheet with validation, alarm limits, infusions, strips](docs/bed-details.png)

![Outbound interface during a simulated EMR outage: 39 messages queued and retrying with back-off, none lost](docs/outbound-queue.png)

![Role-based sign-in](docs/sign-in.png)

![Alarm strip on ECG paper, cut automatically around a tachycardia alarm](docs/alarm-strip.png)

![SBAR shift handover generated from live data](docs/handover.png)

![Protocol lab: live wire tap and the analyzer cracking an undocumented protocol](docs/protocol-lab.png)

## Architecture

Full write-up with C4 and sequence diagrams, scaling, failure modes and security: **[docs/architecture.md](docs/architecture.md)**. Why it is built this way: **[docs/adr](docs/adr/)**.

```mermaid
flowchart LR
  subgraph A["Hospital A"]
    GA["Gateway"]
  end
  subgraph B["Hospital B"]
    GB["Gateway"]
  end
  subgraph C["Hospital C · strict firewall"]
    GC["Gateway"]
  end
  MQ{{"RabbitMQ<br/>openbedside.events"}}
  HUB["Hub replicas<br/>enterprise view"]
  FH[("FHIR R4 server")]
  EMR[("EMR / interface engine")]
  GA -- AMQP --> MQ
  GB -- AMQP --> MQ
  GC -- "HTTPS + site key" --> HUB
  MQ --> HUB
  GA -- "ORU · MLLP" --> EMR
  GB -- "transaction Bundle" --> FH
```

Inside one gateway:

```mermaid
flowchart LR
  subgraph Sim["Simulated ICU (in-process or standalone)"]
    MON["Patient monitors<br/>BSP · binary"]
    VEN["Ventilators<br/>VNT · ASCII"]
    PMP["Pump racks<br/>IPX · serial bus"]
    HIS["HIS<br/>ADT A01/A02/A03/A08"]
  end
  MON -- "TCP :5600 push" --> L1
  VEN -- "UDP :5601 push" --> L2
  L3 -- "TCP client · poll Q/S" --> PMP
  HIS -- "MLLP :2575" --> L4
  subgraph GW["OpenBedside gateway · ASP.NET Core"]
    L1["DeviceListener<br/>framing · CRC · resync"]
    L2["VentilatorListener<br/>checksum · seq gaps"]
    L3["PumpPoller<br/>bus scan · timeouts"]
    L4["AdtListener<br/>ACK AA/AE/AR"]
    W[("Ward state<br/>bed ↔ patient ↔ devices")]
    P["ObservationPipeline<br/>NEWS2 · trends"]
    A["AlarmService<br/>IEC 60601-1-8"]
    T["ProtocolTap"]
    L1 -- "Channel&lt;T&gt;" --> P
    L2 --> W
    L3 --> W
    L4 --> W
    P --> W
    W --> A
  end
  P -- "ORU^R01" --> EMR["EMR / Mirth<br/>MLLP"]
  A -- "ORU^R40" --> EMR
  GW -- "SignalR" --> UI["Central station"]
  W --> FHIR["FHIR R4"]
  W --> PROM["/metrics"]
```

![Interfaces: live data flow and message log](docs/interfaces.png)

## Interfaces

| | |
|---|---|
| `http://localhost:5080/` | Central station · `#/map` · `#/bed/ICU-03` · `#/alarms` · `#/analytics` · `#/handover` · `#/interfaces` · `#/lab` |
| `tcp/5600` | BSP: patient monitors |
| `udp/5601` | VNT: ventilators |
| `tcp/2575` | HL7 ADT in (MLLP) |
| `GET /api/ward`, `/api/beds/{bed}`, `/api/beds/{bed}/trends` | Dashboard JSON |
| `GET /api/hl7`, `/api/beds/{bed}/hl7` | Message log (with ACKs and hl7lens links) |
| `GET /api/alarms`, `/api/alarms/history`, `POST /api/alarms/{id}/ack` | Alarms |
| `GET/PUT/DELETE /api/beds/{bed}/limits` | Per-patient alarm limits |
| `GET /api/strips`, `/api/strips/{id}`, `/api/alarms/{id}/strip`, `POST /api/beds/{bed}/strip` | Alarm strips (waveform samples included) |
| `GET /api/beds/{bed}/flowsheet`, `POST …/flowsheet/{start}/validate` | Flowsheet and validation (sends ORU^R01 with OBX-11 = F) |
| `GET /api/handover`, `/api/beds/{bed}/handover` | SBAR handover |
| `GET /api/audit` | Audit trail |
| `GET /api/beds/{bed}/beats` | Detected beats (N/V) with RR intervals |
| `GET /api/beds/{bed}/forecast` | Trajectory projections and the next threshold crossing |
| `GET /api/analytics?minutes=60` | Alarm-fatigue metrics, NEWS2 heatmap, alarm onsets per minute |
| `GET /api/outbound`, `POST /api/outbound/retry`, `POST /api/outbound/dead/{id}/resend`, `DELETE /api/outbound/dead/{id}` | Store-and-forward queue and dead letters |
| `PUT /api/emr/mode/{mode}` | Simulated EMR fault injection: `Online`, `Down`, `Slow`, `Reject`, `Flaky` |
| `GET /api/auth/users`, `/api/auth/me`, `POST /api/auth/login/{id}`, `/api/auth/logout` | Sign-in (demo personas) |
| `GET /api/interfaces` | Link statistics per protocol |
| `GET /api/tap`, `/api/tap/capture?link=BSP`, `POST /api/analyze` | Protocol lab |
| `GET /fhir/metadata`, `/fhir/Patient`, `/fhir/Device`, `/fhir/Observation` | FHIR R4 (read/search) |
| `GET /metrics`, `/health`, `/health/live`, `/health/ready` | Operations: Prometheus, probes with per-dependency detail |
| Hub `GET /api/sites`, `/api/at-risk`, `/api/feed`, `POST /api/ingest/{event-type}` | Enterprise read model and HTTPS ingestion (`X-Api-Key`) |
| `/hubs/monitor` | SignalR: `bed`, `wave`, `vwave`, `vent`, `pumps`, `alarm`, `alarms`, `hl7`, `hl7update`, `strip`, `tap` |

## Configuration

`appsettings.json` → `Gateway`, or environment variables such as `Gateway__MllpHost`:

| Setting | Default | |
|---|---|---|
| `BspPort` / `VentilatorPort` / `AdtPort` | `5600` / `5601` / `2575` | Listening ports |
| `PumpRacks` | `[]` | `{ "Host", "Port", "Bed" }` per serial device server to poll |
| `EmbeddedSimulatorBeds` | `8` | Simulated beds in-process. `0` = real or external devices only |
| `SimulatorCorruptionRate` | `0.002` | Bit flips, line noise, lost datagrams, unanswered polls |
| `ScenarioCycleSeconds` | `300` | One deterioration-and-recovery loop |
| `AdtEventSeconds` | `120` | Mean time between HIS discharges, admissions and updates |
| `Hl7IntervalSeconds` | `10` | ORU^R01 cadence per bed |
| `ChartIntervalSeconds` | `60` | Flowsheet column width (use `3600` for hourly charting) |
| `MllpHost` / `MllpPort` | — / `6661` | Forward ORU^R01 and ORU^R40 to an interface engine |
| `EmbeddedEmrPort` | `6661` | Built-in simulated EMR, used when `MllpHost` is empty. `0` = off |
| `OutboundQueuePath` | `data/outbound-queue.json` | Where undelivered HL7 survives a restart. Empty = memory only |
| `SimulatorSeed` | `0` | Different patients and scenario mix per simulated site |

Integration and delivery (top-level sections):

| Setting | Default | |
|---|---|---|
| `Messaging:Transport` | `InMemory` | `InMemory` or `RabbitMq` |
| `Messaging:Site` / `SiteDisplayName` | `local/icu` / `Demo ICU` | Identity stamped on every event (first routing-key segment) |
| `Messaging:RabbitMq:Url` / `Exchange` | `amqp://guest:guest@localhost:5672/` / `openbedside.events` | Broker and topic exchange |
| `Messaging:RabbitMq:OutboxCapacity` | `50000` | Events buffered while the broker is unreachable |
| `FhirExport:BaseUrl` / `BearerToken` | — | Push vitals to a FHIR R4 server (off when empty) |
| `FhirExport:MinIntervalSeconds` | `60` | One vitals set per bed per interval |
| `HubForwarding:Url` / `ApiKey` | — | Send heartbeats, alarms and ADT to a hub over HTTPS (off when empty) |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | — | Turn on OpenTelemetry export (traces, metrics, logs) |

Run the ICU simulator on another machine against a gateway:

```bash
dotnet run --project src/OpenBedside.Simulator -- --host 10.0.0.5 --beds 12 --corrupt 0.01
```

It prints the pump-rack ports to add under `Gateway:PumpRacks`.

### Several hospitals and the hub

```bash
docker compose -f deploy/enterprise/docker-compose.yml up --build      # 3 hospitals + RabbitMQ + hub → http://localhost:8090
#   add --profile fhir (HAPI FHIR server) and --profile observability (Jaeger) as needed

./deploy/enterprise/run-local.sh                                         # same topology without Docker (HTTPS forwarding)
```

## Tests

```bash
dotnet test     # 150+ tests, ~30 s (RabbitMQ tests run when OPENBEDSIDE_RABBITMQ is set; CI always runs them)
```

- **Protocols:** CRC check values for all 15 catalogue algorithms, framing round-trips, byte-by-byte reassembly, resync, false syncs, VNT and IPX parsing, and noise and truncation handling.
- **Protocol analyzer:** it has to crack the mystery device and a noisy BSP stream.
- **Clinical logic:** every NEWS2 band, alarm delays, escalation, acknowledgement and per-patient limits.
- **Clinical workflows:** the waveform recorder (windowing, history, gaps), flowsheet artefact rejection and IV intake across bag changes, and a validated column becoming an `F` ORU with the observer.
- **Arrhythmia:** sinus rhythm at 45, 75 and 130 bpm; beat-by-beat sensitivity and positive predictivity ≥ 99 % against the generator's own beat log; PVC sensitivity ≥ 90 %; AF, V-tach runs, asystole and the learning phase.
- **Delivery guarantees:** an end-to-end test takes the EMR down and checks that messages queue and none are lost. It brings the EMR back and checks they arrive **in order**. Then it makes the EMR reject messages and resends one from the dead-letter queue.
- **Access control:** reads are open; a nurse gets 403 on alarm limits and a physician gets 200; the audit trail names the physician.
- **Trajectory:** a falling MAP predicts the right crossing time, artefact spikes don't swing the slope, an improving trend is not a warning, short histories limit the horizon, and projections stay within physiological ranges.
- **Analytics:** time to acknowledge, self-clearing alarms, grouping by condition rather than value, and the heatmap taking the worst NEWS2 per minute.
- **ADT:** admit, transfer, update, discharge, rejections and PV1-3 mapping.
- **Simulation models:** pump titration and KVO, ventilator mechanics, vasopressor response.
- **Messaging:** fan-out per subscriber, type filtering, a failing consumer isolated from the others, bounded queues that count drops, wire format and forward compatibility; against a real broker in CI: cross-process delivery, competing consumers, ordering and dead-lettering.
- **FHIR push:** transaction shape (conditional Patient update, conditional Observation create, BP panel, LOINC + MDC), auth and media type, retry on 503 but not on 422.
- **Hub:** cross-site ranking, stale sites, out-of-order heartbeats, duplicate events, and an ingest key that is valid only for its own site.
- **Integration test:** boots the gateway with a simulated three-bed ICU under **5 % corruption** and checks the data that comes out of HL7, MLLP, FHIR, `/metrics`, the analyzer, the integration event stream and the readiness probe.

That integration test found a real bug. A monitor whose first HELLO frame was corrupted stayed invisible forever. Monitors now repeat HELLO.

## Project layout

```
src/OpenBedside.Contracts        Integration events: the versioned API between services
src/OpenBedside.Core             Protocols (BSP, VNT, IPX), analyzer, simulation, NEWS2, alarms, arrhythmia, forecast, HL7
src/OpenBedside.Messaging        IEventBus: in-process and RabbitMQ transports, health check, tracing
src/OpenBedside.ServiceDefaults  OpenTelemetry, health endpoints, security headers
src/OpenBedside.Gateway          Ingestion/ Processing/ Delivery/ State/ Api/ Hosting/ Simulation/ wwwroot/
src/OpenBedside.Hub              Enterprise read model, HTTPS ingest, UI
src/OpenBedside.Simulator        Standalone ICU simulator (CLI)
tests/                           xUnit: unit, protocol, clinical, messaging, FHIR, hub, end-to-end
deploy/                          systemd unit, Windows Service installer, enterprise compose, run-local.sh
docs/                            architecture, ADRs, protocol spec, compliance notes
```

Also: [SECURITY.md](SECURITY.md) · [CONTRIBUTING.md](CONTRIBUTING.md) · [CHANGELOG.md](CHANGELOG.md) · [docs/compliance.md](docs/compliance.md)

## Roadmap

- [ ] Waveforms to FHIR `SampledData` and HL7 (IHE PCD waveform content)
- [ ] IHE PCD-03 (infusion order → pump programming) with the IPX `P` command
- [x] Integration events over RabbitMQ, enterprise hub, FHIR push, OpenTelemetry (1.0)
- [ ] SMART on FHIR sign-in and SMART Backend Services for FHIR push
- [ ] Helm chart
- [ ] Arterial line and EtCO₂ channels
- [ ] Persistent trend store (SQLite / TimescaleDB)

## Related

**[hl7lens](https://github.com/ozcanblkn/hl7lens)**: inspect, validate, diff, anonymize and convert HL7 v2 to FHIR, entirely in the browser. OpenBedside links every message it sends straight into it.

## Disclaimer

OpenBedside is an educational and testing tool. It is **not a medical device**: don't use it for patient care. NEWS2 and the alarm limits are not clinically validated. All patients, identifiers and signals are synthetic. BSP, VNT and IPX are fictional protocols, not derived from any vendor's.

## License

[MIT](LICENSE) © Özcan Balkanlı
