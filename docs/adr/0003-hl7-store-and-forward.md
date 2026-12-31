# 0003 — HL7 delivery is store-and-forward with strict ordering and dead letters

**Status:** Accepted

## Context
EMRs and interface engines go down for maintenance, slow down under load and sometimes reject messages.
Clinical results must not be lost, must not arrive out of order (a later value overtaking an earlier one
corrupts the flowsheet), and one bad message must not stop the rest.

## Decision
- Every outbound ORU (R01 vitals, R40 alarms) enters a FIFO queue. Only the head is in flight; the next message
  is sent only after an MLLP ACK (`AA`/`CA`).
- Transport errors and timeouts: retry the head with exponential backoff (head-of-line blocking keeps order).
- Application rejects (`AE`/`AR`): move that message to a dead-letter list and continue; resend or discard from
  the UI, audited, by the clinical-engineer role.
- The queue is persisted atomically (write-temp-then-rename) so a restart loses nothing.

## Consequences
- \+ Exactly-in-order, at-least-once delivery that survives outages and restarts — verified by an integration test
  that takes the simulated EMR down, back up, and into reject mode.
- \+ Operators see depth, age of the oldest message, retries and dead letters; readiness turns Degraded at 200.
- − A long outage delays everything behind the head; this is the intended trade-off (order over throughput).
