# Contributing

Thanks for your interest. Issues and pull requests are welcome.

## Ground rules
- **Synthetic data only.** Never add real patient data, real device captures or vendor-proprietary protocol
  material. The device protocols in this repository are fictional by design (see `docs/protocol.md`).
- **Not a medical device.** Do not describe features as diagnostic or as validated clinical decision support.

## Getting started
```bash
dotnet test                                   # ~150 tests, no external services needed
dotnet run --project src/OpenBedside.Gateway  # http://localhost:5080
```
RabbitMQ tests run when `OPENBEDSIDE_RABBITMQ=amqp://guest:guest@localhost:5672/` points at a broker
(`docker run -p 5672:5672 rabbitmq:4`). CI always runs them.

## Pull requests
- One concern per PR, with tests. Clinical logic (scores, alarms, forecasts) needs tests with explicit values.
- Keep `OpenBedside.Core` free of host dependencies; adapters belong in the gateway's layer folders.
- Integration events in `OpenBedside.Contracts` only gain fields; a breaking change is a new event type.
- Significant design changes get an ADR in `docs/adr`.
- The build treats warnings as errors.
