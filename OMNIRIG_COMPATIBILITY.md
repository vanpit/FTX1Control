# OmniRig Compatibility Matrix

This document records the audited contract and implementation status for the
native OmniRig replacement in FTX1Control.

## Installed reference

The reference environment currently has OmniRig 1.0.0.0 installed:

- ProgID: `OmniRig.OmniRigX`
- CLSID: `{0839E8C6-ED30-4950-8087-966F970F0CAE}`
- LIBID: `{4FE359C5-A58F-459D-BE95-CA559FB4F270}`
- Rig1 IRigX IID: `{D30A7E51-5862-45B7-BFFA-6415917DA0CF}`
- Rig2 uses the same IRigX interface IID.
- OmniRigX IID: `{501A2858-3331-467A-837A-989FDEDACC7D}`
- Events IID: `{2219175F-E561-47E7-AD17-73C4D8891AA1}`
- IPortBits IID: `{3DEE2CC8-1EA3-46E7-B8B4-3E7321F2446A}`
- Interface version: `1`
- Software version: `1`
- Registration view: 32-bit `WOW6432Node`

The public contract is compared with VE3NEA's `OmniRig_TLB.pas`. The public
DISPIDs below must not be changed.

## Public contract

| Type / member | DISPID | Status |
|---|---:|---|
| IOmniRigX.InterfaceVersion | 1 | Implemented contract |
| IOmniRigX.SoftwareVersion | 2 | Implemented contract |
| IOmniRigX.Rig1 | 3 | Implemented contract |
| IOmniRigX.Rig2 | 4 | Implemented contract |
| IOmniRigX.DialogVisible | 5 | Implemented contract |
| IRigX.RigType | 1 | Implemented contract |
| IRigX.ReadableParams | 2 | Implemented contract |
| IRigX.WriteableParams | 3 | Implemented contract |
| IRigX.IsParamReadable | 4 | Implemented contract |
| IRigX.IsParamWriteable | 5 | Implemented contract |
| IRigX.Status | 6 | Implemented contract |
| IRigX.StatusStr | 7 | Implemented contract |
| IRigX.Freq | 8 | Implemented contract |
| IRigX.FreqA | 9 | Implemented contract |
| IRigX.FreqB | 10 | Implemented contract |
| IRigX.RitOffset | 11 | Implemented contract |
| IRigX.Pitch | 12 | Implemented contract |
| IRigX.Vfo | 13 | Implemented contract |
| IRigX.Split | 14 | Implemented contract |
| IRigX.Rit | 15 | Implemented contract |
| IRigX.Xit | 16 | Implemented contract |
| IRigX.Tx | 17 | Implemented contract |
| IRigX.Mode | 18 | Implemented contract |
| IRigX.ClearRit | 19 | Implemented contract |
| IRigX.SetSimplexMode | 20 | Implemented contract |
| IRigX.SetSplitMode | 21 | Implemented contract |
| IRigX.FrequencyOfTone | 22 | Implemented contract |
| IRigX.SendCustomCommand | 23 | Implemented contract |
| IRigX.GetRxFrequency | 24 | Implemented contract |
| IRigX.GetTxFrequency | 25 | Implemented contract |
| IRigX.PortBits | 26 | Implemented contract |
| IPortBits.Lock | 1 | Implemented contract |
| IPortBits.Rts | 2 | Implemented contract |
| IPortBits.Cts | 4 | Implemented contract |
| IPortBits.Dsr | 5 | Implemented contract |
| IPortBits.Unlock | 6 | Implemented contract |
| IPortBits.Dtr | 3 | Implemented contract |

Event DISPIDs:

- `VisibleChange` = 1
- `RigTypeChange` = 2
- `StatusChange` = 3
- `ParamsChange` = 4
- `CustomReply` = 5

## Rig parameter masks

The original enum values are preserved as hexadecimal bit values:

`PM_UNKNOWN=0x1`, `PM_FREQ=0x2`, `PM_FREQA=0x4`, `PM_FREQB=0x8`,
`PM_PITCH=0x10`, `PM_RITOFFSET=0x20`, `PM_RIT0=0x40`,
`PM_VFOAA=0x80`, `PM_VFOAB=0x100`, `PM_VFOBA=0x200`,
`PM_VFOBB=0x400`, `PM_VFOA=0x800`, `PM_VFOB=0x1000`,
`PM_VFOEQUAL=0x2000`, `PM_VFOSWAP=0x4000`, `PM_SPLITON=0x8000`,
`PM_SPLITOFF=0x10000`, `PM_RITON=0x20000`, `PM_RITOFF=0x40000`,
`PM_XITON=0x80000`, `PM_XITOFF=0x100000`, `PM_RX=0x200000`,
`PM_TX=0x400000`, `PM_CW_U=0x800000`, `PM_CW_L=0x1000000`,
`PM_SSB_U=0x2000000`, `PM_SSB_L=0x4000000`,
`PM_DIG_U=0x8000000`, `PM_DIG_L=0x10000000`,
`PM_AM=0x20000000`, `PM_FM=0x40000000`.

## Status values

- `ST_NOTCONFIGURED = 0`
- `ST_DISABLED = 1`
- `ST_PORTBUSY = 2`
- `ST_NOTRESPONDING = 3`
- `ST_ONLINE = 4`
