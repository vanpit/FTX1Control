# SSB research acquisition format

Each acquisition session is a directory named `SSB-Session-yyyyMMdd-HHmmss`.
The session root contains:

- `manifest.json`: schema version, session identifiers, application/build metadata
  and completion state.
- `configuration.jsonl`: ordered acquisition and detector configuration changes.
- `analysis.jsonl.gz` or `analysis.jsonl`: accepted detector analysis records.
- `events.jsonl.gz` or `events.jsonl`: deduplicated automatic events.
- `annotations.jsonl`: independent OK/FALSE/MISSED/MARK operator labels.
- `spectrum/frames.jsonl.gz` or `.jsonl`: original FFT frames.
- `snapshots/`: optional detailed diagnostic snapshots.
- `summary.json`: short session counters and completion summary.

Spectrum JSON lines contain the original received FFT byte array, received UTC
and monotonic timestamps, source timestamp, sequence and stream identifiers,
protocol flags, frequency trust, RX/TX state, center frequency, sample rate,
FFT size, bin count, bin spacing and first-bin frequency. The FFT array is not
requantized. Gzip is lossless and the JSONL layout permits partial recovery.

Event deduplication uses a 100 Hz frequency tolerance and a 10-second repeat
interval. Random spectrum samples are requested approximately every 30-60
seconds and may contain no accepted detections.

The reader can restore original spectrum frames and ordered configuration,
but exact replay of a worker schedule or an older in-memory state is not
guaranteed. Re-running classification with a newer detector requires the
configuration and input frames stored in the session.

For an experimental comparison of continuous narrowband rejection, run
`dotnet run --project Tests\SsbSignalDetectorChecks -- --narrowband-replay <session-directory> USB`
(or `LSB`). The supplied mode is used only when a recorded frame has no mode.
This comparison uses default detector settings and starts with an empty history;
it does not reproduce the original worker schedule or any pre-session state.
Detailed snapshots retain raw frames, masks, and the detector state needed for
the existing `--replay-snapshot` check.
