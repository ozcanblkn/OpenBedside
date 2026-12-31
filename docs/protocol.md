# Device protocols

OpenBedside's simulated devices speak three wire protocols, each **invented for this project** and each modelled on a different family of real bedside-device protocols. Between them they cover the problems a device-integration engineer meets in practice:

| | BSP: patient monitor | VNT: ventilator | IPX: infusion pump |
|---|---|---|---|
| Encoding | binary, big-endian | ASCII sentences | ASCII fields |
| Transport | TCP stream | UDP datagrams | RS-232/485 serial, via a serial device server (TCP) |
| Who talks | device pushes | device pushes | gateway polls, pump answers |
| Integrity | CRC-16/CCITT-FALSE | XOR checksum (NMEA-0183 style) | XOR LRC |
| What goes wrong | split reads, resync after corruption | lost and reordered datagrams | unanswered polls, bus scans, line noise |

None is derived from any vendor's protocol.

---

## BSP: Bedside Simple Protocol (monitors, TCP)

### Frame

| Offset | Size | Field | Notes |
|---|---|---|---|
| 0 | 2 | Sync | `0xAA 0x55` |
| 2 | 1 | Version | `1` |
| 3 | 1 | Type | see below |
| 4 | 2 | Sequence | u16 BE, wraps |
| 6 | 2 | Length | u16 BE, payload bytes, max 4096 |
| 8 | n | Payload | |
| 8+n | 2 | CRC | CRC-16/CCITT-FALSE over bytes 2 … 8+n-1 (version through payload), BE |

CRC-16/CCITT-FALSE: polynomial `0x1021`, init `0xFFFF`, no reflection, no final XOR. Check value for `"123456789"` is `0x29B1`.

### Messages

| Type | Name | Cadence | Payload |
|---|---|---|---|
| `0x01` | HELLO | on connect, then every 5 s | three length-prefixed UTF-8 strings: device id, model, configured bed |
| `0x10` | VITALS | 1 s | i64 BE Unix ms · u8 count · count × (u16 parameter, i32 value × 100) |
| `0x20` | WAVEFORM | 100 ms per channel | u8 channel (1 ECG II µV, 2 pleth, 3 resp) · u16 rate · u16 n · n × i16 |
| `0x7F` | HEARTBEAT | 5 s | empty |

HELLO carries the monitor's identity and the bed it is configured for. It does **not** say who the patient is; that comes from the HIS through ADT, like it does in a real hospital. HELLO is repeated: if the first one is corrupted, the gateway still learns who is talking. The integration test caught this case. At 5 % corruption, a bed whose first HELLO was lost stayed invisible forever.

| Id | Parameter | MDC code | UCUM |
|---|---|---|---|
| 1 | Heart rate | 147842 `MDC_ECG_HEART_RATE` | `/min` |
| 2 | SpO2 | 150456 `MDC_PULS_OXIM_SAT_O2` | `%` |
| 3 | Respiratory rate | 151562 `MDC_RESP_RATE` | `/min` |
| 4 | NIBP systolic | 150021 `MDC_PRESS_BLD_NONINV_SYS` | `mm[Hg]` |
| 5 | NIBP diastolic | 150022 `MDC_PRESS_BLD_NONINV_DIA` | `mm[Hg]` |
| 6 | NIBP mean | 150023 `MDC_PRESS_BLD_NONINV_MEAN` | `mm[Hg]` |
| 7 | Body temperature | 150364 `MDC_TEMP_BODY` | `Cel` |
| 8 | On supplemental O2 (0/1) | (NEWS2 input) | |
| 9 | ACVPU: 0 = Alert, 1 = C/V/P/U | (NEWS2 input) | |

### Decoder behaviour

`FrameDecoder` is incremental; feed it whatever `ReadAsync` returned:

- frames split across reads, or many frames in one read, are reassembled;
- bytes before a sync word are discarded and counted;
- a header with an unknown version or type, or an absurd length, is treated as a false sync: skip one byte and keep hunting;
- a CRC mismatch drops the frame (counted in `CrcErrors`) and hunting resumes one byte later, so a corrupted frame never costs more than itself;
- a trailing `0xAA` is kept in case it is the first half of the next sync word.

---

## VNT: ventilator sentences (UDP)

One sentence per datagram, in the spirit of NMEA-0183:

```
$VNT,<device id>,<seq>,<type>,<key=value;key=value…>*HH\r\n
```

`HH` is the XOR of every byte between `$` and `*`, as two uppercase hex digits.

| Type | Cadence | Fields |
|---|---|---|
| `ID` | 10 s | `model`, `bed`, `sw` |
| `STAT` | 1 s | `mode`, `rr_set`, `vt_set`, `peep`, `fio2`, `ppeak`, `pplat`, `vte`, `mv`, `cstat`, `disc` (circuit disconnected 0/1) |
| `WAVE` | 200 ms | `rate` (Hz), `paw` and `flow`: colon-separated integers × 10 (cmH₂O, L/min) |

```
$VNT,VNT-ICU-03,1532,STAT,mode=VC-AC;rr_set=16;vt_set=450;peep=8;fio2=50;ppeak=24.4;pplat=19.6;vte=439;mv=7.02;cstat=38.9;disc=0*5C
```

UDP has no connection, so "online" means datagrams kept arriving within `OfflineAfterSeconds`. A gap in `seq` counts as lost datagrams. The device id is in every sentence, but the **bed is only known after an `ID`**. Sentences from a device that hasn't identified itself are shown in the protocol lab and otherwise ignored.

The ventilator model is volume-controlled ventilation on a single-compartment lung: `Paw = PEEP + V/C + R·Flow` with constant inspiratory flow and passive exponential exhalation (τ = R·C). As the patient worsens, compliance falls, so peak pressure climbs until the high-pressure alarm fires. Clinicians would raise PEEP and FiO₂, and the simulation does too. A circuit disconnect is injected about every 10 minutes.

---

## IPX: infusion-pump serial protocol (RS-485 behind a device server)

Pumps sit on a multi-drop serial line behind a serial device server (RS-232/485 ⇄ TCP, raw-socket mode). The **gateway is the master**. It connects to the device server, scans the bus for addresses 1–6, then polls each pump it found once a second. Pumps speak only when spoken to.

```
STX | <address>|<seq>|<cmd>[|key=value]… | ETX | LRC (2 hex chars)
LRC = XOR of every body byte and the ETX byte
```

| Command | Direction | Fields |
|---|---|---|
| `Q` | gateway → pump | (none) |
| `S` | pump → gateway | `drug`, `conc`, `cu` (conc. unit), `dose`, `du` (dose unit), `rate` (mL/h), `vtbi`, `vi` (volume infused), `st`, `bat` |

States: `RUNNING`, `NEAREND`, `KVO` (infusion complete, keep vein open at 1 mL/h), `OCCLUSION`, `PAUSED`.

- A pump that doesn't answer within 250 ms counts as a missed poll. Three in a row and its channel goes offline.
- The bus is rescanned every 10 s: pumps get plugged in and out of racks, and a scan reply can be lost on the line.
- The decoder skips line noise, drops frames with a bad LRC, and drops truncated frames when the next STX arrives.

The norepinephrine pump **titrates itself to a MAP target of 65–75 mmHg**, the way an ICU nurse would. Its dose feeds back into the patient model, so a septic patient's blood pressure responds to the drug.

---

## HL7 v2 over MLLP

- **In:** ADT from the HIS on tcp/2575. A01/A04 admit, A02 transfer, A03/A11 discharge, A08 update. Each message gets an ACK: `AA` on success, `AE` for things like a missing PV1-3 or discharging someone who isn't admitted, `AR` for anything that isn't ADT. PV1-3 `ICU^^03` maps to bed `ICU-03`.
- **Out:** ORU^R01 every `Hl7IntervalSeconds` per admitted bed, with monitor, ventilator and pump observations together and the source device in OBX-18. Each alarm raise and clear also goes out as an ORU^R40 (IHE PCD-04 style), with the priority in OBX-8 (`PH`/`PM`/`PL`) and the event phase (`start`/`end`).
- **Unassociated data:** a bed without an admitted patient sends nothing to the EMR. The gateway never guesses a patient.

Codes: monitor parameters and the ventilator's PIP and PEEP use IEEE 11073 MDC codes. Pump flow rate (157784 `MDC_FLOW_FLUID_PUMP`) and volume to be infused (157872 `MDC_VOL_FLUID_TBI_REMAIN`) use MDC as in IHE PCD examples. Other ventilator and pump values use **local codes (`^L`) on purpose**. Map them to MDC in your interface engine once you have checked them against the RTMMS / 11073-10101 tables, rather than trusting codes nobody has verified.

---

## Protocol analyzer

`ProtocolAnalyzer.Analyze(bytes)` reverse-engineers an unknown framing from a raw capture:

1. **Sync word:** the most frequent 1- and 2-byte sequences are candidates.
2. **Length field:** for each candidate, every offset (2–8), width (u8/u16) and endianness is tried, with a constant overhead. The winner is the combination where following the length field from one sync lands exactly on the next sync for the longest chain of frames.
3. **Alignment:** if the byte before every frame start is identical, the sync really begins there. `AA 55 01` could otherwise be read as sync `55 01`.
4. **Header bytes:** each byte is classified as constant (version or address), a u8/u16 counter (sequence number), or one of a few values (message type).
5. **Checksum:** 15 catalogued algorithms are tried (CRC-8/16/32 per the Rocksoft model, XOR, SUM), in both endiannesses and over every plausible start offset. All are tested against the published check values.
6. **Text protocols:** STX/ETX + LRC, `$…*HH`, MLLP and plain line-oriented text are recognised.

The **mystery device** (`MysteryDevice.Capture`) generates a capture of an undocumented protocol for the analyzer to crack: sync `7E A5`, address, command, u16 **little-endian** length, CRC-16/**MODBUS** little-endian. It is in the protocol lab, one click away.
