## What and why

<!-- One or two sentences. Link the issue if there is one. -->

## How it was tested

- [ ] `dotnet test -c Release` passes
- [ ] Tried it in the running app (describe what you clicked or sent)
- [ ] Broker tests (`OPENBEDSIDE_RABBITMQ=...`), if messaging changed

## Checklist

- [ ] No real patient data, device captures or vendor protocol details
- [ ] Integration event contracts stay backward compatible, or `SchemaVersion` is bumped
- [ ] Docs, ADR or CHANGELOG updated where behaviour changed
