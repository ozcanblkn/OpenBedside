# 0002 — Integration events over a pluggable bus: SignalR for browsers, RabbitMQ between services

**Status:** Accepted

## Context
Two different "messaging" needs exist and are easy to confuse:

1. **Server → browser**: push live vitals, waveforms and alarms to the central station at ~1 Hz (waveforms faster).
2. **Service → service**: gateways in many hospitals feeding an enterprise hub, a FHIR exporter, analytics — with
   durability, fan-out and independent scaling.

## Decision
- **SignalR** for (1). It is the browser-facing realtime channel of each gateway and nothing else.
- **Integration events** (`OpenBedside.Contracts`) published through `IEventBus` for (2), with two transports:
  - **InMemory** (default): zero dependencies; each subscriber gets its own bounded queue and worker.
  - **RabbitMQ**: durable topic exchange `openbedside.events`, routing key `{site}.{type}`, one durable queue per
    subscriber name, dead-letter queues, publisher confirms, a local bounded outbox so publishing never waits for
    the broker, and W3C trace-context propagation.
- **HTTPS forwarding** to the hub for sites whose firewall only allows outbound web traffic; the hub republishes
  onto its bus so both paths feed the same consumers.

Alternatives considered: Kafka (excellent for replayable high-volume streams, heavy for a hospital edge; our
volume is a few events per bed per minute), Azure Service Bus (fine in the cloud, not on-premises), Redis Streams
(fewer delivery guarantees and tooling than RabbitMQ for this use).

## Consequences
- \+ The clinical path never blocks on a consumer or a broker. Losses under pressure are bounded and *counted*
  (`openbedside_events_dropped_total`), never silent.
- \+ Adding a consumer means a new subscriber name: the gateway does not change.
- \+ Same code runs as a single process (tests, demos) or distributed (compose, Kubernetes) by configuration.
- − At-least-once delivery: consumers must be idempotent (the hub de-duplicates by event id; FHIR export uses
  conditional create).
- − No SignalR backplane today, by design (each browser talks to its unit's gateway). If the UI is ever split
  out and replicated, add the Redis backplane or Azure SignalR Service.
