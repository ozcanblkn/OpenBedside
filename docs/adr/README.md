# Architecture decision records

Short records of decisions that shaped OpenBedside: the context, what was decided, and what it costs.
Format: [Michael Nygard's ADR](https://cognitect.com/blog/2011/11/15/documenting-architecture-decisions).

| # | Decision | Status |
|---|---|---|
| [0001](0001-modular-monolith-gateway.md) | One gateway per unit, built as a modular monolith | Accepted |
| [0002](0002-integration-events-and-transports.md) | Integration events over a pluggable bus: SignalR for browsers, RabbitMQ between services | Accepted |
| [0003](0003-hl7-store-and-forward.md) | HL7 delivery is store-and-forward with strict ordering and dead letters | Accepted |
| [0004](0004-fhir-facade-and-push.md) | FHIR R4: a read facade for pull, idempotent transaction Bundles for push | Accepted |
| [0005](0005-in-memory-state.md) | Live state in memory; durability only where loss is unacceptable | Accepted |
| [0006](0006-robust-trend-forecast.md) | Early warning by robust trend extrapolation, not a trained model | Accepted |
