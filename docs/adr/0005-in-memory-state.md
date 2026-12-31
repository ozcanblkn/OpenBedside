# 0005 — Live state in memory; durability only where loss is unacceptable

**Status:** Accepted

## Context
A gateway's live state (latest vitals, trends for the last hours, active alarms, waveform buffers) changes
several times per second per bed and is rebuilt within seconds from the devices after a restart. The chart of
record lives in the EMR.

## Decision
- Keep live state in memory (bounded ring buffers per bed).
- Persist only what cannot be rebuilt and must not be lost: the outbound HL7 queue (ADR 0003).
- The hub keeps no database: its read model is rebuilt from heartbeats within one interval.

## Consequences
- \+ No database to install, patch, back up or migrate at every hospital; microsecond reads for the UI.
- \+ Restart recovery is fast and predictable.
- − Trend history and the audit log are lost on restart. For production: ship audit events to an append-only
  store (they are already structured), and trends to a time-series database (e.g. TimescaleDB) via a new
  `VitalsObserved` consumer — no change to the gateway's core.
