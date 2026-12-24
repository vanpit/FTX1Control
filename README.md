# FTX-1 CAT Control

[Polski](README.pl.md)

FTX-1 CAT Control is a desktop control panel for the Yaesu FTX-1 transceiver.
It uses a serial CAT connection to display radio status and provide convenient
access to frequently used controls.

The project is designed to work together with the FPGA HDMI display,
BlackPillEncoder, and Stream Deck plugin projects. The vast majority of its
functions are accessible through these extensions, complementing the desktop
control panel.

The application supports spectrum data from SDRUno FTX1SpectrumBridge or
SDRconnect Headless. Radio control can also work alongside SDRuno via OmniRig.

> **Work in progress:** This project is under active development. Features and
> behavior may change.

## Windows startup

In **Settings → General**, enable **Start automatically with Windows** to start this
executable when the current user signs in. It is off by default and stored
in the current user's Windows Run registry key. If you move the executable,
turn the option off and on again from its new location.
The checkbox reflects the Run entry, not a separate Windows Startup apps
disablement; re-enable the entry in Windows if it was disabled there.

## OmniRig Server

The experimental OmniRig server is intended only for controlled manual
acceptance testing with a real FTX-1 and unmodified SDRuno. It is not
production-ready or fully compatible. Registration is a per-user HKCU
override with a rollback snapshot; no automated test changed the original
OmniRig registration. Close the original OmniRig server before enabling this
server, and close all OmniRig clients before restoring the previous
registration.

The audited OmniRig reference reports product version 1.0.0.0 and file
version 1.20.0.285:
ProgID `OmniRig.OmniRigX`, CLSID
`{0839E8C6-ED30-4950-8087-966F970F0CAE}`, and LIBID
`{4FE359C5-A58F-459D-BE95-CA559FB4F270}`. The public DISPIDs and parameter masks
are documented in `OMNIRIG_COMPATIBILITY.md`.

### First manual acceptance

Use the Release build at
`bin\feature-omnirig-server\Release\FTX1Control.exe`.

1. Connect the FTX-1 to FTX1Control and verify the radio is in confirmed RX.
   Close SDRuno and the original OmniRig server/client processes.
2. In **Settings → OmniRig Server**, enable the server. FTX1Control creates
   the per-user COM registration and starts its host against the existing
   radio session. Keep arbitration disabled in **Settings → Arbitration** for
   this first pass.
3. Start SDRuno with its normal OmniRig client configuration and select
   **Rig1**. Confirm that frequency and mode changes made in FTX1Control reach
   SDRuno, then make a low-risk frequency/mode change in SDRuno and confirm
   it is reflected by the radio and FTX1Control. No COM read should create
   extra CAT polling.
4. With the radio and station safely configured, test CAT PTT manually using a
   brief TX request and release. Confirm TX/RX only after radio state changes.
   Set the watchdog to 10 seconds for this test and verify it requests release
   if the client does not. Do not rely on the watchdog as a substitute for
   normal RX confirmation.
5. To test automatic COM activation, close FTX1Control while leaving the
   server enabled, then reconnect SDRuno to Rig1. The COM `-Embedding`
   activation should start FTX1Control and reuse its single-instance/radio
   session. Confirm the host status and CAT/AI synchronization.
6. To shut down safely, close SDRuno and all other OmniRig clients, wait for
   confirmed RX, then disable the server in settings. This revokes the host
   and restores the previous per-user registration. Only after that should
   the original OmniRig server be started again.
7. If the GUI cannot be opened, close all FTX1Control server processes and run
   `bin\feature-omnirig-server\Release\FTX1Control.exe --omnirig-restore` from
   PowerShell. Recovery refuses to run while another process using the
   registered server executable is still active; it restores only the saved
   per-user state and never writes HKLM.

Automated registration and PTT tests used randomized registry identities and
simulated CAT only. The operator subsequently confirmed registration and
bidirectional frequency updates with SDRuno and the physical FTX-1, but found
the feedback loop described below. PTT and corrected tuning behavior still
require manual acceptance; this is not a claim of production readiness.

After the first operator hardware test, the server suppresses exact confirmed
frequency/mode/routing read-back writes and shared pending duplicates even in
Compatibility mode with enhanced arbitration disabled. For the retest, turn
the physical tuning knob as well as tuning from SDRuno and verify that CAT
traffic settles when tuning stops. Diagnostics separately mark COM requests,
CAT/AI confirmations, COM events and suppressed duplicates. Delayed clients
that submit an old, different value as a new command remain indistinguishable
from intentional retuning; see the investigation in `OMNIRIG_COMPATIBILITY.md`.

### Shared radio-control arbitration

Radio-command arbitration and frequency reservations are managed by one
protocol-neutral application service. OmniRig is currently its only client;
Hamlib, Local API and GUI control are not participants. Arbitration settings
are stored separately in `%LOCALAPPDATA%\FTX1Control\arbitration.json`. On the
first launch after upgrading, the previous arbitration values are copied from
the OmniRig settings file only if the independent file does not exist. Later
changes are kept in the independent file and are not overwritten by migration.
Client diagnostics identify both the protocol and the individual client.

## SSB research acquisition

The settings section **Data acquisition** provides a separate, long-running SSB
research recorder. It saves original FFT frames, analysis logs, automatic
events, operator annotations and session manifests in a user-selected folder.
The optional acquisition OSD stays to the left of tuning OSD and does not
replace the existing detection list or manual 15-second spectrum recorder.
It is hidden when SDR data is unavailable and returns when reception resumes;
this does not stop an active recording.
The acquisition format and replay limitations are documented in
`docs/SSB-Acquisition.md`.

## Temporary SDR diagnostics

To investigate RF timing, start the application from PowerShell with
`FTX1_SDR_DIAGNOSTICS` set to a writable, new directory. With SDR integration
enabled, the first RF bitmap drawn produces `frame.ftxs`, `history-spectrum.bin`
and `snapshot.json`; `timing.log` is updated once per second, including when
rendering stalls. Tune the radio before opening the tuning OSD to capture the
desired frequency. The files contain received spectrum and frequency data.

The displayed sequence denotes the frame passed to `DrawImage`, not physical
screen presentation. Plugin `TimestampUs` is an estimate based on wall-clock
callback time and the FFT window, not a packet-send timestamp; it is not
directly comparable with Stopwatch ticks. Unset the variable to disable this
temporary diagnostic on the next launch.

Waterfall rasterization and bitmap uploads run on two independent, persistent
CPU workers (band panorama and tuning OSD). Each has one pending request and one
completed presentation slot: newer presentations replace older ones, while
committed history rows are retained for temporal smoothing. Bitmap ownership
is transferred to UI and recycled only after replacement. Spectrum resampling
and normalization also run on the panorama worker; UI constructs one
thread-affine Avalonia geometry and draws the cached images and overlays.
Mouse/VFO/marker-only changes reuse the raster. The Windows low-level mouse
hook has its own message-loop thread, immutable hit-test snapshots and
coalesced hover notifications; it never waits for UI.

The same `timing.log` now includes each worker's `RasterMs`, `BitmapCopyMs`,
`AllocatedBytes` (managed worker allocations), `PresentationDelayMs` and
`UiPresentMs`, plus panorama/tuning `UiDrawMs`, `MouseUiDelayMs` and the
per-second maximum `MouseHookMaxMs`. These are software-stage timings, not
physical cursor/display latency; diagnostic logging itself adds overhead.
For a 7680 x 2160 display, test the actual DPI setting (the upper panorama
occupies half the working-area width). Compare identical SDR source, history,
settings and window geometry, both with and without moving over SSB/RX2
markers. Real input latency and live SDR load require a desktop session and
radio/SDR data. The targeted `--waterfall-rendering-only` checks provide
explicitly synthetic 3840/7680-pixel CPU measurements, not hardware results.

The `OSD[...]` section aggregates panorama, RF waterfall and audio statistics
once per second. It reports invalidations, `Render` calls, raster requests and
completions, published frames, skipped and merged updates, and average,
P95, P99 and maximum software timings. Percentiles use at most the last 512
samples per interval. `BitmapCopy` includes bitmap acquisition and locking;
`BitmapLock` is also reported separately. Published means handed to the
control, not displayed by DWM or the GPU. `Render` measures CPU-side drawing
commands, not GPU execution or physical presentation.

Waterfalls use the original rendering path: the panorama submits raster work
from `Render`, while the RF waterfall submits each updated SDRconnect history
snapshot immediately and uses its existing timer for other sources. Completed frames are dispatched
without a shared presentation FPS limit. To isolate the effect of presentation, set
`FTX1_OSD_FREEZE` before launch to `All`,
`Panorama`, `Rf` or `Audio`. Unset it for normal operation. While frozen,
processing continues and only the latest presentation is retained. The
internal `OsdPresentationFreeze.SetFreeze` method also allows changing
the mode during a diagnostic session; resuming presents the latest state.
The environment variable itself is read at startup.

## SSB detector settings and diagnostics

The SDR settings page now separates SSB tuning into **Classification**,
**Diagnostics**, and **Capture and Analysis** tabs. The classification tab keeps
general, spectrum preparation, basic edge and shape, adjacent-emission,
experimental sensitivity, selection, tracking, time-frequency and tuning controls
in independently expandable sections. Algorithms and serialized setting keys are
unchanged.

The diagnostics tab exposes every existing diagnostic layer. Presets only change
layer visibility; they do not alter detector parameters or reset history. The
native passive tooltip window remains in use and its groups are limited to
available candidate measurements.

Separate sensitivity and time-frequency preset selectors provide named starting
points. They are recognized from the current values; unmatched values show
Custom and no preset application occurs automatically at startup.

The capture tab contains RF spectrum recording, diagnostic freeze/resume and
snapshot export. See [docs/SSB-Detector.md](docs/SSB-Detector.md) for module,
metric and troubleshooting details.

## Screenshot

![FTX-1 CAT Control panel](screenshots/ftx1-control-20261203.png)

## Features

- When configured to start in the system tray, the main window stays hidden
  until requested, while background services continue to initialize.
- The system tray menu provides “Power off FTX-1”: the application stays open
  and waits for reconnection. Automatic retries follow the auto-connect setting.
- The “TUNER OFF” alert for a confirmed SPA-1 initially reads `AC;` and antenna
  settings `EX030701/02/04`, then uses Auto Information without polling. Tuning and
  ATAS states are not treated as tuner OFF. An antenna or tuner-type change
  triggers one `AC;` read rather than reusing the previous context. LCD, TRX and OSD channels and LCD
  priority are configurable; all channels and high priority are enabled by default.

- Connect to the radio over a detected Silicon Labs serial port, with selectable
  baud rate and a live CAT status log. File logging is optional; a new log file
  is created only when the first CAT frame is recorded, when write permissions
  are also checked. CAT operations are serialized; after a query timeout, an ID
  synchronization query precedes the next query or state-changing command.
  An open CAT port is not treated as a ready radio: initialization waits for
  FTX-1 identification and nonzero MAIN and SUB frequencies, retrying at
  intervals without closing a responsive port. The wait can be cancelled.
  An invalid initial SPA-1 power response is not interpreted as watts; the
  application makes up to three subsequent attempts and clears its power-read
  error when valid power data arrives. In particular, `PC19.6;` is not a
  `PC2` SPA-1 reading; the [Hamlib FTX-1 implementation](https://github.com/Hamlib/Hamlib/blob/f7a5c8783f6048ab698cf0daf797538cda42ec43/rigs/yaesu/ftx1/ftx1_audio.c)
  identifies `PC1` as the field-head format.
  Frequency writes use a matching Auto Information confirmation when available;
  otherwise a delayed frequency query verifies the result. Confirmed duplicate
  frequency requests are suppressed only while the cached state remains valid.
  OmniRig also suppresses echoes of its last published value while a newer
  frequency write awaits confirmation.
  After
  enabling Auto Information, initialization waits at least 5 ms before the
  first query: physical FTX-1 testing showed that immediately following commands
  can otherwise be lost on both serial ports. During
  TX, ALC, PO and SWR are read in RM4/RM5/RM6 order every 500 ms after each
  completed polling cycle; unsolicited readings for these meters are ignored.
  A single query timeout does not disconnect the radio: after three consecutive
  timeouts, a diagnostic ID query is attempted, and disconnection requires a
  closed port or repeated timeouts with five seconds of CAT silence. The CAT
  operation queue is capped at 64 waiters; excess requests fail explicitly.
  Click a red status error to dismiss it.
- CAT diagnostics use a bounded, asynchronous writer independent of the CAT
  status panel. The latest 60 seconds are also retained in a bounded in-memory
  buffer, and communication failures automatically create incident reports
  with recovery activity. Continuous JSONL logs are enabled only when a folder
  is selected in Settings; they rotate at 20 MB, with a 200 MB total diagnostic
  storage budget. Incident reports are saved under `Incidents` in the selected
  folder, or under `%LOCALAPPDATA%\FTX1Control\Logs\Incidents` when no selected
  folder is available. JSONL entries omit null fields; the selected log folder
  is stored in session metadata rather than repeated on every event.
- Temporary meter diagnostics can be enabled before starting the application
  by setting `FTX1_CAT_METER_DIAGNOSTICS=1`. With a CAT log folder selected,
  the JSONL log includes timestamped frames, unmodified serial text chunks
  (`meter.rx_chunk`) and other `meter.*` events recording RX/TX state, parsing
  results, reasons for ignored frames, and values applied to the model. The
  extra meter events are disabled without that variable.
  Diagnostics do not send CAT requests.
- Monitor the MAIN and SUB VFO frequencies, modes, receive signal strength,
  and transmit/receive status.
- While connected, click either VFO frequency to enter nine digits in MHz; Enter
  fills remaining positions with zeros, while Escape or X cancels the change.
  The application reads the frequency back and reports a mismatch or CAT error.
  Frequency changes wait for confirmation; at most one latest change is queued.
  A mismatch or CAT error discards the queued change.
- A Universal Rotary Controller built with an STM32 Black Pill and a
  C38S6G5-600B-G24N rotary encoder (or a compatible encoder) tunes the current
  TRX VFO. The controller must identify as VID `1209`, PID `0002` and use its
  CUSTOM profile. Tuning defaults to 500 Hz per scaled encoder step. Hold Alt for
  3,000 Hz, Ctrl for 100 Hz, or Ctrl+Alt for 10 Hz. Shift+Ctrl adjusts SUB volume and
  Shift+Alt adjusts MAIN volume by 5 units per scaled step (range 0–255).
  In settings, click a modifier field, hold the desired combination of Shift,
  Ctrl, Alt and/or Windows, and click Assign. Each assigned function needs a
  different, nonempty combination; Clear leaves that function unassigned.
  Normal tuning always uses no modifier.
  Unassigned combinations and combinations with any additional non-modifier key
  do not tune or adjust volume.
  All four frequency steps can be
  configured from 1 to 100,000 Hz in the settings and are applied when saved.
  Turning the encoder aligns an off-grid frequency to the next multiple of the
  current step in the direction of rotation; this alignment counts as the first step.
  Changing the step or tuning function alone does not change the frequency. On Windows
  this also works when the application is not focused and does not intercept
  keyboard input. Connect or reconnect it at any time
  and use its CUSTOM profile. Settings provide a basic encoder divider and a tuning
  encoder divider (1–1,000, default 100). Normal, fast, slow and fine tuning, NOTCH
  and CONTOUR use the tuning divider; all other encoder functions use the basic
  divider, including WIDTH and SHIFT. This also applies to temporary encoder
  assignments. The application scales raw counts once using the active function's
  divider without changing the device configuration. Changes apply immediately;
  changing the tuning divider also affects NOTCH and CONTOUR. Optional idle
  centering (enabled by default, 500 ms; configurable from 100 to 2,000 ms)
  discards an unfinished step after inactivity without changing any radio value.
  With centering enabled, isolated movements separated by longer than the timeout
  cannot accumulate into a step.
  The centered footer shows `ENCODER:` and the current function while the encoder is
  ready in its CUSTOM profile, updating as modifier keys change.
  On Windows, encoder turns show the active function in a non-interactive,
  topmost overlay above the primary monitor's taskbar for two seconds. Modifier
  changes update the function name while the overlay is visible, without
  restarting its timeout. The overlay includes temporary assignments from the
  local API and can be disabled in Settings; it does not issue CAT requests.
  Direction is applied by the firmware. The application reads CUSTOM acceleration
  settings when connecting and applies the configured factor at 600 RPM using
  each report's speed. Since a report can combine multiple firmware samples,
  acceleration near the threshold may differ from firmware's per-sample behavior;
  reconnect after changing device acceleration settings. MEDIA is unaffected.
  Tuning is blocked during transmission,
  in memory mode, and while a TRX warning blocks the VFO. Settings can also disable
  encoder frequency changes for DATA-U modes.
- Adjust transmit power, D-LEVEL, noise blanker (NB), digital noise reduction
  (DNR), the function assigned to the FUNC knob, and the radio's dial tuning speed.
  The TRX VFO is blocked and shows a warning when DATA-U is selected and NB or DNR is enabled;
  close the warning until the TRX, its mode, or the NB/DNR levels change.
  If the radio rejects the FUNC read (`SF0;`), the current function is shown as
  unknown and the rejection is reported in CAT status; no FUNC setting is sent.
- View transmit meters for estimated output power and SWR, and ALC; select
  AVG or PEAK metering and request antenna tuning on supported frequencies.
- Select the radio's MAIN and SUB meters, adjust or mute each VFO's audio,
  and pin frequencies with their modes for quick recall. Each VFO holds up to
  five pins; adding another replaces the oldest. Right-click a pin to remove it.
- Associate callsigns with pinned frequencies and send a callsign to Log4OM 2
  using its remote control interface. Click the lower part of a pin to edit its
  callsign: Enter or leaving the field saves it, Escape cancels, and an empty
  value clears the callsign without removing the pin. Callsigns accept up to
  16 ASCII letters, digits or `/`; letters are converted to uppercase.
  **Ctrl + AltGr** opens a pin OSD for the active VFO. Enter a callsign and
  press Enter to save the frequency and mode captured when it opened, or Esc
  to cancel. An optional extra shortcut for closing OSD frames can also be set
  under **Settings → Keyboard shortcuts**; it is unassigned by default.
  A separate, unassigned-by-default shortcut there removes the pin matching the
  active VFO's current frequency without changing the radio tuning.
  Duplicate and five-pin rules match the main window. OSD shortcuts support
  modifiers, right Alt (AltGr), A–Z, 0–9, F1–F12 and the keys
  `- = [ ] ; ' \ , . /` (US/Polish programmer layout): focus the shortcut field,
  press the combination, then select **Assign**. The callsign field immediately
  uppercases letters and removes invalid characters, as in the main window.
  Right Alt is treated as AltGr even on layouts without a separate AltGr key.
- Configure an HF transmit power warning for DATA-U mode, switch between
  English and Polish, keep the window on top, and power off the radio from the
  application. When configured power exceeds the warning limit on HF, the TRX
  VFO is blurred and blocked by a dismissible warning; it reappears if the
  power, limit, TRX VFO, or warning condition changes. If the NB/DNR warning is
  also active, it is shown first.
- Control confirmed transmit-power settings through the loopback-only local
  WebSocket API. Configure its enable switch and port in **Settings → Local
  WebSocket API**; its default address is `ws://127.0.0.1:18765/radio`.
  An Elgato Stream Deck can control the application through a compatible
  client that uses this API.

The tuning spectrum always appears when tuning with the encoder. It can also
appear when the active TRX frequency changes from another source; this behavior
is enabled by default and can be disabled in **Settings → OSD** without
disabling the encoder or shortcut OSD.
A short press of the configured shortcut opens the tuning OSD on release;
holding it opens the OSD after a brief delay and keeps it visible until release,
after which the normal display timeout applies. Shortcuts containing a letter,
digit or function key open it on key press instead.
The pin icon at the bottom right of the SSB detections panel disables the
tuning OSD's automatic timeout, including its side panels. Click it again to
restore the normal timeout; Escape still closes the OSD. Pinning is off at
startup and is retained only for the current application session.
The tuning frame shows the S-meter for its displayed TRX VFO, using the main
window's readings. It shows — while transmitting or when no reading is available;
meter updates do not open the frame or extend its timeout.
During transmission, a compact OSD shows the transmit VFO, PO, peak hold,
configured power, SWR and ALC using the same readings as the main window.
It sends no additional CAT requests. The last readings remain visible after TX
(default 1500 ms); peak hold defaults to 1000 ms. Both times, the TX frame and
its timer can be configured in **Settings → OSD**. SWR warnings and the optional
red border reflect software thresholds, not a radio-reported HI-SWR alarm.
OSD frames appear and disappear immediately, without fade animations; the
background transparency is unchanged. One adjustment frame can appear above
the tuning frame, with independent timeouts. When tuning expires, the adjustment
returns to its usual position without extending its remaining time.
Content refreshes do not reopen the
window or extend its timeout. The initial tuning frame includes the RF
waterfall only when fresh, trusted SDR data already covers the selected span,
without waiting for new data or the live coverage debounce.
With the RF waterfall visible, it and the audio spectrum form a single rounded
panel with a straight join; audio alone retains all four rounded corners.
The waterfall hides automatically when the current SDR spectrum does not cover
the entire selected RF span and returns when coverage is restored. A delay of
about 200 ms filters brief tuning mismatches while the frame is visible;
SDR data continues to be buffered.
**Settings → OSD → Show HAM band panorama** enables an optional, initially
disabled top-of-screen frame while tuning OSD is visible. Its spectrum and
waterfall share the existing SDR stream and display only the intersection of
the current IARU Region 1 amateur band and the received FFT range. The marker
follows the radio-confirmed active receive VFO and is omitted outside that intersection.
The panorama hides when SDR data is unavailable or stale; after TX it
waits for a fresh RX frame. Band limits are reference ranges, not confirmation
of local transmitting privileges.
When SSB detection is enabled, accepted detections in the panorama appear as
orange, clickable frequency markers. Clicking a marker tunes the controlled VFO
to the detection frequency without changing mode or rounding to the encoder step.
In the tuning waterfall, an optional thin dashed shadow shows the
selected carrier before raster rounding: grey for standard detection, purple
for HCE. The standard shadow is omitted for differences under 0.5 Hz; the HCE
chevron and label remain visible even at 0 Hz without replacing the main marker.
The label shows the rounding correction in Hz (final minus selected).
The checkbox is in the SSB classification general settings. The panorama
marker tooltip also shows the pre-raster and final frequencies and their difference.
Right-click remains available for SDRconnect RX2.
**Settings → SDR integration → SSB detection and analysis → Classification →
General settings** offers a configurable SSB result publication delay of
0–10 seconds (4 seconds by default). Detection, filters and data acquisition
continue immediately, while results remain unavailable to tuning, markers and
the detection list during warm-up. The timer starts with the first FFT frame
and restarts when analysis resumes.
For SDRuno, the two waterfall speeds are independent in **Settings → OSD** (1–40 lines/s,
defaults 20 for the panorama and 40 for tuning). Each line uses maximum
aggregation of received FFT frames. The actual speed cannot exceed the SDR
frame rate: FTX1SpectrumBridge defaults to 25 FPS and offers up to 30 FPS in
its interface. Changes take effect without clearing the displayed history and
do not affect the spectrum, detector, UDP input or FPGA waterfall.
In USB/LSB, a translucent green overlay marks the receive passband relative to
the center tuning line, using the same WIDTH/SHIFT model as the audio spectrum.
It follows radio filter updates and is clipped to the visible RF span.
Its intensity can be adjusted in **Settings → OSD** from 0% (off) to 100%
in 5% steps; the saved default is 15%.
Switching back from a parameter OSD restores the tuning frame height (244 DIP,
or 384 DIP with RF waterfall); SDR updates keep the parameter frame at 116 DIP.
SDR connection, waterfall and diagnostic options are available separately in
**Settings → SDR integration → SDRUno FTX1SpectrumBridge**.
SDR resource management suspends acquisition after CAT disconnect by default,
with a configurable 0–300 second delay (30 seconds by default); startup without
CAT waits without starting the SDR source. Reconnection resumes it automatically.
By default the application's own SDRconnect connection and managed headless
process are released; independently started or remote processes are not stopped.
Headless processes without a closable window require forced termination. Turning
off release keeps the managed process running while disconnecting this client.
Independent RX2 can retain IQ reception during suspension while FFT and spectrum
presentation are stopped. SDRuno itself is never stopped. The FPGA terminal
remains connected but its display is cleared until CAT reconnects.
**SDRconnect Headless** can be used as a mutually exclusive alternative SDR
source in **Settings → SDR integration**. The default installation is
`C:\Program Files\SDRplay\SDRconnect\SDRconnect_headless.exe`, and the default
WebSocket endpoint is `127.0.0.1:5454`. FTX1Control can start and reconnect to
the headless process, select the RSPdx-R2 device, enable the spectrum stream and
convert its spectrum frames into the existing SDR/SSB pipeline. When IQ data is
available, an IQ FFT supplies the waterfall and detector; the API's
512-bin spectrum supplies a reference for its display-level calibration. If
IQ stops, the source falls back to the API spectrum and reports its bin count.
The IQ FFT size can be set to 8,192, 16,384 or 32,768 bins in SDRconnect
settings; 32,768 is the default. The independently selectable FFT target is
15, 25, 30, 40, 50 (default), or 60 FPS. This is a maximum, not a guarantee:
frames require fresh IQ samples and the actual rate can be lower if there are
not enough samples or the pipeline is busy. No frames are duplicated.
The SDRconnect settings also provide independent panorama and tuning waterfall
speeds of 1–60 lines/s; they do not change the SDRuno waterfall settings in
**Settings → OSD**. SDRconnect waterfall lines use a monotonic timeline and
aggregate FFT frames by maximum; between FFT frames the most recent data may be
reused briefly. A high-resolution Windows waitable timer schedules completed
lines for asynchronous rasterization without changing global timer resolution,
adding approximately one line period plus scheduling and rendering latency.
After an extended gap or data timeout, the
timeline restarts rather than filling the gap with history.
Status reports IQ packets and samples per second, target and actual FFT rate,
publication and waterfall line rates, FFT and render times, estimated FFT duty,
skipped FFT windows, coalesced UI updates and IQ buffer, estimated IQ-to-FFT
and UI queue delays. The IQ-to-FFT estimate excludes receiver and server latency.
FFT windows overlap as needed, but each advances over new IQ samples. The IQ
buffer is bounded and FFT publication is paced independently of packet arrivals.
SDRconnect display downsampling uses the mean noise level with
prominent narrow peaks retained; SDRuno retains its existing maximum aggregation.
SDRconnect has its own waterfall calibration, independent of SDRuno. Automatic
calibration is on by default and estimates the noise floor from the 20th
percentile of each valid RX FFT, smoothing changes over approximately seven
seconds. It pauses during TX or data gaps and restarts after band, sample-rate
or FFT-size changes, but not ordinary tuning within a band. The settings provide
brightness correction in dB, dynamic range (default 60 dB), gamma and a reset
button. With automatic calibration off, the fixed reference noise level is
−120 dB. The status shows the estimated noise, black level and dynamic range.
Both on-screen waterfalls and the FPGA use the same calibration; previously
drawn waterfall lines retain their original colors. Raw FFT data used for SSB
detection, diagnostics and recording is not altered.
The selected
physical receiver is started before spectrum is accepted; the settings status
shows frame freshness, bin count, nominal range, resolution, frame rate and
rejections. Frequency and sample-rate metadata come from SDRconnect properties,
not the binary FFT payload. If several physical receivers are listed, selection
is rejected rather than choosing one arbitrarily. SDRuno and SDRconnect remain mutually
exclusive; migrating existing SDRuno settings does not enable SDRconnect
automatically. At 2 MS/s the IQ FFT provides about 61 Hz/bin, and at 250 kS/s
about 7.6 Hz/bin. With the 512-bin fallback those figures are approximately
3906 and 488 Hz/bin respectively. IQ and the API spectrum were compared on the
RSPdx-R2 at 250 kS/s; absolute level calibration and live SSB classification
still require independent verification.
An independent RX2 audio receiver is available only with SDRconnect. Right-click
the upper HAM-band panorama spectrum or waterfall to tune RX2; subsequent
right-clicks retune it without changing either FTX-1 VFO, CAT, OmniRig or the
SDR's center frequency. RX2 shares the existing IQ stream, uses the active
HAM band's default LSB/USB mode and a 2.7 kHz SSB filter, and does not create another
SDRconnect session. Its output endpoint (including Windows system default) and
volume are stored separately. A saved endpoint that is unavailable remains
selected and is not silently replaced. RX2 is muted outside usable IQ coverage,
during TX and when SDRconnect data is unavailable; its selected frequency is
kept until the session is stopped or the HAM band/source changes.
The SDRconnect integration settings also show and control its demodulator's
`audio_mute` and `audio_volume_percent` properties after connection. Their state
is read from SDRconnect; settings selected in FTX1Control are saved and restored
when the receiver starts or reconnects. Changes may affect other
SDRconnect clients and do not control RX2 audio. The volume slider maps 0–100%
to SDRconnect values 0–50, in 2% increments.
Separate antenna presets can be selected for HF below 50 MHz, 6 m (50–54 MHz),
and VHF/UHF from 54 MHz, using the receive frequency. Antennas are read from
SDRconnect when available; otherwise A, B and C are offered. The default “—”
leaves the antenna unchanged. Unavailable saved selections are retained and
reported rather than silently replaced.
The SDRconnect VFO frequency and USB/LSB demodulator follow FTX-1 MAIN,
independently of the receiving VFO used for the spectrum center. Other MAIN
modulation modes are not mapped to SDRconnect and are reported in the trace log.
The optional band-selection OSD is configured under **Settings → OSD** and
offers 80, 40, 20, 15 and 10 m presets. After the selected frequency is
confirmed, it sets LSB for 80/40 m and USB for 20/15/10 m on the receiving VFO.
The presets use 1 MS/s on 80, 20 and 15 m, 500 kS/s on 40 m, and 2 MS/s on
10 m. These are nominal IQ sample rates: the automatic tuning window reserves
the outer 10% of the nominal span at each edge, using the central 80% as
coverage for recentering decisions. This does not alter waterfall brightness.
SDRconnect Headless 1.0.4 on the tested RSPdxR2 reported 2 MS/s when 4 MS/s
was requested, so the 10 m preset remains at the confirmed 2 MS/s rate.
Optional SSB detection, disabled by default, adds dashed amber markers for
hypothetical carriers to the waterfall. The same section offers sensitivity,
temporal aggregation (median, P70/P75/P80/P90 or linear-power mean), history
length (0.5–5 s) and hold time (1–15 s). Defaults are P75, 3 s and 5 s. Settings
preserve the accumulated spectrum; classification changes take effect at the
next analysis, while offset and grid update existing results immediately. The
detector runs in USB/LSB even while the OSD is hidden and pauses during
transmission. Its history is retained within the SDR data timeout, but detections
and SSB SEEK remain unavailable until a fresh RX analysis completes. Longer gaps
reset the detector on the next RX frame. SSB SEEK can then tune the radio to a
detected target. Results are experimental and
may include missed or false detections. On-air validation and a correctly aligned
SDR RF scale are required.

**Adjacent emission detection (experimental)** is disabled by default. When
enabled, it reuses the same aggregated, smoothed spectrum and local noise estimate
to look for unusually broad elevated-energy regions next to reliable basic
candidates. It adds only contextual candidates and does not replace or relax the
basic edge classifier. Noise-relative contrast, signed local slope changes,
occupancy, band shape, leakage and asymmetry are required before a contextual
candidate can enter the existing separation and stabilization stages. Turquoise
outlined markers identify contextual detections. Independent diagnostic layers
can show the local noise floor, broad energy regions, noise-relative edge
contrast and contextual match score; all remain off by default.

The edge detector smooths
the aggregated linear-power spectrum (default 200 Hz), searches rising edges at
100 Hz carrier steps using 100/200/400 Hz gradient scales, and scores the
initial/middle/far-band energy trend, occupancy, opposite-side edge asymmetry,
and soft leakage. It evaluates nominal widths from 2500 to 3500 Hz and estimates
the suppressed carrier as the detected edge minus the configured offset for USB
or plus it for LSB. The default offset is 0 Hz. The displayed/tuning carrier grid
can be 50, 100, 200, 500, or 1000 Hz (default 100 Hz), independently of DSP
resolution. Detection parameters can be changed live or restored to defaults in
SDR settings. Nearby-detection suppression is enabled by default; its minimum
separation can be Auto (the minimum nominal bandwidth, default) or 1000, 1500,
2000, 2500 or 3000 Hz. Larger separations can hide neighboring stations, while
smaller ones can leave duplicate detections. Edge strength alone does
not qualify a signal; shape criteria help reject CW and symmetric spectra.
These heuristic scores are not probabilities, and adjacent/overlapping signals
or unusually broad leakage can still be ambiguous. A symmetric spectrum may
still be misclassified as SSB; this is a known, accepted limitation.

An independent, disabled-by-default experimental setting rejects basic detections
with nearly constant band energy: at least 15 samples spanning 4 seconds are
required, and their range over the last 5 seconds must be less than 2 dB.
Insufficient history does not block a detection. Steady speech or overlapping
interference may also be rejected; additional temporal detections are not filtered.

**SSB carrier stabilization** offers four modes: **Disabled**, **Edge & Shape**
(the default), **Temporal**, and **Both algorithms**. Existing settings migrate
from the old switch to Edge & Shape when enabled, or Disabled when disabled.
For compatibility, the old switch is saved as enabled only for Edge & Shape and
Both algorithms. The stabilization controls are disabled when the mode is Disabled.

The **Edge & Shape** directional stabilization (also active in Both algorithms) limits
inward movement of an existing marker unless the old edge loses credibility or
the new fit is clearly better, confirmed by consecutive analyses spread over
time relative to the history length. It does not change detection of new
transmissions.
The same directional and energy-adaptive logic is applied independently to temporal
carriers when Temporal or Both algorithms is selected, before AND/OR combination.
Strength, energy adaptation and its threshold are shared by both algorithms.
**Directional Tracking Strength** (0–100 in steps of 5, default 50) sets the
minimum number of consistent analyses: 0 disables directional hysteresis;
5–35 requires 2 analyses, 40–60: 3, 65–85: 4, and 90–100: 5. When the old
edge is still eligible, the additional match-score margin rises linearly from
0 to 0.16 on the 0–1 scale; if it is no longer eligible, a correction can
proceed without that score advantage. At nonzero strength, confirmations must
also span at least half the spectrum history. Changing strength clears pending
confirmations without clearing spectrum history or existing tracks.

**Energy adaptation of stabilization** (0–100 in steps of 1, default 0)
transfers directional hysteresis when the 200 Hz window at the
outer carrier position has less smoothed, aggregated spectral energy than the
window at the inner position. The full-effect threshold is configurable from
1 to 20 dB in 0.5 dB steps (default 10 dB); smaller positive differences scale
the effect proportionally. With
`k = adaptation / 100 * clamp(delta dB / threshold dB, 0, 1)`, inward strength is
`base * (1 - k)` and outward strength is `base * k`. Each effective
strength controls the score margin, confirmation count and confirmation time;
at zero, directional confirmation is bypassed for the already-qualified
same-transmission candidate. Opposite directions do not share pending
confirmations. Missing data or a nonpositive energy difference leaves nominal
inward strength and zero outward strength. Energy measurements, both strengths
evaluated direction, and threshold are included in tracking
diagnostics and session recordings. At adaptation 0, the original behavior is
unchanged.

Strength 0 is equivalent to disabling directional stabilization; it does not
add a separate SameTransmission update gate. With stabilization active, energy
in the remembered band only indicates activity and does not prove that the old
edge is still valid. If RF data covering that edge is available but it fails
the current edge criteria, the detector starts a 1.5-second loss confirmation.
A selected, eligible candidate can then relocate the track regardless of
direction when its band overlaps at least 35% of the narrower band and its
edge is within the larger of the configured minimum separation and three
smoothing widths. Five consecutive analyses spanning at least one second
confirm relocation. Thus, with a persistent eligible candidate, relocation
takes at most 2.5 seconds after the first available analysis marks the old
edge invalid (plus up to the configured spectrum-history settling time after a
change in the RF signal). If no related candidate exists, the invalid track
is retained until both the 1.5-second loss confirmation and the configured hold
time since its last credible activity have elapsed. Activity at an invalid edge
does not extend this hold. New detections use normal confirmation and NMS.
Relocation bypasses the normal 0.15
frequency smoothing once; ordinary tracking retains it. Missing RF coverage is
reported as unavailable data, not evidence that the old edge is invalid.

Leakage tolerance 0% is most restrictive; at 100%, leakage ratios up to 1
are unpenalized, while larger ratios may still be penalized. Sensitivity also
affects the acceptance threshold. Setting asymmetry to 0 disables its dedicated
thresholds and contribution to the score.

**Experimental detection sensitivity** is disabled by default and can be
enabled independently in SDR settings. The level-score exponent (0.25–1.00,
step 0.05; default 1.00) changes only the multiplicative LevelScore term:
`EffectiveLevelScore = LevelScore^LevelExponent`. An exponent of 1 preserves
the original score path exactly; lower values soften the level penalty for weak
signals in both basic and contextual scoring. The basic-candidate minimum
MatchScore floor (0.05–0.22, step 0.01; default 0.18) sets the threshold
at maximum sensitivity. For floors below 0.18, the basic threshold follows the
original 0.22-to-0.18 curve through sensitivity 40, then interpolates linearly
to the configured floor at 100. For floors of 0.18 or higher, it is the maximum
of the floor and the original threshold. The contextual threshold is 0.22 plus
the basic threshold's change from its original value; both effective thresholds
are shown in settings. Very low thresholds may increase false detections.
Stored slider values have no effect unless the experimental checkbox
is enabled. Settings apply live and are included in FFT recordings and snapshot
replay. A section-specific button restores the disabled, 1.00 and 0.18 defaults.
These controls do not relax SNR, bandwidth, edge, leakage, NMS or stabilization
criteria.

**Continuous narrowband signal rejection (experimental)** is disabled by default
and can be toggled live. It identifies locally prominent narrow peaks present in
at least 90% of a roughly three-second FFT history, allows one-bin frequency
jitter, and interpolates across their masks for both SSB analysis paths only.
Settings expose minimum peak prominence (6 dB by default), required presence
(90%) and mask hold time after disappearance (1 second).
The history window extends to 3.25 seconds to tolerate irregular analysis timing;
confirmation requires at least 10 samples spanning at least 2.75 seconds.
Masks reset on tuning or FFT geometry changes. This does not reject entire
broadband continuous emissions.
New masks retain their geometry for at least three seconds while confirmations
extend their existing hold time and follow the last observed position for
matching. Boundary changes of at most one FFT bin are ignored. The temporal
worker receives coalesced mask snapshots at most once
every three seconds; an in-flight analysis completes on its existing snapshot.
The filter requires FFT spacing no greater than 50 Hz; coarser data
is left unchanged. Frequency, estimated width, presence and mask limits are
shown in settings and diagnostic records. Width is limited by FFT resolution;
strong stationary components of speech or closely spaced signals can be
misidentified, and interpolation cannot reconstruct hidden speech. Raw FFT,
waterfall, audio, FPGA output and recorded frames remain unchanged.

**Constant-energy emission rejection (experimental)** is a separate, disabled-by-default
option for both basic and additional time-frequency detections.
The default min-max method preserves the existing behavior: at least 15 samples
spanning 4 seconds are required, and energy spread across the detection band must
be below 2 dB in the last 5 seconds. Settings also offer a P10–P90 percentile
range and a robust scaled median absolute deviation (1.4826 × MAD), plus controls
for maximum spread and minimum observation duration (defaults 2 dB and 4 seconds).
Insufficient initial data does not block detections. Any method may still reject
steady speech or an emission overlapping interference.

**Experimental time-frequency analysis** is a separate, disabled-by-default
mode with diagnostics-only and additional-detection options. It retains up to
10 seconds of received FFT data, samples at up to 20 frames/s, and evaluates
overlapping subwindows using real frames only; gaps are never padded with
synthetic samples. Defaults are 5 seconds of history, 500 ms windows, 50%
overlap, P75 spectrum aggregation, 200 Hz grouping tolerance, three independent
confirmations and 0.65 minimum confidence. Overlapping windows do not count as
independent confirmations. Temporal resolution can be native, approximately
50 Hz, or approximately 100 Hz (default); coarser input is never upsampled.
The basic detector and its tracking remain unchanged.
An impossible combination of temporal parameters is flagged in settings and
temporal analysis is paused until corrected; saved values are not changed.

The Temporal Score is the 75th percentile of window MatchScores. Temporal
Confidence is a heuristic combining independent repeatability (40%), frequency
stability (20%), aggregated Shape Confidence (20%), width consistency (10%) and
SNR (10%); it is not a probability. Temporal MatchScore is
`0.65 * Temporal Score + 0.35 * Temporal Confidence`. Candidates must meet the
configured confirmation and confidence minima; Temporal MatchScore is not an
acceptance threshold. In the default OR mode additional detections never replace
basic detections and are checked for band overlap and, when enabled, minimum
separation. AND mode instead requires a one-to-one, same-sideband match within
the configured symmetric tolerance (0–1000 Hz, default 500 Hz), selecting the
closest pairs using unrounded carrier estimates. Its output carrier may use
Edge & Shape, temporal analysis, their mean, or the carrier closer to the
sideband (higher for USB, lower for LSB); carrier correction and raster
rounding are applied once afterwards. Unconfirmed tracks remain visible only
for the configured hold time from their last confirmation, including after mask
snapshot updates unless a filter explicitly rejects them. Match details are included in diagnostics and
SSB session recordings. These combination settings do not affect disabled or
diagnostics-only temporal analysis.
When enabled, constant-energy emission rejection uses the base detector's
frequency-aligned history for both detection methods, including held tracks.
Insufficient history does not cause rejection.
Narrowband mask snapshots apply to subsequent temporal windows only. Existing
observations and groups are not cleared or re-evaluated; they expire with the
configured history. A mask update can therefore take up to the history duration
to fully affect temporal detections. Masked spectra are still used for new
windows rather than rejecting an entire SSB signal merely because a mask overlaps it.
There is no longer a global veto for more than eight confirmed groups. The
synthetic broadband-interference regression now exposes false positives; a
synthetic group of digital tones also produced temporal groups at 100 Hz with
the confidence minimum set to 0.40. Additional temporal detections require
caution until these limitations are addressed.
Evidence expires with the configured history, so a temporal-only marker can
remain visible for up to that history duration after activity stops. This
experimental heuristic has been checked against synthetic USB/LSB, weak and
intermittent signals, unequal adjacent and overlapping emissions, leakage,
wideband interference, noise, CW and impulses; real recorded SDR captures are
still needed for on-air performance conclusions. FFT recordings and replay
preserve the temporal settings and evidence.
To replay an older recording with explicit temporal settings without changing
the recording, run `dotnet run --project Tests\SsbSignalDetectorChecks -- --temporal-replay recording.json temporal-options.json`;
the second file contains an `SsbTemporalOptions` JSON object. Temporal
statistics include input/stored rates, skipped windows and first-failed
qualification criteria. Evidence counters reset on a stream discontinuity or
an evidence-affecting settings change. The export retains up to 256 recent rejected frequencies and all
non-maxima frequencies from the latest analyzed window, not a complete history. Accumulation is bounded to 256
qualified observations per window and 2048 active groups; when full, only
unconfirmed groups can be displaced by higher-shape-confidence observations.
Base detection and temporal analysis run on independent workers. Base detection
uses the latest frame; temporal analysis retains sampled frames in a bounded
history ring with a coalesced wake-up. On overload it skips outdated analysis
windows and resumes at the newest complete window without dropping the retained
sample history or changing confirmation requirements. Input buffers are copied and arrival
timestamps retained. Diagnostics and session recordings report queue depths,
overload drops, processing and queue-wait times for each worker, discarded stale
results, and analyzed-window counts.
Large spectra evaluate independent carrier positions on up to eight workers,
then merge results in raster order; small spectra and single-processor runtimes
use the serial path. Noise percentiles use exact selection instead of full
sorting. Temporal scratch buffers are reused under the detector lock, while
published diagnostic snapshots retain their own immutable data.
For a real acquisition session, use
`dotnet run --project Tests\SsbSignalDetectorChecks -c Release -- --acquisition-session-replay <session-directory> LSB 100 [verification-path]`.
The harness warms up once before measuring. The optional verification file
contains per-frame hashes of base/temporal/combined detections, candidates and
full observations, including confirmation timestamps; only input-rate telemetry
is excluded. Mode and sensitivity must be supplied because the acquisition
format does not record them. Temporal allocation statistics include allocations
inside parallel carrier batches, not just those of the coordinating thread.
Native resolution can still overload the worker; test 100 Hz first.
Temporal metric layers show short strokes at grouped candidate frequencies;
they do not interpolate across unobserved frequencies. Duplicate frequencies
use the mean for display only. Confirmations use a 0–10 scale, capped at 1;
the tooltip shows the actual count.

Enable **SSB diagnostic graph** to display a frequency-aligned plot between the RF
waterfall and audio spectrum. Select smoothed RF level, edge gradient, or final
match score. Accepted, DSP-rejected and separation-suppressed edge maxima use
green, red and amber respectively; dashed bounds
show their estimated main passbands. The displayed metric does not alter
detection, and the score is not a calibrated probability.

**SSB detector diagnostics** adds independent live FFT (gray), temporal
aggregation (light blue), spatial smoothing (blue), match, leakage multiplier
(orange) and edge score (purple) layers, captured from existing calculations.
Spectra use −140…−40 dBFS with display clipping; scores use 0…1, and a leakage
multiplier of 1 means no penalty. New layers default to off; existing curves,
markers and boundaries remain available. Layer settings persist and also
apply to frozen diagnostics.
The existing spectrum/gradient selector retains that legacy curve and marker
scale; the match checkbox independently shows the actual final score even when
the legacy spectrum or gradient is selected.
Optional score-component curves include original and effective LevelScore,
normalized Shape Confidence, OnsetScore, OccupiedScore, AsymmetryScore,
TrendScore, ReturnScore and Baseline MatchScore; they are independent and off
by default. The existing MatchScore curve remains the actual score used by the
classifier. Candidate tooltips show baseline and actual scores, exponent,
effective threshold and score delta, plus every failed classification
measurement. Context candidates keep their context-specific metrics and show
their effective contextual threshold.

Yellow markers show local maxima before selection, red indicates actual
classification threshold failures, orange indicates overlap/separation conflicts,
and blue indicates blocked track updates, including new-track confirmations.
Green retains the existing accepted-maximum meaning; enabling blue distinguishes
a selected maximum from an accepted track update. Hollow diamonds show held
estimated carrier positions, not rounded tuning frequencies. Optional tooltips
include actual components, measurements/thresholds, final status/reason, conflicts
and associated track state. Technical names/reason codes match export fields.
The algorithm does not calculate match-maximum prominence; it supplies edge
contrast and gradient with their actual thresholds.

Hover regions show the exact USB/LSB main band (green), tail/opposite/pre-edge
penalty regions (red), edge/mirror contrast and 100/200/400 Hz gradient windows
(yellow). White marks the estimated suppressed carrier before offset/raster.
Tooltip and Regions work independently on hover, including while frozen.
Live updates refresh the candidate under a stationary pointer without reopening
the tooltip. The entire tuning OSD remains click-through, without activation
or keyboard focus. Cursor sampling runs only while a visible diagnostic graph
has Tooltip or Regions enabled. Tooltips use a separate passive window, not
Avalonia's tooltip service or popup roots; long diagnostics are arranged in
columns to fit the screen. A bounded lifecycle buffer is saved to
`%LOCALAPPDATA%\FTX1Control\Logs\ssb-tooltip-*.log` only on an exception.
Run the native OSD/tooltip lifecycle regression on Windows without a radio
(deterministic cursor coordinates, real native windows):

```powershell
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --ssb-tooltip-native-only
```

**Freeze diagnostics** holds one analysis, its frequency axis and a separate
waterfall preview built from that analysis's FFT history. Normal RF waterfall,
detector, SDR, tuning and automation continue unaffected. **Resume diagnostics**
returns to live data. **Export snapshot** writes the displayed, possibly frozen,
analysis as JSON v1: raw frame metadata, original/aligned FFT history, validity,
processing spectra and score curve, all raster candidates/components/thresholds,
regions, reasons/conflicts, complete detector options, before/after tracking,
confirmation and clock state, timestamps, viewport and application version.
Missing spectrum coverage may produce `"NaN"` entries, never invented levels.
Collection/export require the diagnostic graph to be enabled. Replay one run,
checking its decisions and resulting state, or run focused diagnostic checks:

```powershell
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -- --replay-snapshot <snapshot.json>
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -- --diagnostics-only
```

**Record 15 seconds of RF spectrum** saves raw SDR frames and metadata as JSON,
including receive/source timestamps, RF mapping, TX state, radio frequency and
mode, and per-frame detector settings. Recording also captures TX and untrusted
frames; it runs independently of the OSD and reports failures or memory limits.
The file contains operating frequencies and potentially sensitive activity data:
share it only deliberately. To replay it without radio or SDR:

```powershell
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -c Release -- --replay <recording.json>
```

Replay skips TX and resets on discontinuities; synthetic and recorded-data tests
do not establish on-air accuracy or calibrate the SDR frequency scale.

## HDMI LCD terminal

The application works with an HDMI LCD terminal project built around the
**Tang Nano 20K** FPGA board. Configure the terminal's serial port in
**Settings → Callsign and frequency display** to show the selected pinned
transmit VFO frequency and callsign on the terminal.
Select 115200 baud (the default for compatibility with existing firmware) or
3000000 baud for the display.
The connection is checked with the existing identification request every 30
seconds, followed by a display-state refresh. On failure, the port is released
and reopened until communication is restored; transient changes to other COM
ports do not close a healthy connection. HDMI is enabled whenever the FPGA
connects, independently of the radio connection. When the FTX-1 is disconnected,
the terminal keeps its logo; **Settings → FPGA display → Automatic LCD shutoff
(min)** can turn HDMI off after 0–60 minutes without a radio connection (0 keeps
it on). Reconnecting the radio enables HDMI immediately and restores normal
display data. HDMI is also turned off during application shutdown. The command
does not require an acknowledgement, so older firmware that ignores it remains
compatible.
Shutdown sends the existing clear-screen command and HDMI OFF from the serial
worker, then waits asynchronously for the worker for up to five seconds. This
keeps the UI responsive and avoids starting a new COM connection during shutdown.
Terminal connection events and errors are recorded in
`%LOCALAPPDATA%\FTX1Control\Logs\FPGA`. If a driver operation stalls, the
application reports an error; restart it if the problem persists.
The persistent LCD problem log `%LOCALAPPDATA%\FTX1Control\Logs\FPGA_LCD.log`
records connection attempts and recovery, timeouts, I/O, identification and
validation errors, HDMI state changes, and auto-off countdowns. Repeated events
are summarized every 30 seconds; successful periodic HDMI refreshes are not
logged. Rotation occurs at 5 MiB and retains three backups.
At 3000000 baud, **Show audio spectrum on LCD** enables the FPGA spectrum section.
It is off by default and uses the audio input already selected for the encoder
OSD; both displays share the same audio capture and FFT analysis. The spectrum
is sent only while receiving. The FPGA firmware must support the COBS/CRC16
spectrum protocol; passband, notch, contour, and filter labels are synchronized
from the selected transmit VFO's CAT state. At 115200 baud the option is
unavailable and no spectrum packets are transmitted. If no audio input is
configured or available, the callsign, frequency, alerts, and other display
controls continue to work.
At 3000000 baud, transmission temporarily replaces either bottom-panel view
with a simulated Matrix-style waterfall scrolling `PTT ON - TX IN PROGRESS`, even without SDR
data. On RX the configured view and its normal source return; settings are unchanged.
In **Settings → FPGA display → Status panel**, enable the panel and select
**S-METER** in a field list (increase the field count if needed). It follows
the VFO shown in the tuning frame and displays its highest reading from the
last two seconds, or `--` while transmitting or when data is unavailable.
Readings above S9 use `+10DB` because the FPGA font does
not support lowercase letters. The panel requires 3000000 baud.
In the same settings, select separate colors for the initial letters, digits,
and final letters of the callsign, as well as a color for the frequency text.
Colors are saved and restored on reconnect.
When no callsign or Log4OM message is displayed, the terminal shows the current
amateur band (for example `40M` or `70CM`) and TRX frequency (for example
`7.100 000 MHz`). Outside a known band it shows `--`; an unavailable
frequency is shown as `-- MHz`. Band text and frequency colors are configured
separately. The band labels use the original terminal protocol.
On exit, the display contents are cleared and HDMI is turned off.
The same clearing occurs after the application sends the radio power-off
command; display updates resume when the radio reconnects.
At 3000000 baud, this also clears the status panel, audio spectrum, and RF
waterfall with its scale and markers using `CLEAR_ALL`. Firmware version is not
detected, so 3000000 baud requires firmware supporting `CLEAR_ALL`; 115200 baud
retains the original clearing command.
SWR alarms show `HI-SWR` on the display: steady orange (`#FFA500`) when
`1.5 < SWR <= 2.5`, and blinking light red (`#FF4040`) above `2.5`.
After SWR returns to `1.5` or lower, the alert remains for the configured
hold time (5–30 seconds, default 15) in Settings.
DATA-U also shows steady orange `DATA-U TX Power` when transmit power exceeds
the configured HF limit, and ` Digi NB DNR` while noise blanker or digital noise
reduction is enabled. These alerts clear immediately when their conditions end.
If TRX is on SUB when the first CAT connection succeeds after application startup,
the SUB panel and HDMI display show `TRX ON SUB`. Dismiss it with the button or
switch TRX to MAIN. It does not reappear when switching back to SUB during the
same session.
When SDR integration is enabled, `NO SDR DATA` appears in orange after three
seconds without valid SDR data, including at startup. It clears when data
resumes or SDR integration is disabled.
While CAT is connected, a confirmed transmit-VFO frequency outside the IARU
Region 1 amateur allocations displays the orange `OUT OF HAM BAND` alert on
the TRX page and LCD. It clears automatically when the frequency returns to an
amateur band and never blocks tuning or transmission. The two destinations can
be disabled independently in **Settings → Alerts**.

**Settings → Alerts** controls each supported destination independently and
sets LCD priority. Red alerts precede orange alerts; equal priorities retain
their original order. HI-SWR priority remains dynamic. The TX OSD switch hides
its warning and optional red border without disabling SWR telemetry. When
TRX ON SUB is LCD-only, acknowledge it using the button in the main window.
Adding the `OUT OF HAM BAND` setting preserves existing preferences in older
`alerts.json` files.

## Log4OM 2 integration

In **Settings → Log4OM 2 integration**, the Sending section configures
Log4OM's remote-control host and port. The Receiving section can enable an
ADIF UDP listener on localhost (default port **2242**); configure Log4OM 2
to send ADIF UDP messages to `127.0.0.1` on the same port. Click **Save** to
apply changes. The terminal displays ADIF `CALL` and `BAND MODE` using the
configured colors. Each ADIF message is cleared after the configured display
timeout (10 seconds by default); a new message restarts the timeout. A
selected pinned callsign on the transmit VFO takes precedence and has no
timeout; ADIF messages received while it is displayed are ignored. Saving a
new timeout applies it to the currently displayed message, measured from its
arrival. A toast reports each valid received message, even when a pinned
callsign prevents it from appearing on the terminal.

In **Settings → Keyboard**, an unassigned-by-default shortcut can send the
selected pinned callsign on the transmit VFO to Log4OM 2. It first checks
that Log4OM's remote-control interface responds and does not log a QSO.

The Log4OM ADIF and SDR UDP listeners retry socket errors every three seconds.
Log4OM remote-control commands are not replayed.

## Getting started

The application is built with Avalonia and .NET 10. CAT port discovery currently
requires Windows.

1. Install the .NET 10 SDK and the appropriate Silicon Labs USB serial driver.
2. Connect the FTX-1 to the computer and turn it on.
3. From the repository directory, run:

   ```sh
   dotnet build FTX1Control.csproj -c Release
   ./bin/Release/FTX1Control.exe
   ```

   Use the [single Release build on main](AGENTS.md). Enable experiments
   with runtime flags, not separate application builds.

4. Choose automatic connection and the preferred Enhanced or Standard CAT port
   under **Settings → Radio**. Enhanced and automatic connection are the
   defaults; a missing preferred port is reported rather than silently replaced.
   When enabled, automatic connection keeps waiting for the preferred port and
   retries after a loss of communication. If multiple matching ports are found,
   select one manually. A manual disconnect suspends retries until the next
   manual connection or until automatic connection is re-enabled.
   You can still select a detected port manually. Select the matching baud rate, then select
   **Connect**. The language can be changed to English from the top bar.

The displayed output power and SWR readings are estimates; consult the radio
and suitable external instruments when accurate measurements are required.

## Regression tests

On Windows, run the automated regression from PowerShell:

```powershell
.\Run-Regression.ps1
```

The runner builds nine projects once and runs their default and safe headless
selectors without rebuilding. It restores dependencies only if assets or
packages are missing.
Each build and suite has a watchdog (defaults: 300 and 180 seconds); use
`-BuildTimeoutSeconds` and `-TestTimeoutSeconds` to change these limits.
The summary reports elapsed time and PASS, FAIL, XFAIL, XPASS, SKIP and TIMEOUT;
FAIL, XPASS or TIMEOUT produces a nonzero exit code. Run
`.\Run-Regression.ps1 -SelfTest` to check the watchdog and process cleanup.
The interactive `LocalApiTestClient` is a manual client, not a regression suite.

The runner reports physical hardware, native UI, potentially shared SDRconnect
processes and COM probes requiring isolated registration as SKIP. Separate
verification is needed for FTX-1 CAT/AI, reconnect, PTT and meters, real SDR
acquisition and RX2 audio, and the FPGA display. Native window, tray, OSD and
global-keyboard behavior also require an interactive desktop. Do not initiate
RF transmission in automated tests. See [OMNIRIG_COMPATIBILITY.md](OMNIRIG_COMPATIBILITY.md)
for isolated COM probes; let them clean up their own registrations rather than
forcibly terminating them.

The radio reconnect scenarios can be run separately:

```powershell
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --radio-reconnect-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --radio-silent-loss-only
```

The SSB suite reports PASS, FAIL, XFAIL and XPASS counts. `symmetric USB` and
`symmetric LSB` retain the requirement to reject symmetric spectra, but are
XFAIL for the documented accepted misclassification. Only that specific
classification assertion is expected to fail; other exceptions are FAIL.
An XPASS exits nonzero so the test status must be reviewed. `--edge-only`
includes the USB case; `--symmetry-only` includes both cases and the edge test.

Known product failures, observed in the 2026-12-14 regression, remain **FAIL**,
not XFAIL:

- `--temporal-only`: broadband interference can produce accepted temporal SSB
  candidates.
- `--encoder-modifiers-only`: the SSB SEEK default button does not clear an
  existing assignment; the Clear button is a workaround.

The temporal analyzer and real headless Avalonia chart checks can be run with:

```powershell
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -- --temporal-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --encoder-modifiers-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --ssb-chart-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --sdr-settings-only
```

## Local WebSocket API

The local API starts with the application by default and listens only on
`127.0.0.1`. It does not expose arbitrary CAT commands. Clients complete the
versioned JSON handshake, receive the current confirmed radio state, and can
set transmit power using `tx.power.set`; changes are then broadcast to all
connected clients. Radio band, mode, configuration, and power-limit checks are
the same as in the application UI. The API reports configured RF transmit
power separately from the live PO output meter.
If the listening port is unavailable, the server retries until disabled or reconfigured.

See [docs/protocol.md](docs/protocol.md) for the complete, normative
protocol specification. Run the radio-independent WebSocket integration
checks with:

```sh
dotnet run --project Tests/LocalApiChecks/LocalApiChecks.csproj
```

For manual testing while FTX1Control is running, start the included console
client:

```sh
dotnet run --project Tests/LocalApiTestClient/LocalApiTestClient.csproj
```

It prints the handshake and full state, then accepts `power <watts>`,
`state`, `ping`, and `quit`. Change the default endpoint by passing a URI as
the first argument. The console client sends heartbeats automatically.
