# FTX1Control Local Radio WebSocket Protocol

Version 1.0

This document is the normative specification for the local radio API. A client
must not depend on FTX1Control implementation details or send CAT commands.

## 1. Architecture and endpoint

FTX1Control hosts the WebSocket server in the desktop application's process.
The server is bound only to the IPv4 loopback interface. The default endpoint
is `ws://127.0.0.1:18765/radio`; the port can be changed in application
settings. A client connects to the configured endpoint using a standard
WebSocket handshake. No subprotocol is required.

The connection is bidirectional and supports multiple clients concurrently.
The server accepts up to 32 simultaneous clients.
Messages are UTF-8 JSON text messages. One complete JSON object occupies one
WebSocket message; WebSocket frame fragmentation is allowed by the transport.
Binary messages, messages larger than 16 KiB, and malformed JSON are rejected.
The server does not expose arbitrary CAT commands.

The API is local and unauthenticated. It is not reachable through a non-loopback
interface. Native clients may omit the `Origin` header; if provided, it must be
a loopback origin.

## 2. Versioning and common envelope

The protocol version is the string `"1.0"`. Every application-level message
includes `protocolVersion`. A client starts each connection with `hello`.
Only major version 1 is supported. A missing, malformed, or unsupported version
is rejected; clients must not assume that unknown fields or message types are
understood.

All messages are JSON objects with a string `type`. Request/response operations
use a client-generated `requestId`: a non-empty string of at most 64
characters, unique among the client's outstanding requests. The server echoes
it in the corresponding response and, for asynchronous commands, the eventual
command result. Request IDs are opaque and are not globally unique.

Server errors use:

```json
{
  "type": "response",
  "protocolVersion": "1.0",
  "requestId": "client-id",
  "success": false,
  "error": {
    "code": "invalid_value",
    "message": "A concise human-readable explanation."
  }
}
```

Messages that cannot be associated with a valid request use `requestId: null`.
Error messages are diagnostic text; clients must branch on stable `code`
values, not message text.

## 3. Connection and synchronization

The first application message must be a `hello`:

```json
{
  "type": "hello",
  "protocolVersion": "1.0",
  "client": {
    "name": "Example controller",
    "version": "1.2.0"
  }
}
```

`client.name` is required (1–128 characters); `client.version` is optional
(maximum 64 characters). Once accepted, the server sends `hello.ack` and then
an immediate full `state` snapshot. Clients must wait for this snapshot before
displaying radio values as current. A reconnect always creates a new session
and sends a fresh full snapshot; state is not replayed as a historical event
stream.

```json
{
  "type": "hello.ack",
  "protocolVersion": "1.0",
  "sessionId": "server-generated-uuid"
}
```

## 4. Radio state

The full state message is:

```json
{
  "type": "state",
  "protocolVersion": "1.0",
  "data": {
    "radioConnected": true,
    "txPowerWatts": 25,
    "maxTxPowerWatts": 50,
    "split": false,
    "transmitSide": "MAIN",
    "mainVfo": {
      "frequencyHz": 7100000,
      "modeCode": "2",
      "isMemoryMode": false
    },
    "subVfo": {
      "frequencyHz": 145500000,
      "modeCode": "2",
      "isMemoryMode": false
    },
    "encoder": {
      "overrideActive": false,
      "overrideFunction": null,
      "overrideTimeoutSeconds": 3
    },
    "mainVolumeLevel": 120,
    "subVolumeLevel": 90,
    "mainRfGainLevel": 128,
    "subRfGainLevel": 128,
    "mainSquelchLevel": 128,
    "subSquelchLevel": 128,
    "noiseBlankerLevel": 0,
    "noiseBlankerEnabled": false,
    "digitalNoiseReductionLevel": 4,
    "digitalNoiseReductionEnabled": true,
    "dLevel": -2.5,
    "pinnedCallSign": "SP1XYZ",
    "pinnedFrequencySelected": true,
    "pinnedFrequencyCount": 2,
    "pinnedFrequencyRevision": 2,
    "pinnedFrequencyValue": "SP1XYZ",
    "processorLevel": 53,
    "processorEnabled": true,
    "microphoneGainLevel": 42,
    "amcLevel": 50,
    "microphoneEqualizerEnabled": true,
    "filterWidthHz": 3000,
    "filterShiftHz": 0,
    "notchPositionHz": 0,
    "notchEnabled": false,
    "contourPositionHz": 0,
    "contourEnabled": false,
    "contourLevelDb": -15,
    "dnfEnabled": false,
    "agcMode": "AUTO",
    "clarMode": "RX",
    "clarOffsetHz": -150
  }
}
```

`radioConnected` reports whether FTX1Control currently has an active CAT
connection to the radio. `txPowerWatts` is the radio-confirmed configured
transmit power, or `null` if it is not currently known (including while
disconnected). `maxTxPowerWatts` is the maximum currently allowed by the radio
for its active transmit band and applicable mode/configuration, or `null` when
it cannot be reliably determined. It is not a general hardware maximum.

`split` is the latest radio-confirmed SPLIT state. `mainVfo` and `subVfo`
contain the latest CAT-confirmed frequency in whole hertz, CAT mode code, and
VFO/Memory mode. Their members may be `null` when not known. `split` remains a
boolean; while disconnected it retains the last confirmed value until another
radio reading is available.

Additional top-level state fields are:

| Field | JSON type and range | Meaning |
| --- | --- | --- |
| `transmitSide` | `"MAIN"`, `"SUB"` or `null` | Radio-confirmed CAT `FT` transmit side; `null` while disconnected or unknown. |
| `mainVolumeLevel`, `subVolumeLevel` | number, 0–255 | MAIN/SUB AF gain in CAT scale; the UI model may hold fractional values. |
| `mainRfGainLevel`, `subRfGainLevel` | integer, 0–255 | MAIN/SUB RF gain, raw CAT scale. |
| `mainSquelchLevel`, `subSquelchLevel` | integer, 0–255 | MAIN/SUB squelch, raw CAT scale. |
| `noiseBlankerLevel` | integer, 0–10 | MAIN NB level; 0 means OFF. |
| `noiseBlankerEnabled` | boolean | `false` at NB level 0, `true` at levels 1–10. |
| `digitalNoiseReductionLevel` | integer, 0–10 | MAIN DNR level; 0 means OFF. |
| `digitalNoiseReductionEnabled` | boolean | `false` at DNR level 0, `true` at levels 1–10. |
| `dLevel` | number, −30 to 30, steps of 0.5 | D-LEVEL in dB. |
| `processorLevel` | integer or `null`, 0–100 | Raw CAT `PL` speech processor level; 0 is OFF, 1–100 are levels. |
| `processorEnabled` | boolean or `null` | Speech processor switch from CAT `PR0`: `PR00` is OFF, `PR01` is ON; `PR02` is also accepted as ON as specified in the CAT manual. This is separate from the level. |
| `microphoneGainLevel` | integer or `null`, 0–100 | Raw CAT MIC GAIN level, read with `MG;` after connection and on activation of `mic.gain`; Auto Information `MGnnn` frames keep it synchronized with physical-radio changes. |
| `amcLevel` | integer or `null`, 1–100 | Global AMC output level from CAT `AO`. |
| `microphoneEqualizerEnabled` | boolean or `null` | Global parametric microphone equalizer switch from CAT `PR1`. |
| `filterWidthHz` | integer or `null` | Current transmit-VFO filter width in Hz, mapped from the discrete CAT `SH` code for its mode. |
| `filterShiftHz` | integer or `null` | Current transmit-VFO IF shift in Hz, from −1200 to +1200 in 20 Hz steps. |
| `notchPositionHz` | integer or `null` | Manual NOTCH position in Hz while enabled; logical `0` while disabled, regardless of a retained radio position. |
| `notchEnabled` | boolean or `null` | Manual NOTCH CAT on/off state. |
| `contourPositionHz` | integer or `null` | CONTOUR position in Hz while enabled; logical `0` while disabled, regardless of a retained radio position. |
| `contourEnabled` | boolean or `null` | CONTOUR CAT on/off state. |
| `contourLevelDb` | number or `null` | Current CONTOUR level in dB; independent of ON/OFF and position. |
| `dnfEnabled` | boolean or `null` | Digital notch filter switch for the active transmit VFO, independent of manual NOTCH and CONTOUR. |
| `agcMode` | `"OFF"`, `"FAST"`, `"MID"`, `"SLOW"`, `"AUTO"` or `null` | Radio-confirmed AGC mode for the active transmit VFO, including when encoder override is inactive. |
| `pinnedCallSign` | string or `null` | Callsign of the selected pin for the transmit VFO; `null` if no pin matches or its callsign is empty/whitespace. |
| `pinnedFrequencyValue` | string or `null` | PINS display value: the selected pin's callsign, or its frequency in MHz as text if the callsign is empty/whitespace; `null` if no pin matches. |
| `pinnedFrequencySelected` | boolean | Whether a pin matches the current transmit VFO frequency **and mode**; `false` also means not known while disconnected or before synchronization. |
| `pinnedFrequencyCount` | integer or `null` | Number of pins on the current transmit VFO, including pins without callsigns. `null` if disconnected or the transmit VFO is unknown. |
| `pinnedFrequencyRevision` | integer or `null` | Change token for that VFO's pin list; changes on add, remove, reorder and callsign edit. `null` when the list cannot be identified. |

The pin fields are derived from the application's existing MAIN/SUB lists and
radio state, even when PINS is inactive. They refer to the current transmit VFO,
not both lists combined. When multiple entries match both frequency and mode,
the first in UI order wins. The change token is scoped to a VFO and application
run; compare it for equality only, and do not assume it increases across VFO
switches or restarts. On disconnect, the selected flag is false and the other
four fields are null. On reconnect they are populated as the transmit VFO,
frequency and mode become known. A known list may have count 0 even while the
frequency or mode is still unknown.

For the frequency fallback, MHz is represented exactly to the nearest hertz,
using a decimal point and no trailing zeroes or unit, e.g. `"3.7395"`,
`"14.23"`, `"145.5"` or `"7"`. It is independent of the application's locale.
`pinnedCallSign` retains its callsign-only meaning and remains `null` in this
case; clients can use `pinnedFrequencySelected` to distinguish an empty
callsign from no matching pin.

`null` means unknown, not zero or OFF. NB, DNR and D-LEVEL are `null` until
their existing CAT readings have arrived and can become `null` when the
application invalidates a reading or a read fails. NB and DNR use the
application's MAIN (`NL0`/`RL0`) controls; D-LEVEL follows its existing
`SS04` control and is not exposed as separate MAIN/SUB values.

PROC state is initially `null` and is cleared on CAT disconnect. After each
connection, FTX1Control reads `PL;` and `PR0;` once, and publishes the
answers as they arrive, including to already connected clients. Subsequent
`PLnnn;` and `PR0n;` Auto Information frames update the same fields, without
periodic polling. The `PR1` equalizer selector is unrelated. A successful
encoder write for levels 1–100 updates the model; it is not a CAT readback
confirmation. Turning PROC off sends `PR00;` and queries `PR0;`; zero is
accepted only when the radio reports `PR00`. The radio can reject `PL;` while
PROC is off. The write command follows the observed
switch value; the cited manual describes a different set-command encoding.
The `PR00`/`PR01` mapping follows observed radio reports when the processor
level crossed between OFF and 1; it differs from the cited manual, which
describes `PR01` as OFF and `PR02` as ON. `PR02` remains accepted as ON.
`processorLevel: 0` is a real OFF value, not an unknown value. Clients must
not infer either field from the other or assume a retained level while OFF.

MIC GAIN is initially `null` and is cleared on CAT disconnect. FTX1Control
reads the actual value with `MG;` at connection and again when Encoder Override
`mic.gain` is activated. It writes one-step changes as `MGnnn;`, clamped to
`000`–`100`; valid Auto Information `MGnnn` frames keep the state synchronized
with changes made on the radio. The value is also exposed while the override is
inactive so clients can show it in their controls.

AMC LEVEL and MIC EQ are initially unknown and are cleared on disconnect.
After each radio connection the application reads `AO;` and `PR1;` once,
then tracks `AOnnn;` and `PR1n;` Auto Information without periodic polling or
readback after SET. AMC is 1–100, never OFF; MIC EQ uses `PR10` for OFF and
`PR11` for ON, independently of PROC's `PR0` selector. This MIC EQ mapping
follows observed FTX-1 firmware and differs from the 2508-C CAT manual.
Encoder changes are
coalesced and bounded. If an expected AI confirmation is missing after a SET,
the value is invalidated and a diagnostic is reported rather than polling.

CLAR is tracked independently for MAIN and SUB. `clarMode` and `clarOffsetHz`
expose the radio-confirmed values for `transmitSide`, or `null` when unknown;
they are published even when no override is active. After each connection the
application reads `CF000;`, `CF001;`, `CF100;` and `CF101;` once. Thereafter
CF Auto Information updates the state without periodic reads or readback after
SET. Missing SET confirmation invalidates only the affected value and records
a diagnostic. The offset is not a base VFO frequency.

DNF and AGC are initially unknown and are cleared on disconnect. The
application reads `BC0;`/`BC1;` and the selected receiver's `GT0;` or `GT1;`
after connection, refreshes affected values after frequency or mode changes,
and refreshes the selected receiver on a side change. CAT Auto Information
updates DNF and AGC without periodic `BC` or `GT` polling. AGC is read only on
the selected receiver: some radio modes do not respond to `GT` on an inactive
receiver. If a DNF or AGC query receives no response,
the setting is treated as unavailable in that receiver's current context,
not as OFF or as a connection error. Further reads in the same context are
delayed for 30 seconds; a frequency or mode change, or selecting the receiver
again, permits an earlier attempt. Other communication errors are still reported.
The three CAT AGC AUTO responses (4, 5 and 6) all become `AUTO`; writes use
only 0–4. An unavailable or failed read leaves the corresponding value unknown.

For example:

```json
{"type":"state.changed","protocolVersion":"1.0","data":{"processorLevel":53,"processorEnabled":true}}
```

The current application model represents NB/DNR OFF as level 0, not as a
separate switch plus a retained nonzero setting. The enabled fields are
derived from the reported level. A retained level while OFF is not available
from this model and must not be inferred by the client.

AF values follow the existing UI model and CAT audio-gain updates. RF gain
and squelch are initially `null` for each side, including after reconnect,
until a valid CAT reading or Auto Information frame arrives. The application
reads `RG0;`, `RG1;`, `SQ0;`, and `SQ1;` after connecting, and refreshes the
affected side after frequency, mode, VFO/memory or VFO-swap changes using
the existing debounced refresh. It also accepts `RG` and `SQ` Auto
Information frames for physical-panel changes. As documented in the Yaesu
CAT manual, the side digit is 0 for MAIN and 1 for SUB, and the raw level is
000–255. No periodic polling is added.

An encoder adjustment is published optimistically, before its CAT write
completes; if that write fails, the affected value becomes `null` unless a
newer update superseded it. Later CAT readings can correct it. Thus only
`txPowerWatts` has the explicit confirmation semantics described above.

These fields describe the configured RF transmit power in watts. They are
distinct from the instantaneous output power (`PO`) meter, which is not part
of version 1.

When a confirmed state value changes, the server broadcasts `state.changed` to
all synchronized clients. Its `data` contains only changed fields, using the
same names and meanings as the full state:

```json
{
  "type": "state.changed",
  "protocolVersion": "1.0",
  "data": {
    "txPowerWatts": 25
  }
}
```

For example, a confirmed SPLIT change is broadcast as:

```json
{
  "type": "state.changed",
  "protocolVersion": "1.0",
  "data": {
    "split": true
  }
}
```

After `vfo.swap`, changed CAT-confirmed VFO values are included in this same
notification:

```json
{
  "type": "state.changed",
  "protocolVersion": "1.0",
  "data": {
    "mainVfo": {
      "frequencyHz": 145500000,
      "modeCode": "2",
      "isMemoryMode": false
    },
    "subVfo": {
      "frequencyHz": 7100000,
      "modeCode": "C",
      "isMemoryMode": false
    }
  }
}
```

Notifications describe observed, confirmed application/radio state, not a
client's requested value, except for the model-backed controls and writes
described above. Changes in those models are broadcast regardless of the
active encoder override. CAT auto-information frames update NB, DNR, D-LEVEL,
PROC and receiver-filter state when the radio reports them. Filter state is
also read during connection initialization. UI and encoder changes use the
same model notifications.
No additional periodic CAT polling is performed. Therefore a physical change
is visible when the radio reports it or an existing refresh reads it, not
necessarily immediately if the radio sends no applicable frame.
Clients should replace each top-level field present in `state.changed.data`,
including `null` and zero, and retain all fields not present. For example:

For example, after a pin list and selection change:

```json
{
  "type": "state.changed",
  "protocolVersion": "1.0",
  "data": {
    "pinnedCallSign": "K1ABC",
    "pinnedFrequencyValue": "K1ABC",
    "pinnedFrequencySelected": true,
    "pinnedFrequencyCount": 3,
    "pinnedFrequencyRevision": 4
  }
}
```

Frequency/mode changes from the radio, UI or encoder and edits to pins use the
same state notifications; reconnecting clients receive the full current
state. The token also signals list edits that do not change the selected
callsign or count. No additional periodic CAT polling is introduced.

When a selected pin has no callsign, a change notification can contain:

```json
{
  "type": "state.changed",
  "protocolVersion": "1.0",
  "data": {
    "pinnedFrequencyValue": "3.7395",
    "pinnedFrequencySelected": true,
    "pinnedFrequencyCount": 1,
    "pinnedFrequencyRevision": 4
  }
}
```

For an empty list, an observed notification is:

```json
{
  "type": "state.changed",
  "protocolVersion": "1.0",
  "data": {
    "pinnedCallSign": null,
    "pinnedFrequencyValue": null,
    "pinnedFrequencySelected": false,
    "pinnedFrequencyCount": 0,
    "pinnedFrequencyRevision": 3
  }
}
```

For example:

```json
{
  "type": "state.changed",
  "protocolVersion": "1.0",
  "data": {
    "noiseBlankerLevel": 0,
    "noiseBlankerEnabled": false,
    "dLevel": 0.0
  }
}
```

## 5. Client messages and available operations

After `hello.ack`, clients may send:

The CAT commands used by these operations follow Yaesu's [FTX-1 Series CAT
Operation Reference Manual (2508-C)](https://www.yaesu.com/Files/4CB893D7-1018-01AF-FA97E9E9AD48B50C/FTX-1_CAT_OM_ENG_2508-C.pdf):
`ST;` reads SPLIT, `ST0;`/`ST1;` set it, and `SV;` swaps MAIN and SUB.

### 5.1 Read current state

```json
{
  "type": "get.state",
  "protocolVersion": "1.0",
  "requestId": "state-1"
}
```

The response is a `response` with `success: true` and a full state in
`data`, using the same fields as the initial `state` message.

### 5.2 Read current SPLIT state

```json
{
  "type": "get.split",
  "protocolVersion": "1.0",
  "requestId": "split-read-1"
}
```

The server reads `ST;` from the radio and returns the confirmed value:

```json
{
  "type": "response",
  "protocolVersion": "1.0",
  "requestId": "split-read-1",
  "success": true,
  "data": {
    "split": true
  }
}
```

If the radio is disconnected or the CAT read fails, the request returns an
error instead of returning a cached value as current. At connection startup the
server enables CAT Auto Information and reads `ST;` once; subsequent unsolicited
`ST0;` and `ST1;` frames update `split` and are broadcast as `state.changed`.
There is no periodic SPLIT polling. Explicit `get.split` and SPLIT commands still
perform their documented CAT reads.

### 5.3 Swap MAIN and SUB

The separate `trx.side.toggle` command switches only the transmit side:

```json
{"type":"command","protocolVersion":"1.0","requestId":"trx-1","command":"trx.side.toggle"}
```

It
reads `FT;` and the transmit status (`RI0;`) inside the serialized CAT queue,
rejects changes while transmitting (`radio_transmitting`), writes the opposite
`FT0;` or `FT1;`, and confirms it with `FT;`. A successful `command.result`
contains `data.transmitSide`; a mismatched readback fails with
`transmit_side_not_applied`. Initial and unsolicited CAT `FT` reports update
`transmitSide` through the usual state snapshots and `state.changed` messages.
It does not swap frequencies or modify receiver selection or mode.

```json
{
  "type": "command",
  "protocolVersion": "1.0",
  "requestId": "swap-1",
  "command": "vfo.swap"
}
```

The command has no parameters. The server sends CAT `SV;`, then waits up to
two seconds for valid `IF` and `OI` Auto Information frames from both VFOs.
It applies the reported VFO state before completing the operation, without
sending follow-up CAT queries during the swap. Missing confirmation returns
`confirmation_timeout`; received state updates are not discarded.
An accepted command first receives:

```json
{
  "type": "response",
  "protocolVersion": "1.0",
  "requestId": "swap-1",
  "success": true,
  "data": {
    "status": "accepted"
  }
}
```

When the radio has returned the refreshed VFO state, the terminal result is:

```json
{
  "type": "command.result",
  "protocolVersion": "1.0",
  "requestId": "swap-1",
  "success": true,
  "data": {
    "mainSubSwapped": true
  }
}
```

The server broadcasts changed `mainVfo` and `subVfo` values in `state.changed`
to every connected client. A failed CAT write or readback produces an
unsuccessful `command.result`; the application does not report a successful
swap based only on a local model update.

### 5.4 Set or toggle SPLIT

`split.set` takes a JSON boolean `value`:

```json
{
  "type": "command",
  "protocolVersion": "1.0",
  "requestId": "split-set-1",
  "command": "split.set",
  "value": true
}
```

`split.toggle` takes no value and is based on the latest confirmed radio state:

```json
{
  "type": "command",
  "protocolVersion": "1.0",
  "requestId": "split-toggle-1",
  "command": "split.toggle"
}
```

The server sends `ST1;` or `ST0;` as appropriate, then verifies execution with
`ST;`. Accepted operations receive a `response` with `data.status` equal to
`"accepted"`, followed by one terminal `command.result`:

```json
{
  "type": "command.result",
  "protocolVersion": "1.0",
  "requestId": "split-set-1",
  "success": true,
  "data": {
    "split": true
  }
}
```

The verified state is also sent in `state.changed` to all synchronized clients
whenever it differs from the previous confirmed state, including changes made
directly on the radio. A mismatch between requested and read-back state returns
`split_not_applied` and includes the actual `data.split`. No operation is queued
while disconnected.

### 5.4.1 Quick NOTCH, CONTOUR and DNF toggles

The filter toggle commands take no value and switch the current filter state:

```json
{"type":"command","protocolVersion":"1.0","requestId":"notch-toggle-1","command":"filter.notch.toggle"}
{"type":"command","protocolVersion":"1.0","requestId":"contour-toggle-1","command":"filter.contour.toggle"}
{"type":"command","protocolVersion":"1.0","requestId":"dnf-toggle-1","command":"filter.dnf.toggle"}
```

Turning a filter on restores its retained position, or uses the first valid
position (10 Hz) when no position is known. Turning it off leaves the radio's
stored position untouched. Both commands use the synchronized active-VFO model,
the serialized CAT operation path, and publish filter state changes to all
connected clients.
DNF uses `BC` independently of those filters. It requires a known DNF state,
reads the active receiver before toggling, and confirms the result by readback.
If the setting becomes unavailable during a command, the command returns
`function_unavailable`. If the write was sent but readback was unavailable,
the response indicates that the change could not be confirmed.

### Filter resets

The following idempotent commands operate on the same active MAIN/SUB receiver
as encoder filter adjustments. They do not change the encoder override.

```json
{"type":"command","protocolVersion":"1.0","requestId":"shift-reset","command":"filter.shift.reset"}
{"type":"command","protocolVersion":"1.0","requestId":"width-reset","command":"filter.width.reset"}
{"type":"command","protocolVersion":"1.0","requestId":"notch-off","command":"filter.notch.off"}
{"type":"command","protocolVersion":"1.0","requestId":"contour-off","command":"filter.contour.off"}
```

SHIFT is set to 0 Hz; WIDTH uses the current mode's default; NOTCH and CONTOUR
are explicitly switched off without changing their retained positions. The
application waits at least 50 ms after the CAT write, reads only the changed
parameter, publishes the read-back state and reports `filter_not_applied` on a
mismatch. A failed write or a failed read of that parameter is reported as a
communication error; unrelated filter parameters are not queried. Auto
Information continues to update the receiver state independently. A receiver or
mode change can supersede an operation; an unavailable or undocumented WIDTH
mode is rejected with `function_unavailable`.

The WIDTH defaults below use CAT `SH` code 00 where the radio supports the
mode-dependent default and the documented fixed code otherwise. The
[FTX-1 CAT reference](https://www.yaesu.com/Files/4CB893D7-1018-01AF-FA97E9E9AD48B50C/FTX-1_CAT_OM_ENG_2508-C.pdf)
Table 5 defines the valid codes; the FTX-1 Operating Manual, page 35, gives the
adjustable-mode defaults.

| Mode | Default width | CAT code |
|---|---:|---:|
| LSB, USB | 3000 Hz | 00 |
| CW-L, CW-U, RTTY-L, RTTY-U | 500 Hz | 00 |
| DATA-L, DATA-U, PSK | 3200 Hz | 00 |
| AM-N | 6000 Hz (fixed) | 01 |
| AM, FM-N, DATA-FM-N | 9000 Hz (fixed) | 02 |
| FM, DATA-FM | 16000 Hz (fixed) | 03 |
| C4FM-DN, C4FM-VW | unavailable: CAT SH is not documented | — |

### 5.4.2 MIC EQ toggle

`mic.eq.toggle` takes no value and toggles the global microphone equalizer
only when its state is known. Completion acknowledges the CAT write; the
displayed state changes only upon a valid `PR1` Auto Information frame. A
subsequent toggle is rejected while confirmation is outstanding. This command
does not change PROC or individual equalizer bands.

### 5.4.3 ANT TUNE

`antenna.tune` takes no value and requests one antenna-tuning operation:

```json
{"type":"command","protocolVersion":"1.0","requestId":"antenna-tune-1","command":"antenna.tune"}
```

The command is available only while connected, not transmitting, and with a
known positive transmit-VFO frequency at or below 30 MHz. It uses the same
guarded CAT operation path as the application's ANT TUNE button and sends
CAT `AC103;`.
Accepted commands receive a `response` with `data.status` equal to `"accepted"`
and then a terminal `command.result`. There is no tuning-state polling.

### 5.5 Set configured transmit power

```json
{
  "type": "command",
  "protocolVersion": "1.0",
  "requestId": "power-1",
  "command": "tx.power.set",
  "value": 25
}
```

`value` is an integer number of watts. The supported range is 5–100 W, further
restricted by the radio's current band, mode, configuration, and reported
power limits. Values are not restricted to UI presets. The application applies
the same validation and safety checks as its existing power control; it does
not queue a command while the radio is disconnected.

Acceptance and radio confirmation are separate events. An accepted command
receives:

```json
{
  "type": "response",
  "protocolVersion": "1.0",
  "requestId": "power-1",
  "success": true,
  "data": {
    "status": "accepted"
  }
}
```

Acceptance means the application accepted the request for immediate execution;
it is not confirmation that the radio changed its setting. After the CAT
readback, the server sends exactly one terminal `command.result` for the
request:

```json
{
  "type": "command.result",
  "protocolVersion": "1.0",
  "requestId": "power-1",
  "success": true,
  "data": {
    "txPowerWatts": 25
  }
}
```

The result is successful only when CAT readback confirms the requested value.
If the radio reports another value, the result fails with `power_not_applied`
and includes the confirmed `txPowerWatts` in `data`. A corresponding
`state.changed` notification is broadcast whenever the actual confirmed power
changes, including when a command fails to set the requested value.

### 5.6 Heartbeat

Clients must send a `ping` at least once every 20 seconds, including while
otherwise idle:

```json
{
  "type": "ping",
  "protocolVersion": "1.0",
  "requestId": "heartbeat-1"
}
```

The server replies with `pong`, echoing `requestId`. If no valid client message
is received for 60 seconds, the server closes the connection. The WebSocket
transport may additionally use protocol-level keepalive frames. Heartbeats are
not reflected in the radio state and need not be logged by clients.

## 6. Errors

An unsuccessful command or operation uses the common error envelope above.
Version 1 error codes are:

| Code | Meaning |
| --- | --- |
| `invalid_message` | Malformed JSON, non-object JSON, or invalid message shape. |
| `invalid_request` | Missing/invalid request ID or required field. |
| `unsupported_version` | The protocol version is missing or unsupported. |
| `unsupported_message` | Message type is not defined by this protocol. |
| `unsupported_command` | Command name is not supported. |
| `invalid_value` | A value has an invalid type/range, or power is outside the 5–100 W protocol range. |
| `radio_disconnected` | No radio connection exists; the CAT operation was not queued or read. |
| `power_limit_exceeded` | Value exceeds the currently applicable radio limit or required limit data is unavailable. |
| `radio_busy` | The existing application control path cannot safely start the operation now. |
| `radio_transmitting` | The transmit side cannot be changed while transmitting. |
| `function_unavailable` | The requested command is not available for the current radio state. |
| `antenna_tune_failed` | The antenna-tuning CAT operation failed. |
| `radio_communication_error` | CAT communication failed while setting or reading radio state. |
| `confirmation_timeout` | CAT did not return the required command confirmation or VFO refresh in time. |
| `power_not_applied` | CAT readback succeeded but reported a different configured power. |
| `split_not_applied` | CAT readback succeeded but reported a different SPLIT state than requested. |
| `transmit_side_not_applied` | CAT readback reported a different transmit side than requested. |

Malformed messages after synchronization receive `invalid_message` when
possible. Clients that send an invalid initial handshake, binary messages, or
repeated malformed messages may be disconnected. Unexpected connection loss
has no synthetic success response; clients should discard pending operations,
reconnect, repeat `hello`, and use the new full state snapshot before issuing
further commands. A client must not automatically retry a command unless its
application is prepared for the setting to be applied again.

## 7. Physical units and value semantics

* `txPowerWatts` and `maxTxPowerWatts`: whole watts (W), configured RF transmit
  power, not measured output power.
* `value` in `tx.power.set`: whole watts (W).
* `radioConnected`: boolean.
* `split`: boolean.
* `mainVfo.frequencyHz` and `subVfo.frequencyHz`: whole hertz (Hz).
* `mainVfo.modeCode` and `subVfo.modeCode`: CAT mode-code strings.

## 8. Tymczasowe przypisanie enkodera

Polecenie `encoder.override.set` aktywuje jedną funkcję głównego enkodera na
konfigurowany czas (domyślnie 3 sekundy, zakres 1–10 sekund):

Ponowne wysłanie `encoder.override.set` dla aktualnie aktywnej funkcji wyłącza
przypisanie. Wysłanie innej funkcji przełącza przypisanie i rozpoczyna jej
timeout od początku. Odpowiedź po wyłączeniu zawiera `data.status: "cleared"`;
stan `state.changed` odzwierciedla aktualne przypisanie.

```json
{
  "type": "command",
  "protocolVersion": "1.0",
  "requestId": "override-1",
  "command": "encoder.override.set",
  "value": "main.volume"
}
```

Dostępne identyfikatory to `tx.power`, `main.volume`, `sub.volume`,
`main.rfGain`, `sub.rfGain`, `main.squelch`, `sub.squelch`, `nb.level`,
`dnr.level`, `dLevel`, `proc.level` i `pinnedFrequency.select`.

`proc.level` (PROC) reguluje poziom procesora mowy o jeden krok na impuls,
w zakresie 0–100, bez zawijania. Wartość 0 wyłącza procesor, a przejście
z 0 na 1 go włącza, tak jak pokrętło radia. Funkcja jest dostępna przy
połączonym radiu, znanym poziomie 0–100 i trybie nadawczego VFO LSB/USB,
niezależnie od ostatniej odpowiedzi `PR`. W pozostałych przypadkach `available`
wynosi `false`, a aktywne przypisanie jest anulowane. Poziomy 1–100 są
ustawiane komendą `PL`; wyłączenie używa `PR00;` i potwierdzenia stanu przez `PR0;`, ponieważ
radio odrzuciło `PL000;`, a `PR01;` włączyło procesor. `PR00;` wynika z
zaobserwowanego stanu wyłączenia, nie z kodowania opisanego w instrukcji.
Szybkie obroty są łączone w krótkie serie przed
zapisem. Utrata dostępności anuluje oczekującą regulację.

Przypisanie `tx.power` wybiera kolejno 5, 10, 15, 20, 25, 30, 50 i 100 W,
pomijając pozycje niedostępne przy aktualnym limicie mocy. Polecenie
`tx.power.set` nadal przyjmuje dowolne wartości z dozwolonego zakresu.

`pinnedFrequency.select` (PINS) przełącza przypięcia bieżącego VFO nadawczego
w kolejności widocznej w aplikacji: w prawo następna pozycja, w lewo poprzednia,
z zawijaniem na obu końcach. Z częstotliwości/emisji bez pasującego przypięcia
pierwszy krok wybiera odpowiednio pierwszą lub ostatnią pozycję. Jedno
przypięcie jest wybierane niezależnie od kierunku, a pusta lista nie zmienia
ustawień radia. Sama aktywacja niczego nie przestraja. Przywracanie używa tej
samej kolejki i mechanizmu częstotliwości oraz emisji co przyciski przypięć;
już ustawiona pozycja nie powoduje zbędnego zapisu CAT. Zachowane są ograniczenia
strojenia enkodera (w tym nadawanie, tryb pamięci i blokady). Szybkie kroki
są łączone w kolejce; usunięta pozycja nie zostanie wysłana, jeśli jej zapis
jeszcze nie rozpoczął się. Wygaśnięcie nie przywraca poprzedniej częstotliwości.
Funkcja jest dostępna, gdy radio jest połączone i znany jest VFO nadawczy,
również przy pustej liście; dostępność nie gwarantuje możliwości strojenia
w danej chwili.

Przykładowe polecenie i odpowiedź:

```json
{"type":"command","protocolVersion":"1.0","requestId":"override-pins","command":"encoder.override.set","value":"pinnedFrequency.select"}
```

```json
{"type":"response","protocolVersion":"1.0","requestId":"override-pins","success":true,"data":{"status":"active","function":"pinnedFrequency.select"}}
```

Ponowne naciśnięcie przycisku dla tej samej funkcji zwraca:

```json
{"type":"response","protocolVersion":"1.0","requestId":"override-pins","success":true,"data":{"status":"cleared"}}
```

Powiadomienie o aktywnym przypisaniu (kolejność odpowiedzi i powiadomienia
nie jest gwarantowana):

```json
{"type":"state.changed","protocolVersion":"1.0","data":{"encoder":{"overrideActive":true,"overrideFunction":"pinnedFrequency.select","overrideTimeoutSeconds":3}}}
```

Poprawne polecenie zwraca `success: true` i stan:

```json
{
  "type": "response",
  "protocolVersion": "1.0",
  "requestId": "override-1",
  "success": true,
  "data": {
    "status": "active",
    "function": "main.volume"
  }
}
```

Polecenie anulowania:

```json
{
  "type": "command",
  "protocolVersion": "1.0",
  "requestId": "override-2",
  "command": "encoder.override.clear"
}
```

Klient może odczytać aktualne przypisanie:

```json
{
  "type": "get.encoderOverride",
  "protocolVersion": "1.0",
  "requestId": "override-read"
}
```

Dynamiczne wykrywanie funkcji:

```json
{
  "type": "get.encoderFunctions",
  "protocolVersion": "1.0",
  "requestId": "functions-1"
}
```

Odpowiedź zawiera stabilny `id`, nazwę `name`, krótką nazwę `shortName`,
kategorię `category`, bieżącą dostępność `available`, nazwę pola pełnego
stanu `parameter`, jednostkę `unit` albo `null`, oraz nazwę pola stanu
włączenia `enabledParameter` albo `null`. Opcjonalne `secondaryParameter`
wskazuje drugą wartość modelu do prezentacji. CONTOUR udostępnia w ten sposób
niezależny poziom w dB, gdy jest znany. Opcjonalne `presentation` opisuje
prezentację, nie zmieniając surowej wartości stanu. Ścieżki są nazwami pól bezpośrednio
w `state.data` lub `get.state.data`; w `state.changed.data` pola występują
tylko po zmianie. Klient może odczytywać wartość dowolnej funkcji według
`parameter`, bez rozpoznawania jej identyfikatora. Wartość może być liczbą,
tekstem lub `null`; PINS wskazuje tekstowe `pinnedFrequencyValue`, bez jednostki.
`pinnedFrequencySelected` odróżnia brak znaku od braku pasującego przypięcia.
`available` dotyczy
możliwości aktywacji funkcji w chwili odczytu listy, nie gwarantuje
potwierdzenia wartości. Po zmianie połączenia lub dostępności odczytaj listę
ponownie. Dla PROC ponów odczyt również po zmianie znanego poziomu lub trybu
VFO: sama zmiana `available`
nie jest osobnym powiadomieniem. Aktywne przypisanie ustala się porównując `id` z
`encoder.overrideFunction` przy `encoder.overrideActive: true`; stan
przypisania jest publikowany w `state.changed`.

Dla RF GAIN i SQUELCH `presentation` zawiera `rawMinimum: 0`,
`rawMaximum: 255`, `format: "percent"`, `unit: "%"`, `direction:
"ascending"`. Przy `ascending` oblicz procent jako `100 * (value -
rawMinimum) / (rawMaximum - rawMinimum)`; dla prezentacji całkowitej
zaokrąglij do najbliższego procentu. `null` pozostaje nieznane, nie 0%.
`unit` na poziomie funkcji nadal jest `null`: surowa wartość nie jest
procentem, `%` dotyczy tylko przeliczonej prezentacji. PROC używa tych samych
metadanych prezentacji, ale z zakresem surowym 0–100 (0 oznacza OFF).
Pozostałe funkcje mają obecnie `presentation: null`. `available` dla czterech
funkcji RF/SQUELCH jest `false`, dopóki właściwy odczyt nie jest znany. WIDTH,
SHIFT, NOTCH i CONTOUR są dostępne tylko wtedy, gdy znane są nadające VFO, tryb
emisji i zsynchronizowany stan filtrów. WIDTH przechodzi po mapowanych dla trybu
szerokościach CAT (nie po liniowym zakresie liczbowym); SHIFT zmienia się co
20 Hz w zakresie ±1200 Hz. NOTCH i CONTOUR używają kroków 10 Hz w zakresie
10–3200 Hz; `0` i `enabledParameter: false` oznaczają OFF.
`agc.mode` jest dostępne, gdy znany jest stan AGC aktywnego VFO. Enkoder
przechodzi kolejno przez OFF, FAST, MID, SLOW i AUTO, zatrzymując się na
końcach zakresu i używając podstawowego dzielnika enkodera. Stan i zmiany są
potwierdzane odczytem CAT.

`clar.mode` wybiera OFF, RX, TX i RX/TX bez zawijania. `clar.offset`
zmienia przesunięcie o 10 Hz na krok i ogranicza regulację do ±9990 Hz.
Obie funkcje używają podstawowego dzielnika i dotyczą wybranej strony.
Ustawienie trybu i przesunięcia są niezależne. Według instrukcji CAT 2508-C,
str. 8, pole CF dopuszcza 0000–9999 Hz; pola informacyjne VFO opisują
zakres 0000–9990 Hz. Odczyt spoza zakresu regulacji jest pokazywany bez
zmiany, a kolejne ustawienia są ograniczane do zakresu użytkowego.

Przykładowa pełna odpowiedź podczas połączenia:

```json
{
  "type": "response",
  "protocolVersion": "1.0",
  "requestId": "functions-1",
  "success": true,
  "data": {
    "functions": [
      {"id":"tx.power","name":"Transmit power","category":"Transmit","available":true,"parameter":"txPowerWatts","shortName":"TX POWER","unit":"W","enabledParameter":null,"presentation":null},
      {"id":"main.volume","name":"MAIN volume","category":"Audio","available":true,"parameter":"mainVolumeLevel","shortName":"AF MAIN","unit":null,"enabledParameter":null,"presentation":null},
      {"id":"sub.volume","name":"SUB volume","category":"Audio","available":true,"parameter":"subVolumeLevel","shortName":"AF SUB","unit":null,"enabledParameter":null,"presentation":null},
      {"id":"main.rfGain","name":"RF gain MAIN","category":"Receiver","available":true,"parameter":"mainRfGainLevel","shortName":"RF MAIN","unit":null,"enabledParameter":null,"presentation":{"rawMinimum":0,"rawMaximum":255,"format":"percent","unit":"%","direction":"ascending"}},
      {"id":"sub.rfGain","name":"RF gain SUB","category":"Receiver","available":true,"parameter":"subRfGainLevel","shortName":"RF SUB","unit":null,"enabledParameter":null,"presentation":{"rawMinimum":0,"rawMaximum":255,"format":"percent","unit":"%","direction":"ascending"}},
      {"id":"main.squelch","name":"Squelch MAIN","category":"Receiver","available":true,"parameter":"mainSquelchLevel","shortName":"SQL MAIN","unit":null,"enabledParameter":null,"presentation":{"rawMinimum":0,"rawMaximum":255,"format":"percent","unit":"%","direction":"ascending"}},
      {"id":"sub.squelch","name":"Squelch SUB","category":"Receiver","available":true,"parameter":"subSquelchLevel","shortName":"SQL SUB","unit":null,"enabledParameter":null,"presentation":{"rawMinimum":0,"rawMaximum":255,"format":"percent","unit":"%","direction":"ascending"}},
      {"id":"nb.level","name":"Noise blanker level","category":"Noise reduction","available":true,"parameter":"noiseBlankerLevel","shortName":"NB","unit":null,"enabledParameter":"noiseBlankerEnabled","presentation":null},
      {"id":"dnr.level","name":"Digital noise reduction level","category":"Noise reduction","available":true,"parameter":"digitalNoiseReductionLevel","shortName":"DNR","unit":null,"enabledParameter":"digitalNoiseReductionEnabled","presentation":null},
      {"id":"dLevel","name":"D-LEVEL","category":"Receiver","available":true,"parameter":"dLevel","shortName":"D-LEVEL","unit":"dB","enabledParameter":null,"presentation":null},
      {"id":"proc.level","name":"Speech Processor Level","category":"Encoder Override","available":true,"parameter":"processorLevel","shortName":"PROC","unit":null,"enabledParameter":"processorEnabled","presentation":{"rawMinimum":0,"rawMaximum":100,"format":"percent","unit":"%","direction":"ascending"}},
      {"id":"mic.gain","name":"MIC GAIN","category":"Encoder Override","available":true,"parameter":"microphoneGainLevel","shortName":"MIC GAIN","unit":null,"enabledParameter":null,"presentation":{"rawMinimum":0,"rawMaximum":100,"format":"percent","unit":"%","direction":"ascending"}},
      {"id":"amc.level","name":"AMC LEVEL","category":"Encoder Override","available":true,"parameter":"amcLevel","shortName":"AMC LEVEL","unit":null,"enabledParameter":null,"presentation":null},
      {"id":"agc.mode","name":"AGC","category":"Encoder Override","available":true,"parameter":"agcMode","shortName":"AGC","unit":null,"enabledParameter":null,"presentation":null},
      {"id":"clar.mode","name":"CLAR MODE","category":"Encoder Override","available":true,"parameter":"clarMode","shortName":"CLAR MODE","unit":null,"enabledParameter":null,"presentation":null},
      {"id":"clar.offset","name":"CLAR OFFSET","category":"Encoder Override","available":true,"parameter":"clarOffsetHz","shortName":"CLAR OFFSET","unit":"Hz","enabledParameter":null,"presentation":null},
      {"id":"filter.width","name":"Filter bandwidth","category":"Encoder Override","available":true,"parameter":"filterWidthHz","shortName":"WIDTH","unit":"Hz","enabledParameter":null,"presentation":null},
      {"id":"filter.shift","name":"Filter shift","category":"Encoder Override","available":true,"parameter":"filterShiftHz","shortName":"SHIFT","unit":"Hz","enabledParameter":null,"presentation":null},
      {"id":"filter.notch","name":"Manual NOTCH position","category":"Encoder Override","available":true,"parameter":"notchPositionHz","shortName":"NOTCH","unit":"Hz","enabledParameter":"notchEnabled","presentation":null},
      {"id":"filter.contour","name":"CONTOUR position","category":"Encoder Override","available":true,"parameter":"contourPositionHz","shortName":"CNTR","unit":"Hz","enabledParameter":"contourEnabled","secondaryParameter":"contourLevelDb","presentation":null},
      {"id":"pinnedFrequency.select","name":"Pinned Frequency Selection","category":"Encoder Override","available":true,"parameter":"pinnedFrequencyValue","shortName":"PINS","unit":null,"enabledParameter":null,"presentation":null}
    ]
  }
}
```

Pełny stan i odpowiedź `get.state` zawierają sekcję:

```json
{
  "encoder": {
    "overrideActive": true,
    "overrideFunction": "main.volume",
    "overrideTimeoutSeconds": 3
  }
}
```

Aktywacja, zastąpienie, anulowanie i automatyczne wygaszenie są publikowane jako
`state.changed` do wszystkich klientów. Każdy obrót obsłużony przez tymczasową
funkcję resetuje timer; obroty obsłużone przez modyfikatory klawiaturowe nie
resetują go. Istniejące przypisania modyfikatorów mają najwyższy priorytet,
następnie aktywne przypisanie tymczasowe, a na końcu strojenie częstotliwości.

Rozłączenie klienta WebSocket nie usuwa przypisania. Tymczasowe przypisanie jest
anulowane natychmiast po utracie połączenia radia, odłączeniu enkodera oraz po
automatycznym wygaśnięciu. Nie jest przywracane po restarcie aplikacji i nie jest
zapisywane w konfiguracji.

Dodatkowe kody błędów:

| Code | Meaning |
| --- | --- |
| `invalid_value` | Nieznany lub niepoprawny identyfikator funkcji. |
| `function_unavailable` | Funkcja nie jest obecnie dostępna dla podłączonego radia. |

All numeric power values are JSON integers, not numeric strings or floating
point values. `null` means unknown/not available, not zero.

## 9. Complete example

The following is the logical message order on one WebSocket connection. Each
JSON object is a separate WebSocket text message.

Client:

```json
{"type":"hello","protocolVersion":"1.0","client":{"name":"Desk controller","version":"1.0"}}
```

Server:

```json
{"type":"hello.ack","protocolVersion":"1.0","sessionId":"54ee7faf-3933-45dd-8ac2-cf408464b8ad"}
{"type":"state","protocolVersion":"1.0","data":{"radioConnected":true,"txPowerWatts":20,"maxTxPowerWatts":50,"encoder":{"overrideActive":false,"overrideFunction":null,"overrideTimeoutSeconds":3},"split":false,"mainVfo":{"frequencyHz":7100000,"modeCode":"2","isMemoryMode":false},"subVfo":{"frequencyHz":145500000,"modeCode":"2","isMemoryMode":false},"mainVolumeLevel":120,"subVolumeLevel":90,"mainRfGainLevel":128,"subRfGainLevel":128,"mainSquelchLevel":128,"subSquelchLevel":128,"noiseBlankerLevel":0,"noiseBlankerEnabled":false,"digitalNoiseReductionLevel":4,"digitalNoiseReductionEnabled":true,"dLevel":-2.5,"pinnedCallSign":null,"pinnedFrequencySelected":false,"pinnedFrequencyCount":0,"pinnedFrequencyRevision":0,"pinnedFrequencyValue":null,"processorLevel":53,"processorEnabled":true,"microphoneGainLevel":42}}
```

Client:

```json
{"type":"command","protocolVersion":"1.0","requestId":"set-25","command":"tx.power.set","value":25}
```

Server:

```json
{"type":"response","protocolVersion":"1.0","requestId":"set-25","success":true,"data":{"status":"accepted"}}
{"type":"state.changed","protocolVersion":"1.0","data":{"txPowerWatts":25}}
{"type":"command.result","protocolVersion":"1.0","requestId":"set-25","success":true,"data":{"txPowerWatts":25}}
```

The state notification may arrive before or after the terminal command result.
Clients correlate the terminal result using `requestId` and independently
merge state notifications.

Heartbeat example:

```json
{"type":"ping","protocolVersion":"1.0","requestId":"hb-7"}
{"type":"pong","protocolVersion":"1.0","requestId":"hb-7"}
```

## 10. Compatibility and extension

Within protocol major version 1, existing fields keep their meaning and type.
Clients should ignore unknown object fields so that additive optional fields
can be introduced compatibly. Servers must continue to accept valid version
1.0 clients when adding optional fields or new command names. New operations
must have unique names, explicit validation, documented units, success and
error semantics, and tests; they must never create a generic CAT passthrough.
Changes that remove or reinterpret fields, message types, or command semantics
require a new major protocol version and an explicit handshake version.
