# FTX-1 CAT Control

FTX-1 CAT Control is a desktop control panel for the Yaesu FTX-1 transceiver.
It uses a serial CAT connection to display radio status and provide convenient
access to frequently used controls.

> **Work in progress:** This project is under active development. Features and
> behavior may change.

## Screenshot

![FTX-1 CAT Control panel](screenshots/ftx1-control-20261203.png)

## Features

- Connect to the radio over a detected Silicon Labs serial port, with selectable
  baud rate and a live CAT status log. File logging is optional; click a red
  status error to dismiss it.
- Monitor the MAIN and SUB VFO frequencies, modes, receive signal strength,
  and transmit/receive status.
- While connected, click either VFO frequency to enter nine digits in MHz; Enter
  fills remaining positions with zeros, while Escape or X cancels the change.
  The application reads the frequency back and reports a mismatch or CAT error.
  Frequency changes wait for confirmation; at most one latest change is queued.
  A mismatch or CAT error discards the queued change.
- A Universal Rotary Controller (VID `1209`, PID `0002`) tunes the current TRX
  VFO in 500 Hz increments per scaled encoder step. Hold Alt for 100 Hz
  increments; on Windows this also works when the application is not focused
  and does not intercept keyboard input. Connect or reconnect it at any time
  and use its CUSTOM profile. On connection the application sets the CUSTOM resolution divider to
  100 in device RAM, preserving the other settings and leaving Flash unchanged.
  Direction and acceleration settings still apply. Tuning is blocked during transmission,
  in memory mode, and while a TRX warning blocks the VFO.
- Adjust transmit power, D-LEVEL, noise blanker (NB), digital noise reduction
  (DNR), the function assigned to the FUNC knob, and the radio's dial tuning speed.
  The TRX VFO is blocked and shows a warning when DATA-U is selected and NB or DNR is enabled;
  close the warning until the TRX, its mode, or the NB/DNR levels change.
  If the radio rejects the FUNC read (`SF0;`), the current function is shown as
  unknown and the rejection is reported in CAT status; no FUNC setting is sent.
- View transmit meters for estimated output power and SWR, and ALC; select
  AVG or PEAK metering and request antenna tuning on supported frequencies.
- Select the radio's MAIN and SUB meters, adjust or mute each VFO's audio,
  and pin frequencies with their modes for quick recall.
- Associate callsigns with pinned frequencies and send a callsign to Log4OM 2
  using its remote control interface.
- Configure an HF transmit power warning for DATA-U mode, switch between
  English and Polish, keep the window on top, and power off the radio from the
  application. When configured power exceeds the warning limit on HF, the TRX
  VFO is blurred and blocked by a dismissible warning; it reappears if the
  power, limit, TRX VFO, or warning condition changes. If the NB/DNR warning is
  also active, it is shown first.

## HDMI LCD terminal

The application works with an HDMI LCD terminal project built around the
**Tang Nano 20K** FPGA board. Configure the terminal's serial port in
**Settings → Callsign and frequency display** to show the selected pinned
transmit VFO frequency and callsign on the terminal.
In the same settings, select separate colors for the initial letters, digits,
and final letters of the callsign, as well as a color for the frequency text.
Colors are saved and restored on reconnect.
When no callsign or Log4OM message is displayed, the terminal shows the current
amateur band (for example `40M` or `70CM`) and TRX frequency (for example
`7.100 000 MHz`). Outside a known band it shows `--`; an unavailable
frequency is shown as `-- MHz`. Band text and frequency colors are configured
separately. The band labels use the original terminal protocol.
The display is cleared on exit.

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

## Getting started

The application is built with Avalonia and .NET 10. CAT port discovery currently
requires Windows.

1. Install the .NET 10 SDK and the appropriate Silicon Labs USB serial driver.
2. Connect the FTX-1 to the computer and turn it on.
3. From the repository directory, run:

   ```sh
   dotnet run --project FTX1Control.csproj
   ```

4. Select the radio's detected serial port and matching baud rate, then select
   **Connect**. The language can be changed to English from the top bar.

The displayed output power and SWR readings are estimates; consult the radio
and suitable external instruments when accurate measurements are required.
