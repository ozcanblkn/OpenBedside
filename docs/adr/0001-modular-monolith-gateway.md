# 0001 — One gateway per unit, built as a modular monolith

**Status:** Accepted

## Context
A gateway terminates long-lived device sessions (TCP monitors, UDP ventilators, polled serial pumps) and an
MLLP feed from the HIS. Its work is latency-sensitive (alarms within a second) and it must keep working when
everything upstream is down. Hospitals deploy per unit, often on a small server or VM inside the unit's network.

Microservices per concern (ingestion, scoring, alarms, delivery) were considered.

## Decision
- One deployable gateway per unit (or hospital), structured internally as layers with one-way dependencies:
  `Ingestion → Processing → State/Delivery → Api`, all depending on a host-free domain library (`OpenBedside.Core`).
- Inside the process, stages are connected by bounded channels and a single-reader pipeline.
- Communication *between* deployables uses integration events (ADR 0002).

## Consequences
- \+ One binary to install as a Windows Service, a systemd unit or a container; no network hops in the alarm path.
- \+ A unit is a failure domain: one gateway failing affects one unit only.
- \+ Layers map directly to services if one ever needs to scale independently (e.g. moving FHIR export out is a
  configuration change, because it already consumes the event bus).
- − Horizontal scaling of a single unit is not possible; it is not needed (hundreds of devices per process) and
  device sessions are sticky anyway. HA is active/passive.
