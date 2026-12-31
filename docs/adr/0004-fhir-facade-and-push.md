# 0004 — FHIR R4: a read facade for pull, idempotent transaction Bundles for push

**Status:** Accepted

## Context
HL7 v2 still carries most device feeds inside hospitals, but most new integrations (US, UK, EU, Middle East) expect
FHIR R4: apps pull through a FHIR API, and device data is pushed into an EHR's FHIR endpoint.

## Decision
- **Pull**: a read-only FHIR R4 facade over live state — `CapabilityStatement`, `Patient`, `Device`,
  `Observation` (vital-signs profile, LOINC + IEEE 11073 MDC codings, UCUM units, blood pressure as one panel
  with components), and trend history by code.
- **Push**: `FhirExporter` consumes `VitalsObserved` and POSTs one `transaction` Bundle per vitals set:
  - `Patient` by conditional update on the MRN identifier — matches the EHR's record instead of creating one;
  - `Observation`s by conditional create (`ifNoneExist`) on an event-derived identifier — redelivery-safe;
  - throttled to one set per bed per minute (a flowsheet cadence, not a firehose);
  - 5xx/408/429 retried with backoff; other 4xx surfaced, not retried.

## Consequences
- \+ Works with HAPI FHIR, Azure Health Data Services, Google Cloud Healthcare API and other R4 servers.
- \+ Because the exporter is an event consumer, it can run in the gateway or as a separate scaled service.
- − Authentication is a static bearer token here; production needs SMART Backend Services.
- − NEWS2 uses a local code system (`urn:openbedside:score`) until mapped to a terminology the receiving
  organisation accepts.
