# OmniRig: audit and compatibility status

**This is an experimental build for controlled manual acceptance tests only.**
It is not production-ready or fully compatible with OmniRig. Registration is
available only from the application's per-user settings flow; it does not
write HKLM, and automated tests use randomized identities rather than the
original OmniRig CLSID, IID or LIBID. Do not enable it while the original
OmniRig server is running.

## Evidence and reference

- Source: [VE3NEA/OmniRig, commit e2f5d9ba](https://github.com/VE3NEA/OmniRig/tree/e2f5d9ba7f0d7a3563e49fa2f3de417bfc8c749f).
  Consulted `AutoApp.pas`, `AutoRig.pas`, `AutoPort.pas`, `CustRig.pas`,
  `RigObj.pas`, `Main.pas`, `OmniRig.ridl`, `OmniRig.tlb` and `OmniRig_TLB.pas`.
- Installed executable: product version `1.0.0.0`, **file version
  `1.20.0.285`**; the former alone is not the software release version.
  ProgID is `OmniRig.OmniRigX`; the 32-bit CLSID registration points to the
  installed executable. The installed type library is embedded in that file.
- Read-only `LoadTypeLibEx(REGKIND_NONE)` inspection compared the installed
  library and the repository TLB. Library and type attributes, implemented-type
  references, method and parameter names, DISPIDs, calling conventions,
  invocation kinds, vtable offsets, argument and return type descriptors,
  parameter flags and enum constants matched in x86 and x64 inspections. Default
  values, custom data, all dependencies, binary equality, proxy deployment and
  runtime behavior were **not** fully compared.
- OmniRig is consulted solely as an interoperability reference for the
  independently implemented COM contract and behavior. Repository `LICENSE`
  says MIT while the inspected Pascal files have MPL-2.0 headers. No original
  implementation, binary or TLB is copied or distributed here; their
  distribution terms must be resolved before shipping any of them. This
  reference does not change FTX1Control's license. An independently authored
  compatible type library is preferred.
- Unit tests in `Tests/OmniRigChecks` check selected managed attributes, four
  enum values, managed and in-process COM wrapper identity, selected native
  `IRigX` vtable calls and `VARIANT_BOOL` results, bridge-backed state reads, an
  arbiter example and registration guards. With `--reference-tlb`, the x64
  checks also compare the managed declarations of all four interfaces and both
  enums against the supplied library: DISPIDs, parameter and return types,
  parameter direction, managed declaration order against reference vtable
  offsets, and enum values. Declaration order is not a native ABI or
  cross-process marshaling test.
  They are not COM contract or interoperability tests.
- Separate x86 and x64 processes called Windows `CoCreateInstance` with
  `CLSCTX_LOCAL_SERVER` and an unregistered, test-only CLSID. Both returned
  `0x80040154` (class not registered), as expected. A separate simulated x64
  server then published that CLSID in memory via `CoRegisterClassObject`
  without registry writes. x86 and x64 clients concurrently used the same
  simulated rig through cross-process `IDispatch`, including reads and writes.
  The simulated server also exposes a test-only connection point; concurrent
  x86 and x64 sinks received five simulated callback shapes, including byte
  arrays, and `Unadvise` stopped delivery. This is a manually implemented test
  connection point with its own IID, not OmniRig's event implementation; it
  broadcasts even the simulated custom reply and therefore does not reproduce
  the reference's targeted custom-reply semantics. A client was killed and
  another connected successfully; the server was stopped, checked unregistered
  and restarted. These tests do **not** activate or test FTX1Control, original
  OmniRig, early binding, its type library, or OmniRig events. No original
  registration was modified.
- A separate .NET test host exposes actual `OmniRigComServer`,
  `OmniRigComRig` and `OmniRigComPortBits` instances through a **test-only root interface** and a
  simulated radio bridge. Concurrent x86 and x64 processes used
  `IDispatch.GetIDsOfNames` and `Invoke` to read `RigType`, `Freq` and `FreqB`,
  write `FreqA`, and check rig and port `IUnknown` identities. A simulated
  rejected frequency write returned a COM error and left the simulated state
  unchanged in both clients. No CAT port or
  production FTX1Control process was started. Both clients obtained the
  actual parent `IOmniRigX` IID, read `InterfaceVersion`, accessed `Rig1` and
  `Rig2` with matching `IUnknown` identities and read/wrote the prototype's `DialogVisible`
  boolean through a hand-declared typed interface. Both clients also obtained
  the parent's `IDispatch` and used direct name lookup and invocation to read
  its version and read/write dialog visibility. Both clients also obtained the
  original `IRigX` IID through `QueryInterface`, read `Freq` and read/wrote
  `FreqA` through its native vtable across processes. This uses manually
  declared vtable calls; separately, both clients read `Freq` and read/wrote
  `FreqA` through a hand-declared, strongly typed COM interface. Neither client
  was generated from a type library or used an independently deployed proxy. The
  machine already has the original `IRigX` registered in both registry views
  with the Automation proxy and the original type library's 32-bit executable
  as its registered path; the test may depend on that registration. No registry
  entry was changed. In this environment both
  clients' C# `dynamic` binding failed with `0x80131165`, despite the direct
  `IDispatch` name lookup and invocation succeeding. In both architectures,
  explicit calls to `GetTypeInfoCount` and `GetTypeInfo` also returned
  `0x80131165` (the runtime's type-library-export registration error); the
  returned count is not meaningful when its HRESULT indicates failure. This
  does not establish that registering the original TLB would resolve the
  problem, and no such registration was attempted.
- An opt-in prototype path loads the independently generated type library
  without registration and uses Windows' standard aggregated `IDispatch`.
  Independent x86 and x64 processes obtained the correct `IRigX` type
  information and used C# `dynamic` for parent, rig and port properties,
  methods and writes. Existing typed early binding still worked. However,
  An earlier typed `IRigX.GetTypeInfoCount` returned `0x80131165`. The CLR
  loads the assembly's type library through `LoadRegTypeLib`. The actual
  application now identifies its independently built library in its assembly
  metadata and private activation context; current native typed type-info
  results are detailed below. A managed lifetime check verified collection
  after one dispatch reference was released; it is not a comprehensive leak
  test. Prototype tests may still use the system proxy registration.
- The same test host exposes the prototype parent's `IConnectionPointContainer`
  and original event IID. Independent x86 and x64 clients exercised
  `FindConnectionPoint`, `Advise`, `Unadvise`, enumeration, invalid IID/sink/
  cookie and the single-sink limit through COM. All five callback shapes,
  including byte-array variants, were manually triggered by the test root and
  received across process boundaries; sequential callbacks stopped after
  `Unadvise`. A separate x86 or x64 subscriber was terminated without
  `Unadvise`; the next callback detected its disconnected proxy, released the
  subscription, and a replacement subscriber received all five callbacks.
  Cleanup is triggered by a callback, not immediate process-death detection.
  These are not notifications from the real radio. Broadcasting, targeted
  custom replies, callback ordering during concurrent unsubscription and
  absence of COM reference leaks remain unverified. Enumerator snapshots can
  retain a sink after `Unadvise` until the enumerator is released.
- No differential execution against the original server or physical FTX-1
  was performed.
- A separate isolated host now combines the actual prototype rig, shared
  `RadioSession` and `OmniRigRadioBridge` with the simulated serial port.
  Independent x86 and x64 processes use COM `IDispatch` to read both rigs,
  issue frequency writes, inject simulated CAT/AI frames and observe confirmed
  changes on both rigs. Repeated reads generated no CAT commands; TX-time
  tuning was rejected before writing. Simultaneously connected x86 and x64
  clients also observed each other's confirmed changes. The simulated test
  covers MAIN/SUB profile reads during SPLIT and disconnect/reconnect without
  retaining old confirmations. The test publishes
  only the dedicated test CLSID in memory and does not transmit on a radio.
  Confirmed frequency changes also produced `ParamsChange` callbacks through
  the original event IID to simultaneous x86/x64 clients with separate
  parents, including reentrant reads. Duplicate frames and unconfirmed writes
  did not generate events. A separate in-process simulated CAT test also
  replaces a subscription while its callback is blocked and checks that queued
  events are not delivered to the replacement. Another in-process test verifies
  that a delayed event from an ended session cannot discard queued changes
  from a newer session. Real session connection and
  disconnection transitions also produced `StatusChange` for enabled rigs in
  independent x86/x64 COM clients, including simultaneous subscribers and
  reentrant status reads. A simulated test covers disabled profiles, unchanged
  state and slow subscribers; pending status notifications are coalesced to
  the latest observed state. Notifications follow the application's logical
  connection transition; an unexpectedly closed port can change the status
  getter before the application's recovery path publishes the transition.
  It does not activate the production application or
  test full arbitration, independent proxy deployment or physical radio behavior.
- An explicitly selected isolated test mode now starts a dedicated test CLSID
  inside the actual FTX1Control executable. It creates the real view model and
  its `RadioSession`, with empty isolated settings, no window, no startup CAT
  connection, no encoder monitor and no LocalApi server. A dedicated MTA thread
  registers and revokes the existing class factory. Independent x86 and x64
  clients concurrently activated separate parents, read both disconnected
  rigs through typed and late binding, verified a disconnected frequency write
  was rejected, and advised and unadvised separate connection points. The
  application stopped normally with and without active clients and restarted;
  held clients observed disconnection. The test did not simulate CAT or AI,
  exercise a connected radio or test production activation. The hand-declared
  clients may use the machine's existing interface proxy registration.
  The same application test also imports this project's independent TLB without
  registration using .NET Framework `TypeLibConverter`, compiles separate x86
  and x64 clients against the generated interop assembly, and verifies both
  rigs' disconnected status and frequencies, rejection of a write, and
  `Advise`/`Unadvise`. Both clients verified native `GetTypeInfoCount` and
  `GetTypeInfo` for parent, rig and port, including the returned interface IID.
  Their private activation contexts contain the Automation proxy mappings and
  resolve the test's own TLB; the server's factory thread verifies that its
  context resolves the TLB shipped alongside the application. A deliberately
  invalid private proxy caused activation to fail on both architectures even
  with the original registration present. No registry entries were changed.
  This confirms the tested disconnected path, not production installation,
  connected CAT behavior, or every interface and event path without existing
  registrations.
- A second isolated application-process mode injects an in-memory CAT
  transport into that same view model and `RadioSession`. Independent clients
  generated from the project's TLB ran simultaneously as x86 and x64
  processes. Confirmed frequency frames reached both rigs and both clients'
  `ParamsChange` sinks, including reentrant reads. Two thousand COM reads per
  client produced no CAT writes. A COM frequency write produced exactly one
  simulated CAT frame and remained unconfirmed until a later simulated frame
  updated both rigs. Disconnect and reconnect produced status events for both
  rigs and cleared old frequency confirmations. This probe bypasses the normal
  GUI connection sequence; it does not establish a physical CAT connection or
  verify production activation, the normal reconnect path,
  TX protection, or all event types.
  A separate phase attaches the real view-model AI handler to the simulated
  connection: an injected MAIN frequency frame updates the GUI-facing state,
  both rigs and both clients' event masks. This does not exercise the normal
  connection handshake or an actual window.
  Both clients also checked exact `ParamsChange` masks for both rigs after
  confirmed MAIN/SUB frequency, mode, receive-VFO, SPLIT and simulated TX/RX
  transitions. An unconfirmed write and a repeated identical frame produced no
  parameter event; no additional CAT writes resulted from these checks. TX/RX
  changes were injected as simulated incoming frames, not transmitted to radio.
  The clients also verified `Vfo`, `Split`, `Freq`, `GetRxFrequency` and
  `GetTxFrequency` for both FT sides in simplex and split, according to the
  application's routing model. This does not verify physical FTX-1 routing.
  Both clients verified that TX and RX are absent from writable masks and that
  their PTT writes are rejected without changing confirmed RX or emitting CAT.
  Frequency writes were rejected without CAT output during simulated TX and
  after reconnect while the TX state was unknown, with and without arbitration.
  These checks do not establish protection against delayed physical TX reports.
  After clean client shutdown both weakly tracked parent sessions were
  collected. After forcibly terminating one client without `Unadvise`, the
  other continued to receive events and the abandoned session was eventually
  collected within the eight-minute test window; it was still present after
  60 seconds, and a repeat took 395 seconds. This does not prove prompt
  process-death detection or exclude
  every possible COM reference leak.
  An additional run enables Enhanced arbitration in isolated settings and
  activates the host against the same application session. With two separate
  x86/x64 COM parents, a completed RIG1 frequency reservation rejected a
  conflicting RIG2 write at the default priorities. Raising the first parent
  session's priority then allowed its RIG2 to replace the second parent's
  RIG1 reservation; the lower-priority parent's subsequent write was rejected.
  A conflicting GUI frequency request was also rejected, with the RIG2
  session and priority in its diagnostic reason.
  Only accepted requests produced simulated CAT writes, including after the
  reservation window elapsed; with arbitration disabled, both conflicting
  requests were accepted. The session
  priority could no longer be set after both parents were released. This
  covers completed reservations, not preemption of queued work, every local
  source or production startup.
  A separate isolated-settings run configured RIG1 as MAIN receiver and RIG2
  as SUB receiver. Both generated clients verified their distinct frequencies,
  modes and writable masks before and after a simulated SPLIT change. Writes
  addressed only the assigned VFOs, remained unconfirmed until incoming
  frames, and produced the corresponding per-rig event masks.
- A separate isolated application-process probe runs the actual view-model
  connect and disconnect methods with a scripted in-memory CAT transport,
  without a window or physical port. The startup queries and AI enablement
  occurred in order. Concurrent generated x86/x64 clients received an AI
  frequency change, and an x86 write produced exactly one CAT frequency
  command without a frequency poll or a premature confirmed value or event.
  An injected confirmation reached both clients and the GUI-facing state.
  Normal disconnect and reconnect restored the simulated radio's last
  confirmed frequency, followed by another AI change and events for both rigs.
  The transport provides scripted startup replies and manually injected
  confirmations; it is not a complete radio simulator. This does not verify
  a physical connection, an actual window, production activation or
  reconnect after an unexpected transport failure.
- An additional application-process probe temporarily registers a random,
  dedicated CLSID under the current user, after checking both registry views
  for collisions. Windows COM started the real executable with `-Embedding`
  for simultaneous generated x86/x64 clients while it was closed. A second
  scenario started the disconnected application first, activated COM, launched
  additional normal and `-Embedding` instances, shut down with a client holding
  references, and restarted. Forced termination followed by COM activation was
  also exercised. The test removes only its own unchanged registration and
  never modifies original OmniRig keys. It uses isolated empty settings, no
  CAT connection and a dedicated coordinator name; production startup,
  production registration and real radio behavior remain unverified.
- The normal application window and `-Embedding` now share the application
  host lifecycle. Normal startup only starts it when the saved server setting
  is enabled and both registry views resolve the CLSID to this exact
  executable with no unexpected arguments. This read-only guard does not
  install or replace any registration. In a separate GUI-process test, a
  temporary test CLSID exercised the same guard, class host and window
  lifecycle: SCM started it hidden, normal startup revealed the existing
  window, and x86/x64 generated clients activated it. The test also covered
  application-first activation, concurrent clients, shutdown and crash
  restart with isolated settings and no physical CAT connection. It did not
  exercise the original CLSID, full GUI radio connection or production
  installation.

## Architecture

The main and sub frequency and mode values, split state, transmit VFO, TX and
application connection state now live in an injectable, Avalonia-independent `RadioTuningState`; the
view model and its consumers use that same instance. Null frequency, mode or
transmit VFO means unknown. The existing GUI boolean split and TX states do not
represent unknown; split retains its previous value across disconnect, as
before. The shared state separately records the last confirmed TX state and
whether SPLIT has been confirmed
during the current connection attempt, including an unchanged initial value;
these confirmations are cleared on disconnect and failed connection attempts.
Valid TX, RX, FT, SPLIT, FA, FB, MD, IF and OI frames, including query responses, update confirmed
state in wire order on the CAT receive path before posting the existing GUI
update, with a connection identity guard. Delayed GUI updates do not overwrite
newer frequency or mode confirmations, including after a connection ends;
delayed SPLIT updates cannot overwrite or revive confirmations, including
after a connection ends.
Frame parsing and confirmation are implemented by Avalonia-independent
`RadioCatParser` and `RadioStateConfirmation`. The latter owns its CAT frame
subscription for a specific session; the view model still controls when that
session begins and ends. A simulated CAT test exercises subscription,
replacement and stale-session rejection without a view model.
The prototype reports unknown TX until a confirmation is available and rejects
its tuning commands while the last confirmed state is TX or unknown. This is
checked under the CAT transport lock shared with incoming frames, but is still
not a guarantee of TX safety: a radio transition can precede its received CAT
frame and confirmations can become stale. Other radio state and AI handling
still depend on the view model and UI dispatcher.
The same state authority separately retains the last radio-confirmed
frequency and mode for each side. Encoder writes without readback and mode
writes without mode readback preserve the existing optimistic GUI value but do
not replace the confirmed value exposed by the prototype OmniRig snapshot;
subsequent accepted CAT/AI updates replace it, and disconnect clears it.
Confirmation begins with unknown values before the CAT port opens, so startup
query responses and later frames update the same state in wire order. The
view model still performs the startup queries and applies their results to the
GUI. A simulated CAT test covers newer frames arriving alongside query replies.
The retained confirmation may be stale while another change is pending; there
is no general freshness or requested-command tracking yet. Individual updates
and snapshots are synchronized, but a sequence of radio frames is not an
atomic transaction.
`MainViewModel` still owns
the remaining radio state, CAT connection lifetime and much of the command
logic. `RadioCommandService` is a GUI-independent entry point for the active
connection token and `CatOperationScheduler`, reusing the existing gate,
cancellation and timeout handling. The service now creates, cancels and
disposes that token. An Avalonia-independent `RadioSession` assembles these
components with the shared state and creates the real CAT-backed OmniRig
bridge; a simulated CAT test exercises its reads, writes and confirmations
without a view model. The view model still controls when lifecycle steps
occur and owns opening and closing the physical CAT port. The service accepts a diagnostic source but
does not authenticate or identify a COM client. `IRadioApiController` delegates
back to the view model and its Avalonia dispatcher. GUI, encoder and SSB
detector frequency requests now retain their source through coalescing and
CAT scheduler diagnostics; other command families are not yet uniformly
classified or arbitrated. The OmniRig rig reads snapshots from its
injected bridge instead of maintaining a separate cache. `OmniRigRadioBridge`
uses the shared command service and CAT connection without depending on the
view-model type; `OmniRigRadioState` builds snapshots from the same shared
state and existing CAT port, also without a view-model dependency. The
application host creates COM objects using its view model's shared session;
a parameterless COM object has no bridge and reports not configured. Outside
isolated test mode, hosting is conditional on the saved setting and an exact
registration match in both registry views; the application does not install
that registration. The bridge's synchronous calls enter the scheduler off the
caller's synchronization context; this was tested with an unpumped context.
An experimental arbiter connects frequency requests from GUI, encoder, SSB
detector and the prototype bridge, and routing requests from LocalApi and the
prototype bridge, to the shared scheduler when enabled in
enhanced mode. It rejects duplicate or lower-priority conflicts, expires
queued requests, atomically marks an operation running under the transport
lock, and prevents replacement until it completes. Prototype SIMPLEX reserves
its frequency VFO, and SPLIT atomically reserves both frequency VFOs for the
whole sequence, along with routing. Simulated CAT tests cover preemption,
expiry, reconnect and running conflicts; they do not prove radio-side
atomicity. Headless tests cover local frequency and LocalApi routing paths;
they check confirmed TX and connection changes but do not exercise HTTP or
WebSocket transport. During confirmed TX, local frequency writes may target
only the confirmed non-transmit VFO. RIG1 and RIG2 priorities can be set independently
before startup with the integer fields `Rig1Priority` and `Rig2Priority` in
`%LocalAppData%\FTX1Control\omnirig-server.json`. Higher numbers have priority;
the defaults are 30 and 20. Local priorities remain hard-coded. Stream Deck
uses the same LocalApi source and is not identified separately. Other
resources and complete TX protection are not covered. A sent COM frequency
command is not thereby CAT-confirmed. The bound `RadioSession` bridge
can now accept enhanced COM commands when its own arbiter is active; standalone
or mismatched bridges still reject them. In-process simulated CAT tests cover
same-rig session conflicts and priority; the isolated application-process
test also covers the completed-reservation cases described above. Production
COM arbitration remains unverified.
The experimental reservations also distinguish each VFO's frequency and mode
from routing. A pinned frequency-and-mode request reserves both resources;
prototype mode writes reserve mode and routing. LocalApi MAIN/SUB swap reserves
both VFOs' frequencies and modes and routing until confirmation, without holding
the CAT gate while awaiting AI. Simulated CAT and headless view-model tests
cover conflicts, stale sessions and TX transitions. The headless tests inject
AI frames and do not verify LocalApi transport or physical radio behavior.
Unconfirmed or identical VFO states cannot establish a successful swap.
The physical port-open check and application connection flag are separate
observations; freshness, complete event delivery and lifecycle ownership are
not established. The prototype therefore still has no complete GUI-independent
state or control lifecycle. There is no second CAT session.

The OmniRig snapshot now derives its receive VFO from the same FT/SPLIT
convention used by the application's `GetReceiveVfo`: FT is the transmit side,
and SPLIT selects the opposite receive side. Unknown SPLIT or FT is not
silently treated as VFO A. In-process tests cover both FT sides and both SPLIT
states, including simulated simplex/split transitions. This establishes
consistency with the application's model, not physical FTX-1 behavior. Full
profile SIMPLEX and SPLIT sequences now occupy the shared CAT scheduler for
their entire sequence. They recheck the cached routing and observed TX state
at execution, stop on a detected conflict, and do not roll back earlier
frames. Simulated serial tests check non-interleaving with another scheduler
operation, stale routing and observed TX transitions. Physical radio changes,
frequency confirmation, arbitration and complete TX
protection remain unresolved; the sequence is not an atomic radio transaction.
Single-step full-profile `Freq`, `Mode` and `Vfo` writes also recheck their
captured routing after reaching the CAT gate. Independent x86/x64 COM clients
verified that a simulated routing change while queued rejects those writes,
while an explicit `FreqA` write still targets MAIN. This does not detect
physical changes that have not yet been reported by CAT.
CAT-confirmed TX and routing transitions carry monotonic revisions. A queued
COM command is rejected when a TX transition was observed after submission,
even if RX resumed before execution; route-dependent commands are also
rejected after a routing transition that subsequently reverted. Identical
repeated frames do not invalidate commands. These checks are not a replacement
for complete arbitration or a guarantee against delayed CAT reports.
Prototype COM writes also expire after 750 ms waiting for the CAT scheduler or
transport lock. The expiry is checked again after acquiring the transport
lock; tests cover both wait locations and out-of-process x86/x64 callers. The
limit starts when the bridge accepts the operation, not while the COM caller
is obtaining its initial snapshot, and does not apply to local commands.
These guards reduce stale-state risk but are not a substitute for hardware
acceptance or proof of production compatibility.
The MAIN and SUB receiver profiles report their respective
radio-confirmed modes, independent of the model's selected receive side; mode
writes and PTT remain disabled for these profiles. In-process shared-state tests and
the application-process simulation described above cover both profiles;
production activation and physical behavior remain unverified.
The disabled profile reports `ST_DISABLED`, zero readable and writable masks,
and does not expose live frequency, mode, routing or transmit state. Its
readings and rejected write were also checked through the simulated prototype
COM host from x86 and x64 processes.
Mode mapping follows the existing application CAT labels: LSB/USB are `1`/`2`,
CW-U/CW-L are `3`/`7`, FM and AM are `4` and `5`, and DATA-L/DATA-U
writes are `8`/`C`. RTTY-L/RTTY-U and narrow FM/AM read back as the
corresponding OmniRig digital, FM or AM modes. DATA-FM, PSK and C4FM variants
are reported as unknown rather than asserted equivalent. This mapping has not
been verified against physical hardware or differentially against OmniRig.

The experimental server is backed by the application's existing
`RadioTuningState`, `RadioSession`, CAT operation scheduler and Auto
Information confirmation path. COM reads use confirmed shared state and do not
start CAT polling. Its commands share the CAT session and retain requested
versus confirmed state; no second radio cache or CAT connection is created.
The settings flow installs only per-user registration and retains an explicit
recovery snapshot. This does not establish parity for every API member,
physical FTX-1 behavior or production compatibility.

## Public contract matrix

`D` means a managed declaration exists; `U` marks metadata checked by the
default managed unit test; `P` marks limited cross-process prototype-host
observations; `A` marks a cross-process test against the actual application
executable with an injected simulated CAT transport and isolated CLSID; `S`
marks an in-process test using the simulated serial transport. Neither `P`,
`A` nor `S` establishes physical-radio behavior or production activation with
the original CLSID. Automated tests did not modify the original OmniRig
registration. Each row describes exactly which members or paths were tested;
a mark does not imply the entire row is covered. The optional reference-library
check described above additionally covers all listed interfaces and both
enums. **No row is validated by behavioral differential testing.**
Unimplemented functionality and hardware or verification limitations are
identified in the behavioral status column.

| Interface / member (DISPID) | Declaration / unit | Behavioral status |
|---|---|---|
| IOmniRigX.InterfaceVersion (1) | D, U, P | Prototype returns `0x0101`; native and typed calls passed through the test host, but no differential COM comparison was performed. |
| IOmniRigX.SoftwareVersion (2) | D, U | Incorrect hard-coded 1; reference derives the major/minor word from executable version metadata. |
| IOmniRigX.Rig1, Rig2 (3, 4) | D, U, P, A | Prototype retains distinct wrappers per parent, consistent with the reference source; both identities were tested across processes through the test root and actual `IOmniRigX`. |
| IOmniRigX.DialogVisible (5) | D, U, P | Typed test-host clients read and wrote the prototype boolean; reference shows/hides its window and notifies clients. |
| IRigX.RigType, ReadableParams, WriteableParams (1–3) | D, U, P, S | `RigType` was read through the test host. The unconfigured prototype reports `NONE` and empty masks; the full-transceiver profile advertises CAT PTT, while MAIN/SUB receiver profiles do not. Other configured capabilities and names are not verified on hardware or differentially. |
| IRigX.IsParamReadable, IsParamWriteable (4, 5) | D | Prototype applies masks; selected `IsParamReadable` in-process vtable calls verify `VARIANT_BOOL` results, but FTX-1 capability masks are not established. |
| IRigX.Status, StatusStr (6, 7) | D, U, P for disabled Status | Disabled reports `ST_DISABLED`; other statuses depend on the bridge snapshot. Freshness and strings are not verified against the reference. |
| IRigX.Freq, FreqA, FreqB (8–10) | D, U, P, A | `Freq` reads and `FreqA` reads/writes were tested through the native `IRigX` vtable and a hand-declared early-bound interface across processes; this may use the installed original proxy/TLB registration. `FreqA` and `FreqB` reads/writes were also exercised through `IDispatch` against the real bridge with simulated CAT and AI. Generated x86/x64 clients tested `FreqA` and its confirmation in the actual executable with an injected simulated transport. Bridge rejection returns a COM error; a sent CAT write is not a hardware confirmation. Receiver profiles constrain frequency writes to their VFO; the full profile uses the model's receive VFO. Physical RX/TX VFO mapping remains unverified. |
| IRigX.RitOffset, Pitch (11, 12) | D | Prototype returns zero and ignores writes; reference delegates to radio state. |
| IRigX.Vfo, Split (13, 14) | D, U, A | VFO represents the model's receive side; its setter converts to an absolute FT transmit-side request using confirmed SPLIT. FT writes retain the CAT TX guard and readback. Unknown SPLIT is reported as unknown and prevents a VFO write. Simulated-port checks are not hardware verification; full VFO variants and reference fallbacks are missing. |
| IRigX.Rit, Xit (15, 16) | D, U | Prototype reports unknown and does not advertise support or apply writes. Existing clarifier state is not yet integrated; hardware behavior and reference compatibility remain unverified. |
| IRigX.Tx, Mode (17, 18) | D, U, A, S | Tx reads only the confirmed radio TX/RX state. Full-transceiver profiles send CAT `TX1;`/`TX0;`; the shared lease blocks conflicting tuning/routing, and a configurable watchdog (10–900 s, default 120 s) requests release. Simulator tests cover CAT TX/RX, deduplication, separate RIG1/RIG2 requests, physical-TX rejection, rundown and watchdog; no physical PTT was tested. Incoming `TX1`/`TX2` frames are currently interpreted as CAT/physical origin, respectively; this encoding and FTX-1 physical-PTT reporting require manual confirmation. MAIN/SUB are receive-only. Mode behavior is unchanged and hardware mapping remains unverified. |
| IRigX.ClearRit (19) | D, U | Empty prototype method. |
| IRigX.SetSimplexMode, SetSplitMode (20, 21) | D, U | Simulated transitions use the application's RX/TX convention. Full-profile steps are serialized together on the CAT scheduler, with cached-state checks and stop-on-failure; already sent steps are not rolled back. Delayed AI, complete TX protection and arbitration remain unresolved. Reference selects commands based on capability masks and clears RIT/XIT; prototype does not. Hardware and differential behavior are unverified. |
| IRigX.FrequencyOfTone (22) | D, U, P | Uses the confirmed receive frequency and accounts for SSB lower-sideband sign. CW returns `E_NOTIMPL` because pitch is not available; unknown mode or frequency returns an error. Lower-sideband calculation and the CW error were exercised through prototype COM x86/x64 with a simulated state. This is an intentional prototype limitation, not full reference compatibility. |
| IRigX.SendCustomCommand (23) | D, U | Not implemented end-to-end; reference accepts specific VARIANT forms and routes reply to originating parent. |
| IRigX.GetRxFrequency, GetTxFrequency (24, 25) | D, U, A | Full-profile simulated FT/SPLIT combinations were tested across x86/x64 COM in the application process. Prototype omits other VFO combinations, RIT/XIT and reference fallbacks; hardware semantics remain unverified. |
| IRigX.PortBits (26) | D, U, P | Prototype retains a wrapper per rig as in reference source; identity was tested across processes through the test host, but simulated bit behavior was not. |
| IPortBits.Lock, Rts, Dtr, Cts, Dsr, Unlock (1–6) | D | Prototype simulates static bits. Reference accesses port bits; reference Lock/Unlock bodies are empty, and their runtime behavior needs testing. |
| IOmniRigXEvents.VisibleChange, RigTypeChange, StatusChange, ParamsChange, CustomReply (1–5) | D, U, P, A | The session-created prototype broadcasts confirmed tuning, mode, routing and TX parameter changes and connection-status changes asynchronously to subscribed parents. Simulated CAT frequency and connect/disconnect events, multiple parents, reentrancy, duplicate suppression and Unadvise were tested across x86/x64 COM processes. Frequency and status events were also tested from the actual application executable with an injected simulated transport, including the view-model's normal connect and reconnect methods without a window. Exact masks for the simulated transitions listed above passed for both full-profile rigs, and frequency masks passed for MAIN/SUB profiles; other combinations and differential behavior remain unverified. Rig type, visibility and targeted custom replies are not connected to actual application state. Abandoned sinks are detected on the next callback. |
| RigParamX and RigStatusX | D, U for four masks | Definitions exist; exhaustive value and marshaling tests absent. |

Reference `AutoApp.pas` uses apartment-threaded multi-instance parent objects,
each holding stable Rig1/Rig2 wrappers. Normal notifications are broadcast to
parent objects; custom replies target the originating parent. `RigTypeChange`
also schedules `StatusChange`. `ParamsChange` reports actual changed parameter
bits, not just commands. These are source observations, not proof about every
installed binary behavior.

The previous `EnableComHosting` setting produced .NET in-process hosting
support, not a local COM server, and has been removed. The prototype coclass
is COM-visible for the isolated hosts and guarded normal application host.
A reusable class factory and same-thread class-object registration
are exercised by isolated hosts and the isolated application test mode. The factory can create separate
parents sharing a bridge; independent x86/x64 COM processes tested separate
parent identities, shared state and independent connection points. In an
x86/x64 out-of-process test, `CoGetClassObject` raised the factory's tracked
lock count from zero to one; balanced client `LockServer(TRUE/FALSE)` calls
succeeded without changing that count, and releasing the proxy returned it
to zero. This count therefore cannot be assumed to count individual remote
calls. This is consistent with the documented COM proxy behavior: COM
implicitly locks while marshaling the class factory and the remote
`LockServer` proxy returns success without forwarding each call
([Microsoft: out-of-process server implementation helpers](https://learn.microsoft.com/en-us/windows/win32/com/out-of-process-server-implementation-helpers)).
Neither client references nor factory locks control application lifetime; user
disable is therefore refused while tracked COM parent sessions remain active.
The application host uses `CoRegisterClassObject` and routes `-Embedding`.
The normal settings flow now writes the CLSID, ProgID, interface Automation
proxy mappings and independent type-library paths under HKCU in both registry
views, using the existing transactional journal. It refuses to proceed when
the previous registered server process is still running. Restore removes only
the journal-owned HKCU overlay, checks for external modifications, and leaves
HKLM unchanged. A process-independent recovery command is available:
`FTX1Control.exe --omnirig-restore`; it refuses recovery while another process
hosting the registered executable remains active. Random-GUID install/restore
tests exercised both registry views and verified rollback. The original
OmniRig registration was not touched by automated tests. The operator subsequently
reported successful registration and SDRuno access; the feedback-loop investigation
below records the hardware findings without claiming complete activation or
lifecycle acceptance. Windows startup uses a per-user,
per-login-session mutex shared across builds and branches before creating the
view model. A subsequent launch signals the existing instance to restore and
activate its window. An abandoned mutex can be acquired after a crash. A
dedicated, disconnected application-process probes tested second launches,
simultaneous launches, readiness waiting, crash recovery and `-Embedding`
routing with isolated names. The GUI probe additionally exercises the normal
window and hidden embedding lifecycle using a dedicated CLSID and coordinator;
older builds without this coordinator and original-CLSID activation remain untested.
The disconnected COM probe bypasses the production mutex and never opens CAT.
Lifecycle,
cross-bitness, early/late binding, real radio events, disconnection, reference
leaks and simultaneous clients remain untested for a production host. The prototype
claims interface identifiers, not binary compatibility.

## Client identity and FTX-1 limitations

In the simulated server experiment, the two clients reported different PIDs
and accessed the same rig identity. Within calls from each client,
`CoGetCallContext(IID_IServerSecurity)` and `CoQueryClientBlanket` succeeded;
the observed authentication service and level were the same. Client-reported
PIDs are not authenticated server-side identity. This experiment does not
establish that these calls can distinguish processes or identify the origin
of a command. Rig number, object wrappers, connection-point cookies and caller
PIDs must not be conflated. Do not assign process names or persistent
application policies until a trustworthy documented mechanism and its limits
are tested. Every parent created by `RadioSession` now has a unique session ID,
shared by its two rigs; it identifies that parent, not a process or security
identity. A process may create multiple parents, and clients may share one.
Bound enhanced commands carry both rig and session through the scheduler and
arbiter. An internal API can set an active parent's individual priority;
otherwise its rig's configured priority applies. Weak session tracking avoids
retaining abandoned parents or their priority policy, but collection is not
an immediate notification of client termination. Completed reservations retain
only the ID during their existing short lease. There is no user-facing session
priority interface. In-process simulated CAT tests cover same-rig session
preemption, conflict rejection, diagnostic IDs and collection. The isolated
application-process test covers conflicts across separate COM parents and
priority removal after clean release. Prompt cleanup on process termination
and comprehensive interprocess arbitration remain unverified.
Standalone prototype objects without the bound arbiter still reject commands
when client arbitration is enabled with `E_NOTIMPL`. Runtime policy now has
one switch: disabled arbitration preserves the former Compatibility behavior;
enabled arbitration adds per-client permissions and reservations without
changing normal commands for a permitted client.
The prototype passes the logical RIG1 or RIG2 source through every bridge
command, including each step of multi-step calls; the shared CAT scheduler
records labels such as `OmniRig.Rig2.SetFrequency`. In-process checks cover
both rig sources and confirm the label reaches scheduler diagnostics. These
labels now include the parent session ID when available; they do not identify a
process and are not evidence of production COM operation. Only the
experimental resources described above currently use them for arbitration.

### RPC client PID proof of concept

The opt-in `--omnirig-pid-probe` runs inside the actual FTX1Control executable
with a disconnected isolated radio session. It samples
`RpcServerInqCallAttributesW` (V2, `RPC_QUERY_CLIENT_PID` and
`RPC_QUERY_IS_CLIENT_LOCAL`) synchronously on the incoming COM thread, before
dispatching radio work. It records RPC status, locality, protocol, interface
IID, operation number, PID and parent-session ID. Normal hosting does not enable
the probe's observation recording, but uses its RPC query for client policy
when processing incoming calls.

On the tested Windows machine, `RunClientPidProbe.ps1` used simultaneous
independent x86 and x64 processes, each activating two different parent COM
identities and accessing RIG1. For both processes and both parents, `Rig1`,
`FreqA` reads and attempted writes through typed interfaces and `IDispatch`,
and `IConnectionPoint::Advise` returned RPC status 0, locality 1 (local),
protocol 3 and the expected calling process PID. The writes were rejected by
the disconnected simulated session; no physical radio or transmitter was used.
The test verifies these observations and confirms the two binding paths via
their interface IIDs. The test harness resolved the observed PID of each live client to its process
name, executable path and start time and compared them with the launched
process. Production identification uses the same documented RPC observation,
with process-handle monitoring and a best-effort PID-to-EXE resolver; it is
not proof of race-free identification.

The same probe observed a different PID for `IClassFactory::CreateInstance`:
both clients' activations arrived with PID 3208, a Windows `svchost` process,
not either client PID. That PID is an observation for this run, not a stable
identifier or proof of which service was involved. Activation alone therefore
cannot establish the originating application in this tested path. Outside an
incoming RPC call, the query returned status 1725 (`RPC_S_NO_CALL_ACTIVE`) and
no PID. The PID belongs to the immediate caller of a particular RPC, not
necessarily the original user application if a proxy or broker intervenes.
One parent can be passed to another process; binding it permanently to the
first observed process without checking subsequent calls would be unsafe.

Per Microsoft's
[RPC call attributes documentation](https://learn.microsoft.com/en-us/windows/win32/api/rpcasync/ns-rpcasync-rpc_call_attributes_v2_w),
client PID is supported only for `ncalrpc` and can be reused after process
exit. Remote, in-process, unsupported or failed queries must remain unknown,
not inherit an earlier caller. Process name and path are not authentication;
process access can fail and a PID can be reused between the RPC and opening a
process handle. The implementation uses a conservative Unknown profile when
identification fails and captures the caller before queueing each command. It
does not infer ownership from RIG number, activation order or CAT activity.
Real SDRuno/Log4OM/WSJT-X process identity and the new policy integration
remain to be checked manually.

For this change, the contract checks, simulated feedback-loop and CAT PTT
checks, same-rig session arbitration, and cross-process event-dispatch probe
passed. The previous `PTTREADONLY` assertion contradicted the implemented
full-transceiver CAT PTT contract. It has been replaced with explicit capability
checks and a separate cross-process simulated CAT PTT scenario covering both
rigs, concurrent session conflict, release by a different session and confirmed TX/RX. The
`-VerifyArbitration` scenario also passed after correcting the stale assertion.

Client profiles store a fallback and executable-path profiles with independently
configurable priority and permissions. The default fallback denies frequency,
mode, routing and PTT control; it is enforced only when client arbitration is
enabled. The store validates
absolute normalized paths, duplicate paths and priority bounds, and is covered
by isolated round-trip and migration tests. Legacy `Mode=Compatibility` with
arbitration checked migrates to arbitration disabled, preserving its former
effective behavior; legacy `Mode=Enhanced` with arbitration checked migrates
to enabled. New saves canonicalize the legacy field, which remains only for
configuration compatibility.
An independent process tracker caches PID, process creation time, executable
path and name while retaining a process handle, and observes process exit.
Its unit test covers cache reuse, an unavailable process, a process newer than
the recorded call and process exit. The isolated x86/x64 COM probe also checks
the tracker's metadata during typed and late-bound calls and Advise, groups two
parent objects per process, marshals one parent between clients and verifies
that calls on it are grouped under both processes, and observes removal when
both clients exit. A process may hold several sessions, including an object
shared with another process. Creation-time comparison uses the system UTC
clock; clock changes can cause identification to fall back to Unknown.
An Unknown client cannot be monitored by PID; its session rundown and the
independent PTT watchdog remain the available cleanup mechanisms.
In particular, the RPC API returns a PID, not a process handle bound to the
original caller. The calling process may exit before the server opens that
PID, including while its call is queued. A reused PID might then name a
different process whose creation time predates the server-side sample. Holding
the opened handle protects the identity only after it has been obtained; the
current timestamp check does not prove that the opened process was the caller.
The tracker now samples RPC attributes before and after opening the process,
rejects cancellation, disconnection, changed PID, unsupported transport and
other detected ambiguity, and checks that the retained process is still alive.
These checks reduce but cannot eliminate that race.
In an additional isolated test, an x86 client was terminated while its
`FreqA` call was blocked in the server. `RpcServerInqCallAttributesW` returned
success and the same client PID both before and after termination. The observed
`CallStatus` changed from 0 to 2; Microsoft's table describes 2 as cancelled,
but does not list 0. This observation does not establish that cancellation is
reported synchronously or prevent PID reuse before the server enters a call,
and therefore does not close the identity race.
The documented alternatives investigated do not establish an atomic binding
between this RPC call and an opened process object either:
[`OpenProcess`](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-openprocess)
opens whichever process currently has the supplied PID, while
[`RpcImpersonateClient`](https://learn.microsoft.com/en-us/windows/win32/api/rpcdce/nf-rpcdce-rpcimpersonateclient)
provides a client security context, not a process handle or executable identity.
An authenticated, cooperating client or broker could explicitly establish a
process-bound session, but would not transparently identify existing unmodified
OmniRig clients. These are limitations of the investigated documented APIs,
not proof that no other Windows mechanism exists.
The operator explicitly accepts best-effort process identification for
cooperating local applications, not as an operating-system security boundary.
Detected ambiguity uses the configurable Unknown profile. Its initial
permissions are conservative; an operator who changes them changes this
fallback policy. When arbitration is disabled, client-profile restrictions
are bypassed to preserve the former Compatibility behavior. The existing
independent PTT safeguards remain required.
The existing resource arbiter and CAT bridge can now accept an immutable caller
ID, priority and lifetime token independently of the COM parent. Simulated CAT
tests cover different callers on the same parent and rig, the same caller using
both rigs, preemption, cancellation and retention of an already running
command. Production COM entry points supply these callers.
The `RadioSession` resolves a caller and checks the requested
permission before dispatch when arbitration is enabled, while preserving
unrestricted behavior when it is disabled and allowing RX even for a denied client. The process registry groups multiple
parents by process, invalidates old call contexts on a profile update and
releases resources when a monitored process exits. Simulated tests cover the
unknown-client fallback and caller-owned PTT release, including a client exit
while TX is queued. The normal application enables the registry and profile
management panel; x86/x64 isolated simulated COM clients exercise two
processes on RIG1, shared COM references, live policy changes and PTT release
after process termination. Saving a profile updates the registry and refreshes
the active-client projection immediately. Synthetic tests do not establish compatibility

#### COM host shutdown after client exit

The latest session containing COM activity,
`CAT-session-20261213-114838-645-af040567d0764783af6696ee9ace9e36.jsonl`,
records two parent activations and two successful `Advise` calls. One parent
successfully called `Unadvise` (sequence 2571); no `Unadvise` for the other is
recorded. Sequence 2604 records release of an arbitration reservation, but
its reason combines process exit and profile change and does not by itself
prove which occurred. The later CAT session contains no COM activity. These
logs do not contain the shutdown attempt or COM reference counts, and cannot
alone establish exactly which parent remained in memory.

The previous shutdown guard counted weakly tracked managed session objects.
Even after COM clients exit, CLR/COM rundown and managed finalization may be
delayed; `Unadvise` only removes the sink and does not release a parent.
The GUI instead lists monitored processes. This explains why an empty client
list can coexist with a nonzero shutdown count. The class factory's
`LockServer` counter is separate and is not the shutdown guard; this change
does not claim to measure COM reference counts or prove the absence of leaks.

The guard now ignores a still-live managed session only after every identified
process observed using it has exited and its process-owned cleanup completed.
An unobserved session, an unidentified caller, and a session shared with any
still-live observed process remain blocking. New activations are serialized
with the final guard check before the class object is revoked. Process
cleanup still releases reservations and requests PTT release; the existing
confirmed-RX check remains in force. `omnirig.com.shutdown_check` records
the managed and blocking counts separately, and `omnirig.client.released`
records completed caller cleanup. COM object references and sinks are not
forcibly released, nor is garbage collection requested.

Identification remains best-effort: Windows COM does not report every process
holding a marshaled reference to this server. In particular, a process holding
a shared reference without ever calling it cannot be associated with that
session by this mechanism; shutdown might be allowed after all *observed*
owners have exited. Unknown callers remain conservatively blocking until
their session is actually released, which can still be delayed by COM
rundown. These limits prevent a guarantee for every possible COM client.

`RunSimulatedAppHost.ps1 -VerifyHostShutdown -VerifyArbitration -Configuration Release`
uses the application host and independent x86/x64 COM processes without
forced GC. It verifies two sessions from one process, a normally exiting
client, reservation release, blocking while another client remains, forced
process termination, host shutdown and restart, and activation of a new
client after restart. Separate registry checks cover shared and unknown
sessions. No physical radio is used. Synthetic tests do not establish compatibility
with actual client applications or physical radio PTT. Headless Avalonia checks
cover the settings view's PL/EN resources and refresh-timer attach/detach.
While a tracked session blocks shutdown, the enabled server checkbox is
disabled and its tooltip requests closing clients. It refreshes with the
client list and becomes available after the last blocker is gone.

Manual acceptance: first verify SDRuno, Log4OM and WSJT-X frequency and mode
synchronization with arbitration disabled, individually and simultaneously,
and confirm tray behavior. Then enable client arbitration;
select an active client in OmniRig settings, edit and save its executable
profile, and check its displayed PID, path, RIG usage and permissions. Repeat
with two clients on RIG1, test conflicting and non-conflicting controls and
confirm settings persist after restart. Profile changes release that client's
existing reservations and CAT PTT. Test PTT only manually, with an appropriate
safe RF setup; never rely on process identification as the transmitter's only
safety mechanism. These hardware and real-client checks remain outstanding.

The separate .NET prototype host also queried the call context synchronously
inside each client's simulated `FreqA` command. Both calls returned success
from `CoGetCallContext` and `CoQueryClientBlanket` and reported the same
authentication service and level (`10/6`). These observations do not identify
either client process or establish that a context survives an asynchronous
command queue. The client-reported PID remains untrusted.
[IServerSecurity](https://learn.microsoft.com/en-us/windows/win32/api/objidl/nn-objidl-iserversecurity)
provides call authentication and impersonation facilities, not a documented
client-process PID by itself. Its availability depends on the COM security
configuration and has not been tested in this prototype.

The physical device's VFO/RX/TX mapping, actual command support, RIT/XIT,
custom byte commands, serial control lines and safe behavior during TX require
hardware documentation and tests. The prototype's simulated port bits and
hard-coded capability masks are not evidence of hardware limitations.
Automated tests must never transmit.

For WSJT-X, `IRigX.Tx` now accepts CAT PTT TX/RX requests through the shared
CAT session and scheduler. Only the full-transceiver profile advertises the
write; RIG1 and RIG2 share a single transmitter lease. CAT TX is reported only
after incoming radio state confirms it. RX sends `TX0;`, prioritizes it over
queued ordinary CAT work and still waits for the radio's confirmation before
reporting RX. Disconnect, client-session rundown, server shutdown and the
watchdog attempt to send `TX0;` when a CAT session is available. If it is not,
the lease is dropped without automatic TX resume on reconnect; physical
transmit is never released by sending a CAT PTT command. The command/response
source encoding (`TX1` versus `TX2`) is not established by the available
manual excerpt, so source distinction must be checked during controlled
hardware acceptance. No automated test transmits.

## Registration recovery groundwork

An internal per-user registry journal now records exact original value types
and bytes to a flushed, create-new snapshot before committing changes. Windows
registry transactions cover both registry views, changed values, key-ownership
markers and the journal's applied/restored marker. Recovery checks the expected
values and ownership markers, refuses conflicts atomically, preserves foreign
values, and cannot replay a completed recovery over a later installation.
The isolated tests exercise an interrupted process before installation commit
and immediately after recovery commit, as well as concurrent writers, replaced
keys, both registry views and repeat recovery. They use random test CLSIDs
and do not modify the original OmniRig registration.

The registration implementation is intentionally per-user. It journals the
complete independent COM identity, type library and standard Automation proxy
mappings in both registry views. Restore checks recorded values and ownership
markers before changing anything and keeps the snapshot if a conflict prevents
recovery. Tests use random identities and only the disposable test subtrees;
no system registration or original OmniRig identity is changed. Full
activation, repair and recovery using the production CLSID still require a
disposable Windows VM and acceptance testing against the intended clients.

## Independent type library

`Interop\OmniRig.idl` independently declares the compatible Automation
contract; it does not contain OmniRig implementation code. Compiling it with
MIDL for `win32` and inspecting it from separate x86 and x64 processes
matched the reference metadata covered by the comparison below, ignoring type
declaration order and the `VT_INT` versus `VT_I4` type of enum constants.
The enumerator values and their 32-bit representation match. Default values,
custom data and binary equality with the reference are not established.
The checked-in `Interop\OmniRig-independent.tlb` is generated from this
project's IDL, not copied from OmniRig. Builds and publishing copy it beside
the application; the application manifest maps its type library and standard
Windows Automation proxies into a private activation context. This changes no
system registration and does not provide production activation for arbitrary
external clients. The two additional coclasses in the type library are
contract declarations, not evidence that separate activation is implemented.

An attempted x86 client-only registry-isolation experiment used
`RegOverridePredefKey` with a temporary HKCU subtree and the independent TLB.
`QueryPathOfRegTypeLib` nevertheless returned the existing OmniRig
registration, even after overriding HKCR, HKCU and HKLM in that client
process before loading the generated COM interfaces. The probe stopped before
COM activation and removed its temporary subtree; it did not alter OmniRig's
registration. This observation does not establish why the lookup bypassed the
overlay or how other Windows versions behave. It is not evidence that
arbitrary clients can use the independent proxy without the original
installation. Use a disposable Windows environment for that verification.

From a Visual Studio Developer PowerShell with the Windows SDK installed, run:

```powershell
git branch --show-current
.\Tests\OmniRigComProbe\CheckIndependentTypeLibrary.ps1 -ReferenceTypeLibrary 'C:\path\OmniRig.tlb'
```

The script writes generated test files only below the probe's ignored `obj`
directory, compares with `LoadTypeLibEx(REGKIND_NONE)` against the reference
and packaged TLB, and makes no registry changes. After changing the IDL,
regenerate the packaged TLB from the fresh MIDL output and repeat this check.
The script also runs the optional x86/x64 prototype dispatch test. .NET's documented
[COM hosting](https://learn.microsoft.com/en-us/dotnet/core/native-interop/expose-components-to-com)
can embed a precompiled TLB in a COM host, but that does not itself implement
the required local-server class factory or verify binary compatibility.

`Tests\OmniRigComProbe\CompareTypeLibraries.cs` provides the read-only metadata
comparison. Compile it with the Windows .NET Framework C# compiler, after
checking the active branch, and pass the reference TLB and installed EXE paths:

```powershell
git branch --show-current
& "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /target:exe /platform:x64 /out:Tests\OmniRigComProbe\obj\CompareTypeLibraries.exe Tests\OmniRigComProbe\CompareTypeLibraries.cs
& .\Tests\OmniRigComProbe\obj\CompareTypeLibraries.exe 'C:\path\OmniRig.tlb' 'C:\path\OmniRig.exe'
```

Run the probe script first to create its isolated `obj` directory. The
comparison fails explicitly on unsupported C-style array descriptors; it does
not compare parameter default values or custom data, and it does not register
either library. A deliberately modified test copy produced differences, as
expected. Use `--dump` followed by one path to inspect the collected metadata.
To compare the managed declarations, run:

```powershell
git branch --show-current
dotnet run --project Tests\OmniRigChecks\OmniRigChecks.csproj -c Debug --no-restore -- --reference-tlb 'C:\path\OmniRig.tlb'
```

## Isolated test procedure and outstanding work

Run `powershell -File Tests\OmniRigComProbe\Run.ps1`. The script uses the
Windows .NET Framework C# compiler to build separate x86 and x64 clients and
an x64 simulated server, and builds the .NET test host with `--no-restore`
using the existing regression-test project. Negative probes refuse activation
if their dedicated test CLSID exists in either user or machine registry view.
Only the test hosts' in-memory COM class registrations are used and revoked;
no registry keys are written. The GUI application and physical radio are not
started.
To exercise the isolated mode of the actual application executable, first build
the current branch's Debug application, then:

```powershell
git branch --show-current
.\Tests\OmniRigComProbe\RunAppHost.ps1 -IndependentTypeLibrary .\Interop\OmniRig-independent.tlb
```

This mode intentionally does not open a CAT port and is not an operational
OmniRig server. The script checks the test CLSID is unregistered, verifies the
branch output marker and TLB hash, and runs clients without changing registry
state. Typed type-info failures always fail the generated-client check.
To exercise simulated CAT frames in the actual executable, without a physical
port or registry changes:

```powershell
git branch --show-current
.\Tests\OmniRigComProbe\RunSimulatedAppHost.ps1
```

This mode initializes the shared radio session directly rather than running the
normal connection handshake; its GUI AI-handler phase does not create an
actual window, so it is not a full connection test.
Add `-VerifyClientRundown` for the slower forced-client-termination check.
Add `-VerifyArbitration` to exercise Enhanced arbitration and session priority
with isolated settings; neither option accesses a physical CAT port.
Run `-VerifyReceiverProfiles` separately to test MAIN/SUB profile behavior.
Run `-VerifyConnectionPath` separately to exercise the view-model's normal
connection, disconnect and reconnect methods with scripted startup replies and
manually injected AI confirmations; no physical CAT port is opened.
To test only the isolated process coordination without opening a CAT port:

```powershell
.\Tests\OmniRigComProbe\RunSingleInstance.ps1
```

For the isolated per-user registered activation test:

```powershell
.\Tests\OmniRigComProbe\RunRegisteredAppHost.ps1
```

This temporarily writes only a freshly generated test CLSID in the current
user registry and refuses to delete it if its contents change unexpectedly.
Add `-Gui` to exercise the normal application window and hidden embedding
lifecycle using the same isolation; no physical CAT port is opened.
To enable the experimental type-info path, first generate the independent
library with the procedure above, or supply another copy generated from this
project's IDL, and run:

```powershell
git branch --show-current
.\Tests\OmniRigComProbe\Run.ps1 -IndependentTypeLibrary 'C:\path\OmniRig-independent.tlb'
```

For the original identifiers, use a disposable, offline Windows VM with a
snapshot and a simulated radio. Install the exact reference version and take a
VM snapshot; record both registry views and type library metadata. Establish a
baseline using independent x86/x64 clients, including early/late binding,
marshaling, all methods, event connection points, concurrent processes and
client termination. Never connect a real transmitter. Revert the VM, install
and register the replacement only when its registration and recovery are
implemented, then repeat. Restore the VM snapshot afterwards. Until there is
an operational replacement host and those clients, this is a procedure, not
a completed test.

The four default regression projects were run after the CAT confirmation
refactoring. CAT, connection/UI, and LocalApi passed. The SSB suite failed
its temporal broadband-interference assertion (43 PASS, 1 FAIL, 2 XFAIL);
the SSB suite and detector sources are unchanged from checkpoint `cb25c87`.
Running the SSB suite from an isolated archive of `cb25c87` reproduced the
same temporal broadband failure and the same 43 PASS, 1 FAIL, 2 XFAIL totals.
The same default regression results were reproduced after the frequency,
mode and swap arbitration changes; the OmniRig contract checks also passed.
After binding parent sessions to the arbiter, the four default regressions were
run again: CAT, connection/UI and LocalApi passed; SSB again reported
43 PASS, 1 FAIL and 2 XFAIL for the same baseline temporal broadband assertion.
The session, frequency and routing arbitration selectors, CAT scheduler and
OmniRig contract checks passed. The isolated application COM probe passed with
x86 and x64 clients and no CAT connection. The separate simulated CAT COM
probe also passed with both architectures; at that time its typed
`IRigX.GetTypeInfoCount` returned `0x80131165`. Later application-process
tests with private type-library and proxy contexts passed as described above;
this is not evidence of production installation or physical-radio behavior.
After the injectable CAT transport and application-process simulated CAT probe,
the CAT, connection/UI, LocalApi and OmniRig contract checks passed again.
SSB again reported 43 PASS, 1 FAIL and 2 XFAIL for the previously reproduced
baseline temporal broadband assertion.
After adding the normal connection-path simulation, those five regression
projects were rerun with the same results. The application-process COM,
arbitration, receiver-profile and normal connection-path simulations passed
with x86/x64 clients, as did the isolated single-instance and registered
activation probes. None used a physical radio.
The separately selected `--ssb-detections-only` check
also fails because it expects four settings tabs while the view defines five.
Running that selector from the isolated `cb25c87` archive reproduced the
same assertion failure. Neither baseline run used a physical radio.

### Current controlled-acceptance stage

#### Hardware feedback-loop investigation (2026-12-13)

The operator reported successful COM registration and SDRuno-to-FTX-1 tuning,
with no original OmniRig process running. These are operator hardware results,
not new automated hardware tests.

The CAT sessions starting at 08:23:11 and 08:27:03 UTC show respectively
1,297 and 481 COM frequency writes. Of those, 1,289 and 476 exactly repeat
the latest received frequency for the same VFO (FA/FB or IF/OI, using the
parser's nine-digit frequency field). Peak rates are 64 and 62 writes/second.
The second session contains sustained 14,182,200 / 14,182,600 Hz alternation,
then a 14,179,600 / 14,179,400 / 14,179,000 Hz cycle. For example, sequences
2373–2377 receive IF at 14,182,600 and write the same FA value; 2380–2384
receive FA at 14,182,200 and write it back. Delayed FA/IF reports therefore
feed the same values through the client again. This is not solely repetition
of one fixed frequency. The oscillating segment uses MAIN/FA; the evidence
does not establish an A/B mapping error. Previous logs lack COM-event records,
so exact event delivery timing and the client's internal intent are unknown.

The bridge now accepts exact already-confirmed frequency, mode and routing
writes without sending CAT, both before scheduling and at the transport write
boundary. The shared command service coalesces identical sent writes awaiting
AI confirmation across COM parents and rigs, independently of enhanced
arbitration. A failed write removes its marker; an unconfirmed marker expires
after one second, permitting a retry without delaying different requests.
Matching CAT/AI clears the marker and reconnect clears all markers. Newer
accepted writes supersede older unsent writes of the same parameter; this
does not cancel already transmitted CAT.

ParamsChange remains enabled and reads the current confirmed state rather
than a historical event payload. No frequency tolerance or tuning debounce
was added. COM setters carry no client-side sequence/observation token: an old
value submitted as a new, different request after the radio has advanced
cannot reliably be distinguished from intentional retuning. Such requests
are not blacklisted using historical frequencies or guessed client identity.
The fix stops the confirmed-value echo mechanism observed in these logs; it
does not claim to infer arbitrary asynchronous client intent.

Diagnostics distinguish `omnirig.command`, `omnirig.cat.confirmation`,
`omnirig.event.queued`, `omnirig.duplicate`, `omnirig.superseded` and
confirmation expiry/write failure. Host status is updated explicitly even if
the enabled property already has the requested value.

The focused `--omnirig-feedback-only` simulator check uses two COM parents and
their Connection Points, with synchronous read-back setters, delayed event
delivery, historical FA/IF reports, rapid tuning, queued-state rechecks,
supersession, timeout/failure retries, mode/routing and reconnect.
`--omnirig-host-status-only` checks repeated active/inactive updates headlessly.
These are in-process COM-contract/simulator checks, not new x86/x64
out-of-process or physical-radio acceptance results. COM registration is
unchanged in this fix.

#### Log4OM 2 compatibility investigation and diagnostics (2026-12-13)

An earlier post-`866eaad` CAT diagnostic session was
`CAT-session-20261213-085419-034-c5ede63cf0c74465bde44d498e6462b2.jsonl`
(08:54:18–09:03:00 UTC). It contains 16,450 diagnostic records, 516 COM
bridge command requests, 880 received CAT/AI confirmations, 1,054 queued
parameter notifications and 498 confirmed-value duplicate suppressions.
There are two parent-session IDs in the event records:
`a27b6bd2ef9745baa9ed88888cde5fad` has 505 `ParamsChange=6` notifications for
each rig and two mode masks for each rig; `c042158bae9746df8c7cb9594085ff71`
has 22 `ParamsChange=6` notifications for each rig. The first session also
accounts for the 516 bridge requests. These records show that the current
client did not lack all subscriptions: the event aggregator saw an active
sink-cookie for both parents and queued their notifications. They do **not**
show that the sink callback returned successfully. The diagnostic version
recorded the event before the callback and did not record property reads,
`Advise`/`Unadvise` or callback HRESULTs. The IDs are server-created parent
session IDs, not client process identities; the evidence cannot identify which
one belongs to Log4OM or SDRuno. Thus it does not yet prove why Log4OM remains
stale.

The diagnostic build added CAT-session records for parent creation and profile,
`FindConnectionPoint`, successful/failed `Advise` and `Unadvise`, and reads of
`RigType`, `ReadableParams`, `WriteableParams`, `Status`, `StatusStr`, `Freq`,
`FreqA`, `FreqB`, `Mode`, `GetRxFrequency` and `GetTxFrequency`. Masks include
decimal and hexadecimal values. Event queue records have the explicit
`omnirig.event.queued` name; each actual callback now records
`omnirig.event.delivery` with event/rig/mask, parent session, cookie, sink type
and HRESULT (`0x00000000` on normal COM return or the failure HRESULT). An
absent sink and queued delivery invalidated by `Unadvise` are recorded
separately. No caller PID or process name is inferred. This identifies server
call return status, not whether Log4OM subsequently applies the event to its
UI/model.

Reference comparison: `AutoApp.Initialize` creates one parent and one
single-sink connection point per activation; `EventSinkChanged` only stores
the event interface and does not send an initial status notification.
`ComNotifyParams`/`ComNotifyStatus` post messages, then `DoComNotifyParams`/
`DoComNotifyStatus` iterate every live parent and call its advised sink.
The current implementation likewise requires one sink per parent and routes
confirmed-state events to each parent independently, but performs asynchronous
per-parent delivery rather than the reference's UI-message broadcast.
`AutoRig.Get_ReadableParams` returns the configured rig driver's dynamic
readable mask (or zero when no rig commands are configured), while `Status`
comes from the live rig object. The FTX-1 implementation currently reports
profile-derived masks and considers the rig online when the application marks
it connected and the CAT port is open. It does not additionally require a
fresh successful radio-status response. The reference
`GetRxFrequency`/`GetTxFrequency` use readable-parameter capabilities and
explicit VFO/SPLIT/TX logic, including RIT/XIT offsets; our bridge derives
frequencies from confirmed dual-VFO state and does not implement those
clarifiers or every reference fallback. These are compatibility differences
to compare with the newly logged values, not yet a demonstrated cause of the
Log4OM report.

`--omnirig-com-diagnostics-only` verifies property read records, three
independent COM parent sessions, `FindConnectionPoint`, `Advise`/`Unadvise`,
mask values, and success/failure HRESULT reporting using the CAT simulator
and managed sinks. It is not a Log4OM run, a generated x86/x64 client test or
a physical-radio test. The next controlled Log4OM retest should preserve the
continuous CAT diagnostics log and capture COM reads/subscription/delivery
records; compare the two session IDs with one-client-at-a-time runs rather
than inferring identity from the IDs. The subsequent controlled run is
documented below.

#### Controlled Log4OM 2 retest (2026-12-13)

The controlled diagnostic session
`CAT-session-20261213-091132-365-928d3e197ee643dc9c3b8ea4a19a3abf.jsonl`
ran from 09:11:32 to 09:13:20 UTC with one COM parent and one successful
`Advise` (cookie 1). It records 702 queued and attempted `ParamsChange`
callbacks: 351 for each rig, all with mask `6` (`Freq | FreqA`). Every callback
failed with `HRESULT=0x80131603` and `COM target does not implement IDispatch`.
The session contains 56 property reads, all during initial client setup; there
are no later frequency reads. No `ReadableParams` or `WriteableParams`
property reads were recorded, so the client's capability-mask negotiation
cannot be inferred from this log. No `Unadvise` was recorded either. In the
same session, ten frequency command requests from the client reached the
bridge and were logged as CAT commands. Thus the client could read initial
state and issue writes, but it never received a successful state-change
callback to refresh its display. The callback invocation failure is
independently proven; mask negotiation is not.

An initial attempted fix used a separate `[ComImport]` event interface with
the source DIID and DISPIDs. It passed synthetic callbacks, but did not fix the
real client. The Release output DLL had a last-write time of 10:20:22 local;
the following log began at 10:21:16 local and contains
`Invocation=ImportedDispatch`, matching that attempted path. The file log does
not include an executable hash or client PID, so it cannot cryptographically
prove the binary path or name the client process. It does show the FTX1
RadioSession creating two COM parents, both `FullTransceiver`, with
`Mode=Compatibility`, and accepting the client's frequency requests.

The subsequent session
`CAT-session-20261213-092116-511-1f07741a089044b08a6bca77be5188ee.jsonl`
ran 09:21:16–09:22:42 UTC. Both parents successfully queried the expected
source DIID `{2219175f-e561-47e7-ad17-73c4d8891aa1}` and completed `Advise`.
It contains 186 queued and attempted callbacks, all with mask `6`; 185 callback
attempts again returned `0x80131603` / `COM target does not implement IDispatch`
(one later event found no advised sink). The 112 property reads are grouped
around the two activations; there are no subsequent reads after state-change
notifications. It records ten frequency command requests. Thus the previous
error remained, and the imported-interface invocation itself—not Advise,
parameter masks, CAT confirmations or frequency reads—prevented the client's
refresh. The log does not contain `ReadableParams`/`WriteableParams` reads,
so no conclusion about Log4OM's capability negotiation is justified.

The original `OmniRig_TLB.pas` confirms `IOmniRigXEvents` is a `dispinterface`
with DIID `2219175F-E561-47E7-AD17-73C4D8891AA1`; `ParamsChange` is DISPID 4
with two `Integer` arguments (`RigNumber`, `Params`). The independently
maintained IDL has the same declaration. The connection point's IID and
DISPID are therefore not the mismatch. The current external-sink path now
queries that DIID and calls its `IDispatch::Invoke` vtable directly, using
`DISPATCH_METHOD`, `IID_NULL`, `VT_I4` arguments in COM's required reverse
order, and records the Invoke HRESULT, EXCEPINFO fields and `puArgErr` on
failure. It releases each queried interface pointer after the call and does
not hold the connection-point lock during callbacks. Managed in-process
test sinks still use the direct managed callback path.

The first cross-process test of this raw path caught another defect before
Release: the initial marshaler used a 16-byte VARIANT stride on x64, which
delivered `RigNumber=0` while preserving `Params=6`. It now uses the native
VARIANT size for the hosting process (24 bytes on x64, 16 bytes on x86),
including reverse-order setup and cleanup. The revised
`-VerifyEventDispatch` test runs the actual FTX1Control application COM host
with separate x86 and x64 STA processes, each pumping its apartment message
queue, and simulated CAT. Both clients receive the expected masks for both
rigs, re-read confirmed frequencies reentrantly, and verify reconnect behavior
without extra CAT polls. This is cross-process
application-host evidence, not a native C++ client or a new Log4OM run. The
test now accepts `-Configuration Release`; it passed against the branch's
Release host after the final build. No local MSVC, Clang or G++ compiler is
available for a native C++ sink test.

The user-provided log proves why the previous Release failed. The new
implementation has not yet been tested with Log4OM, so its display issue is
not claimed resolved. CAT command execution, RadioSession, confirmed-state
publication, event masks and feedback suppression are otherwise unchanged.

Verification after the raw-dispatch change:

- Release build for `feature/omnirig-server`: passed with 0 warnings and 0
  errors in `bin\feature-omnirig-server\Release`.
- `RunSimulatedAppHost.ps1 -VerifyEventDispatch -Configuration Release`:
  passed against the actual Release app host with x86/x64 STA clients, real
  COM marshaling, pumped apartment callbacks, reentrant frequency reads,
  reconnect and simulated CAT.
- Full `CatSerialConnectionChecks`, `OmniRigChecks` and
  `ConnectionTimeoutChecks`: passed. Focused COM diagnostics and echo-feedback
  tests also passed. A raw IDispatch error-path regression verifies callback
  HRESULT, `EXCEPINFO` fields and `puArgErr`.
- No original OmniRig instance was started, no registration was changed and no
  physical radio was used. A native C++ sink test was not available because no
  MSVC, Clang or G++ compiler is installed in this environment.

Revalidation for this fix passed the default OmniRig, CAT, connection/UI and
LocalApi suites; the feedback and host-status checks; and the existing
radio-session, state/status-event, sequence, frequency/mode/routing/session
arbitration and simulated PTT selectors. The SSB suite was not rerun for this
fix; its earlier baseline result below is not a new regression result.

- `Tests\OmniRigChecks`: passed, including registration generation and restore
  under random CLSID, ProgID, LIBID and interface IIDs in both HKCU views.
- `Tests\CatSerialConnectionChecks`: passed. The focused
  `--omnirig-ptt-only` run verified simulated TX1/TX0, AI-confirmed state,
  shared RIG1/RIG2 ownership, competing-write rejection, physical-TX guard,
  session rundown, watchdog and priority over queued ordinary CAT operations.
- `Tests\ConnectionTimeoutChecks` and `Tests\LocalApiChecks`: passed.
- `Tests\SsbSignalDetectorChecks`: 43 PASS, 1 FAIL, 2 XFAIL. The failure is
  the previously reproduced temporal broadband-interference assertion; SSB
  code was not changed.
- No automated PTT test used physical hardware. Comprehensive production CLSID
  activation/lifecycle acceptance, physical FTX-1 PTT-source reporting and
  differential behavior against the original OmniRig remain unverified. The
  operator's registration/tuning results are recorded separately above.
  These results permit only controlled
  manual acceptance testing, not a production-readiness claim.

#### Arbitration refusal followed by CAT tuning

The CAT log `CAT-session-20261213-112902-502-fc6a598c524a483ea510efd1978f5aa3.jsonl`
shows 24 `omnirig.client.denied` entries for SDRuno (PID 121892), all for
`Rig1; permission=Frequency`; the last is sequence 3249 at 11:31:48.347 UTC.
The first later tuning frame is sequence 3300 at 11:31:55.113 UTC:
`FA007130500;`, direction TX, source
`OmniRig.Rig1:097fddfc8211434f83043f86c8d90667.SetFrequency`, with queue length
zero and enqueue time immediately before send. Subsequent frequency frames
sequences 3366, 3428 and 3485 have the same COM `SetFrequency` source. The
frames therefore came from new COM frequency-setter calls in that same
RadioSession, not from radio AI or an unrelated CAT sender.

The persisted server settings were rewritten at 11:31:51 with
`Mode=0` (Compatibility) and `ArbitrationEnabled=true`; the client-profile
file was rewritten at 11:31:54 with an allow-all fallback and no
application-specific entries. In the old two-switch implementation,
`ArbitrationEnabled=true` did not activate enforcement in Compatibility mode.
Thus, after the mode was returned to Compatibility, subsequent COM calls
bypassed profile checks. This is the configuration-axis mismatch, not a
failure to identify SDRuno.

The denied invocations themselves could not reach an alternate CAT path:
`RadioSession.BridgeForCall` captures the caller and throws `E_ACCESSDENIED`
before returning a command bridge, so `OmniRigComRig` never calls
`OmniRigRadioBridge` or enqueues work in `RadioCommandService`. The delayed
TX frames are separately enqueued COM `SetFrequency` calls, not the rejected
requests replaying from the scheduler. The log does not carry a per-call
correlation ID, so it cannot identify each client-side API call; however,
the TX source, fresh enqueue timestamps and intervening persisted mode are
direct evidence for the stated path.

The runtime uses the single arbitration switch.
Compatibility + enabled legacy settings migrate to arbitration disabled,
preserving their former effective behavior; enabled arbitration now enforces
profiles independently of any legacy mode value. The isolated cross-process
regression exercises all three frequency setters, confirms a live profile
change removes their writable-mask bits, and compares simulated CAT output
before and after denied calls (including a marshaled shared parent). A
full-permission client is also tested with arbitration both off and on against
the same three expected CAT writes. The settings view reloads the updated
registry snapshot immediately after profile save so the active client's
permission display is refreshed without restart.
