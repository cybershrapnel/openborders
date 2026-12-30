# VB-Cable / VBAN — reverse-engineering notes & OpenBorders "grid audio"

What VB-Cable actually is (INF + driver-binary analysis of the official
VBCABLE_Driver_Pack46 package), what the VBAN protocol is (official spec
rev 15, DEC 2026), and how OpenBorders turns that concept into
networked, encrypted audio **without a kernel driver**.

## 1. VB-Cable: what's inside the box

Source: official driver pack (`VBCABLE_Driver_Pack46.zip`,
download.vb-audio.com) — `vbMmeCable64_win10.inf` + `vbaudio_cable64_win10.sys`
(strings), analyzed 2026-12-29.

- **Kernel-mode audio miniport.** The .sys exports `PcNewMiniport` /
  `PcNewPort` against `portcls.sys` — a PortCls miniport (the modern
  Windows audio driver framework). Not an AVStream/KS-SPI driver, not a
  user-mode bridge.
- **Installed as a PnP MEDIA device.** INF: `Class=MEDIA`
  (`{4d36e96c-e325-11ce-bfc1-08002be10318}`), `PnpLockdown=1`, WHQL
  catalog (`vbaudio_cable64_win10.cat`), x64 + ARM64 binaries,
  `DriverVer = 10/31/2026, 3.5.2.0`.
- **Legacy WDM audio stack.** `Include=ks.inf, wdmaudio.inf`,
  `AssociatedFilters="wdmaud,redbook"`, `SubClasses="wave,mixer"` —
  the device surfaces through `wdmaud.drv` (MME wave + mixer), which is
  why VB-Cable shows up in every app as a plain playback/recording
  device with no KS topology work.
- **One cable = two endpoints.** MEDIA_CATEGORIES registry entries:
  one input-side GUID and two output-side GUIDs — the cable appears as
  both a recording and playback device ("CABLE Input" / "CABLE
  Output"). The miniport internally wires the playback pin to the
  capture pin: samples written to one endpoint come out of the other,
  no DAC involved. That's the whole trick — a kernel-space loop that
  Windows treats as real sound cards.
- A build-machine PDB path leaked in strings
  (`H:\Travaux\VB_VAC\VBCABLE2022\...\vbaudio_cable.pdb`) — consistent
  with a small VS2022 PortCls project. **No network code anywhere in
  the driver**: VB-Cable is 100% local. The network half of that world
  is VBAN.

**Takeaway:** "VB-Cable capabilities" = virtual audio endpoints apps can
render into / record from, plus (in the Voicemeeter ecosystem) routing
between them — and a UDP protocol for getting audio off the machine.

## 2. VBAN: their network protocol (spec rev 15, DEC 2026)

- **UDP, broadcast-first.** 28-byte header + payload; a stream is
  identified by IP + 16-char name; no connection setup, no
  infrastructure ("works with any switch or router").
- **No clock synchronization.** Every sender is master, every receiver
  is a slave following the incoming data rate — like radio.
- **Format:** native 16/24-bit PCM, any standard sample rate, 1–8
  channels. Codecs (AOIP/VOIP etc.) are excluded from the free base
  license.
- **Sub-protocols:** AUDIO (STREAMIN), SERIAL (+MIDI), TEXT, FRAME
  (default), PING (discovery), SERVICE, RT-Packet.
- **VBAN-2-SERVER:** relay mode with NAT translation and a "symmetric
  encoding" crypto bit — encryption exists but is optional and
  symmetric-key. The base protocol is unauthenticated plaintext UDP.

## 3. OpenBorders grid audio: VB-Cable's idea, networked + encrypted

Design decision: **the grid is the cable.** No kernel driver, no new
ports — audio multiplexes onto the existing encrypted viewer sideband
(the same AES-GCM session that carries frames, input and file drops),
authenticated by the grid key like everything else.

Wire (PROTOCOL.md §11 is authoritative):

- cmd kind `8` = start audio, `9` = stop (per viewer connection).
- `ob-audio-hdr` (once): `[u32 sampleRate][u16 channels=2][u16 bits=16]`.
- `ob-audio-data` (chunks): `[u32 pcmLen][pcm bytes]` — normalized
  **16-bit stereo PCM** at the host's mix rate (typically 48 kHz →
  ~192 KB/s).

Host side (`ScreenServer.AudioLoop`): WASAPI **loopback capture** of the
default render endpoint (NAudio 2.2.1, `WasapiLoopbackCapture`); any mix
format (float32/int32/int24/int16, 1–8 channels) is normalized to 16-bit
stereo, encrypted and sent under the connection's send lock. Lifecycle
is tied to the viewer connection (cancelled in the same `finally` as
video capture).

Viewer side (`ScreenViewForm`): **Audio** toggle button; the first
header builds a `BufferedWaveProvider` (250 ms jitter buffer, discard on
overflow) feeding a shared-mode `WasapiOut` (100 ms target latency);
chunks arrive on the recv thread and are lock-guarded into the buffer.

Semantics vs VB-Cable:

| | VB-Cable | OpenBorders grid audio |
|---|---|---|
| Scope | one machine | every machine in the grid |
| Transport | kernel loop (PortCls miniport) | AES-GCM sideband over TCP |
| Auth | none needed (local) | grid key (hello gate) |
| Apps render *into* it | yes (virtual endpoint) | no — listen-only v1 |
| Wire format | whatever the app renders | normalized 16-bit stereo PCM |
| Bandwidth | none | ~192 KB/s per listening viewer |

What v1 deliberately is **not**:

- **A virtual audio *device*.** Making OpenBorders appear as a real
  "CABLE Input" endpoint that apps render into requires a signed kernel
  driver (PortCls miniport + WHQL catalog) — same bucket as the IddCx
  virtual display: a separate project. Today the grid *listens to*
  peers; a future driver could let apps *feed* it.
- **VBAN wire compatibility.** We could speak VBAN to interoperate with
  Voicemeeter rigs, but VBAN is unauthenticated plaintext UDP broadcast
  while our sideband is encrypted and grid-key authenticated. A
  compatibility mode stays a maybe.

Idle-endpoint note: some audio devices deliver no loopback buffers at
all while nothing is rendered. The cable then simply stays quiet (no
bandwidth burned); the moment anything plays on the host, audio flows.
Self-test step 13 plays a near-inaudible 100 Hz tone locally to prove
the full path even on idle machines.

## 4. Source material

- `VBCABLE_Driver_Pack46.zip` (official, download.vb-audio.com) — INF +
  .sys strings analyzed 2026-12-29 (artifacts extracted to a temp working dir).
- *VBAN Protocol Specifications*, revision 15 (DEC 2026), vb-audio.com —
  official PDF.