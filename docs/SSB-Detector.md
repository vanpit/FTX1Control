# SSB detector

## Architecture

The detector separates spectrum preparation, basic edge and shape classification,
optional contextual adjacent-emission classification, candidate NMS/separation,
carrier stabilization, and optional time-frequency classification. Classification
does not change radio RF gain.

## Classification parameters

- **Sensitivity** relaxes edge, signal-to-noise, asymmetry, leakage and match
  thresholds. It does not multiply receiver gain.
- **Spectrum history** stabilizes the aggregate but slows recovery from speech gaps.
- **Median/P70/P75/P80/P90** use spectrum-level distributions; mean linear power
  represents average energy and is more impulse-sensitive.
- **Nominal minimum/maximum bandwidth** bound the width pattern tested for an edge.
  They differ from the actual occupied energy region.
- **Edge prominence, asymmetry and leakage** evaluate onset contrast, USB/LSB
  shape and energy outside the main passband.
- **Adjacent-emission detection** is contextual and is not a threshold relaxation.
- **Experimental sensitivity** computes
  `EffectiveLevelScore = LevelScore ^ LevelExponent`; its saved values are inactive
  while disabled.
- **Suppression/separation** eliminate duplicate correctly classified candidates
  in NMS; it is distinct from classifier rejection.
- **Tracking and hold** distinguish new detections, track updates, hold, directional
  stabilization and edge relocation.

## Classification presets

The sensitivity preset applies only detection sensitivity, edge prominence,
asymmetry, leakage tolerance and experimental sensitivity values. It does not
change spectrum history, FFT aggregation, bandwidth, contextual detection, NMS,
tracking, carrier offset, raster or time-frequency settings.

- Selective: 25 sensitivity, 4 dB edge, 3 dB asymmetry, 45% leakage.
- Balanced: 50, 3 dB, 2 dB, 60%; this matches the project defaults.
- High sensitivity: 80, 2.5 dB, 1.5 dB, 70%.
- Weak signals (DX): 100, 2 dB, 1.5 dB, 75%, experimental level exponent 0.75
  and match floor 0.15.

Presets are recognized from values and do not require a saved preset name.
Unmatched values show Custom.

## Time-frequency presets

The temporal preset changes only temporal history, window, overlap, sampling,
aggregation, resolution, frequency grouping and confirmation thresholds. It
does not change the temporal mode (Disabled, Diagnostics-only or Additional
detections). It also does not change basic classification parameters or
diagnostic layers. The temporal module still shares basic classification and
general sensitivity, so presets are independent but not algorithmically
isolated.

## Diagnostic layers

Spectrum, shape, level and match, contextual, selection, tracking and temporal
layers remain independently selectable. A preset only changes `SsbDiagnosticLayers`;
it never changes `SsbDetectorOptions`, worker options or history.

Base plot selection is separate from overlays. dBFS curves show physical levels,
dB values show differences or contrast, normalized curves show heuristic scores,
leakage is a multiplier (1 means no penalty), and confirmations are counts.
Missing module data are not rendered as zero.

## Troubleshooting scenarios

- **Weak emission missed:** enable `EdgeScore`, `OnsetScore`, `OccupiedScore`,
  `LevelScore`, `EffectiveLevelScore`, `BaselineMatchScore` and `MatchScore`.
  Observe edge prominence, level and match thresholds.
- **Incorrect carrier frequency:** enable `Tracks`, `StabilizationBlocked`,
  `Regions` and `EdgeScore`; inspect carrier offset, raster and track recovery.
- **Adjacent emissions merged:** enable contextual layers and `Regions`.
  Inspect local noise, energy regions and separation.
- **Multiple candidates:** enable `BeforeSelection`, `ClassificationRejected`,
  `NmsRejected` and `Accepted`; distinguish classifier rejection from NMS.
- **Detection drifts:** enable tracks and stabilization layers; inspect hold and
  directional strength. The implementation's strength-zero behavior is preserved.
- **Broadband temporal false candidate:** use temporal diagnostics only and
  inspect `TemporalScore`, confidence and frequency stability. Broadband
  interference is a known limitation.
- **Temporal worker falls behind:** inspect queue fill, wait and analysis times,
  skipped windows and stale results. Lower resolution or sample rate only by
  operator tuning; no collection frequency is changed here.
