# 0006 — Early warning by robust trend extrapolation, not a trained model

**Status:** Accepted

## Context
Clinicians value "MAP will cross 65 in ~10 minutes at this rate" more than another threshold alarm. A trained
predictive model would need clinical data, validation and regulatory work this project cannot and should not do.

## Decision
- Theil–Sen slope (median of pairwise slopes: tolerant to ~29 % outliers such as artefacts and flushes) over the
  last 15 minutes of 5-second trend points; spread from 1.4826 × MAD.
- Anchor at the median of the last six points, not the regression intercept.
- Horizon = min(30 min, 2 × available history); clamp to physiological ranges; report "stable" when the
  projected change is below noise.
- Present it as extrapolation, labelled as such in the UI, never as a prediction or an alarm.

## Consequences
- \+ Transparent, explainable, unit-tested (including the "4 minutes of data must not project 30 minutes" case).
- − It knows nothing about interventions or physiology; it is a visual cue, not a clinical decision.
