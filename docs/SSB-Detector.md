# SSB detector

## Architecture

The detector separates spectrum preparation, basic edge and shape classification,
optional contextual adjacent-emission classification, candidate NMS/separation,
carrier stabilization, and optional time-frequency classification. Classification
does not change radio RF gain.

## Detection ranges

**Limit detection range to IARU Region 1 SSB range** is off by default. When
enabled, it filters published basic and temporal detections, including panorama
markers and SSB SEEK. Existing out-of-range results disappear immediately; the
full SDR spectrum and waterfall remain visible. The current local segment list
covers HF; detections outside it are excluded. At least half the estimated
emission bandwidth must lie in an included segment. This does not establish
national transmit privileges.

When enabled, narrowband masks are searched and retained only near those
segments, with a margin for the detector's spectral context. Constant-energy
analysis skips emissions that cannot satisfy the same bandwidth-overlap
criterion. Disabling the option restores full-spectrum filtering.

## Detection list OSD

The adjacent detection list is presentation-only. It uses the current accepted
detector results, retains their original values, and does not change classifier,
waterfall markers, diagnostics, or SSB SEEK. It can sort by frequency ascending
or by `SignalToNoiseDb` descending. Optional limiting first selects the strongest
results and only then applies the selected display order. Invalid SNR values rank
as weakest; frequency breaks ties. Signal-strength ordering uses a 1.5 dB
presentation hysteresis to reduce row movement.

The optional IARU Region 1 filter uses locally stored frequency segments. The
source is the official HF band plan PDF, effective 16 October 2020:
[IARU Region 1 HF band plan](https://www.iaru-r1.org/wp-content/uploads/2021/06/hf_r1_bandplan.pdf).
The adjacent **Restrict detections to amateur radio bands (HAM)** option is
enabled by default. It checks each result's final tuning frequency against
locally stored, half-open Region 1 ranges:
135.7–137.8 kHz, 472–479 kHz, 1.810–2.000 MHz, 3.500–3.800 MHz,
5.3515–5.3665 MHz, 7.000–7.200 MHz, 10.100–10.150 MHz, 14.000–14.350 MHz,
18.068–18.168 MHz, 21.000–21.450 MHz, 24.890–24.990 MHz, 28.000–29.700 MHz,
50–54 MHz, 70–70.5 MHz, 144–146 MHz and 430–440 MHz. The application currently
supports tuning below 1 GHz, so higher amateur bands are outside this filter.

The official [IARU Region 1 VHF-and-up band-planning page](https://www.iaru-r1.org/about-us/committees-and-working-groups/vhf-uhf-shf-committee-c5/vhf-up-bandplanning/)
identifies the current Region 1 plans for 50, 70 and 144 MHz and links the UHF
plan; it was updated on 19 September 2026 and references the [VHF Handbook
10.03](https://www.iaru-r1.org/wp-content/uploads/2026/02/VHF_Handbook_V10_03_final.pdf).
The UHF plan page warns that its 432 MHz detail still refers to an older handbook.
The 60 m band-plan source is the [HF plan PDF](https://www.iaru-r1.org/wp-content/uploads/2021/06/hf_r1_bandplan.pdf),
effective 16 October 2020.

These are Region 1 reference envelopes, not guarantees of a national allocation
or permission to transmit. In particular, access to 60 m is nationally
regulated, 4 m availability varies by country, and the 50–54 MHz allocation is
not uniform. The HAM option is independent of the DIGI-segment filter; neither
filter changes detector results, waterfall markers, diagnostics, or SSB SEEK.

The separate DIGI filter uses local segments from the same HF plan. It excludes
explicitly non-SSB segments, then optionally narrow-band digital segments and
digital-preferred segments. An emission is excluded only when excluded segments
cover at least half of its estimated occupied spectrum; overlapping segments
are combined as a union. The interval boundaries refer to emitted spectrum, not
the suppressed carrier. When detector band edges are unavailable, the estimate
uses the carrier, bandwidth (or a 2700 Hz fallback), and USB/LSB direction. This
is an operator convenience filter, not evidence of the signal's modulation.
No band-plan data is downloaded at runtime.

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
