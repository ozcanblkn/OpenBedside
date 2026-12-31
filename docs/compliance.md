# Regulatory and privacy notes

OpenBedside is **not a medical device** and makes **no compliance claim**. This page shows how the design
would map onto the frameworks a real product in this space must satisfy — useful for reviewers who want to
see that the engineering anticipates them.

| Framework | What it asks | Where the design already helps | What a product would still need |
|---|---|---|---|
| **IEC 62304** (medical device software life cycle) | Documented architecture, risk-driven development, traceable verification | Layered architecture with documented interfaces (`docs/architecture.md`), ADRs, ~150 automated tests in CI | Software development plan, safety classification, requirements traceability, SOUP list, formal V&V |
| **ISO 14971** (risk management) | Identify hazards, control and verify risks | Failure-mode table, store-and-forward HL7, technical alarms for offline devices, never charting unassociated data | Hazard analysis, risk/benefit file, post-market surveillance |
| **IEC 60601-1-8** (alarm systems) | Priorities, colours, escalation | High/medium/low priorities and colours, acknowledgement, alarm delays, alarm-fatigue analytics | Usability engineering (IEC 62366), audible patterns, distributed alarm system verification |
| **IEC 80001-1** (networks with medical devices) | Risk management for medical IT networks | Device-network isolation assumed, offline detection, bounded queues | Responsibility agreements with the hospital |
| **EU MDR / FDA** | Classification, clinical evaluation, QMS (ISO 13485) | — | All of it: a decision-support or alarm-forwarding product is typically Class IIa/IIb (EU) |
| **GDPR / KVKK / HIPAA** | Lawful processing, minimisation, access control, audit | Role-based access, audit of every change, events carry minimal data, synthetic data only | DPIA, encryption at rest, retention, subject rights, BAAs/DPAs |
| **IHE PCD** (Patient Care Device profiles) | DEC (ORU^R01), ACM (ORU^R40) | ORU^R01 with MDC codes and device ids in OBX-18; ORU^R40 alarm messages | Conformance testing at an IHE Connectathon |
