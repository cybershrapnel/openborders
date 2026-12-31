# OpenBorders Wire Protocol v2

Everything on the wire is **encrypted and authenticated**. This document is
the contract between machines — if you change any of it, bump
`Packet.ProtocolVersion` and expect old peers to reject you with an
`Error(VersionMismatch)`.

**v2 (current):** adds monitor-topology exchange (`Topology`), one-click
key rotation (`KeyRotation`/`KeyAck`), focus lock (`FocusLock` = 20, v2.1), monitor-aware handoff landing
(`FocusGrant` carries a monitor index), and LAN pairing on UDP 15201
(ECDH-wrapped key delivery — §10). v2 is a **semantic** bump: upgrade the
whole grid at once; v1 peers are rejected with `VersionMismatch`.

Source of truth: `Protocol/PacketType.cs`, `Protocol/Packet.cs`,
`Protocol/CryptoSession.cs`, `Net/PeerLink.cs`, `Input/MonitorTopology.cs`,
`Core/PairingManager.cs`.

## 1. Transport & framing

One TCP connection per peer pair, on the grid-wide port (default **15200**).

- **Who dials:** the machine with the **lower id** dials the higher id's
  port; the higher id only listens. Deterministic, no duplicate links, no
  election. (A per-neighbor port override exists for odd setups —
  `NeighborConfig.Port`, 0 = use the grid port.)
- **Frame:** `[u32 BE payload-length][payload]` where

  ```
  payload = nonce(12) | ciphertext(N) | tag(16)
  ```

  length is big-endian so a peer can be framed by a simple reader; the whole
  frame is what `CryptoSession.Encrypt` produced.
- **Link rules:** a frame that fails GCM authentication = wrong key or
  tampering → tear down the link immediately (same policy as MWB's
  "invalid key" close). Protocol-version mismatch or id conflict → send
  `Error(code)` then close.

## 2. Handshake & key proof

On connect, the dialer sends `Hello`, the listener replies `HelloAck`:

| Field | Hello | HelloAck |
|---|---|---|
| `HelloVersion` | protocol version (2) | same |
| `HelloMachineId` | sender's id | sender's id |
| `Nonce` | random 64-bit | **same nonce** (echo) |
| `Name` | machine name (≤31 chars) | machine name |

The echoed nonce proves both sides derived the **same key** without ever
sending it: only a peer with the right key can produce a frame that
decrypts+authenticates *and* carries the echoed nonce. (MWB does the same
idea with 10 randomized echo rounds; one GCM-authenticated round is
sufficient here because the tag already proves key knowledge.)

After `HelloAck` validates: ids must be unique on the link (else
`Error(IdConflict)`), versions must match (else `Error(VersionMismatch)`).

## 3. Packet header (24 bytes, little-endian)

The header is serialized as plaintext bytes but fed to GCM as **AAD**
(authenticated, not encrypted) — the receiver parses it, then verifies the
tag over header+body together.

| Offset | Size | Field | Notes |
|---|---|---|---|
| 0 | 2 | `Type` | u16, see table below |
| 2 | 2 | `Flags` | u16, type-specific (e.g. MouseEvents bits) |
| 4 | 4 | `Seq` | u32, sender-monotonic (dedup/ordering) |
| 8 | 4 | `Src` | u32 machine id |
| 12 | 4 | `Des` | u32 machine id or `MachineIds.All` (0xFFFFFFFF) |
| 16 | 8 | `TimestampMs` | u64 unix ms, best effort |
| 24 | … | payload | type-specific, ≤ 4 MiB (`MaxPayloadSize`) |

`MachineIds`: `None=0`, `All=0xFFFFFFFF` (broadcast / ALL-mode pseudo-owner),
valid ids `1..254`.

## 4. Crypto

`Protocol/CryptoSession.cs` — deliberately stronger than MWB's scheme
(PBKDF2 50k + **fixed IV** AES; see RE-FINDINGS.md):

- **Key derivation:** PBKDF2-HMAC-SHA256, passphrase → 32-byte key,
  salt `"OpenBorders.v1.key-derivation"`, **150,000** iterations.
- **Cipher:** AES-256-**GCM**, 96-bit nonce, 128-bit tag.
- **Nonce per packet:** `random 4-byte per-link prefix || 8-byte
  per-direction counter`. The prefix is generated once per `CryptoSession`
  and travels *in the frame* (receiver needs no out-of-band state); the
  counter prevents nonce reuse under one prefix. Send and receive counters
  are independent per direction.
- **AAD:** the 24-byte header (binds type/route/seq to the ciphertext).
- Decrypt failure ⇒ kill the link (never guess).

## 5. Packet types

Values are wire-stable: **never renumber; append new ones at the end.**

| # | Type | Direction | Payload fields used |
|---|------|-----------|---------------------|
| 1 | `Hello` | dialer→listener | HelloVersion, HelloMachineId, Nonce, Name |
| 2 | `HelloAck` | listener→dialer | same, Nonce echoed |
| 3 | `InputMouse` | owner→driver target… (see §6) | Flags=MouseEvents, PA, PB, PData |
| 4 | `InputKey` | driver→owner | VK, Scan, KeyFlags, UnicodeChar |
| 5 | `FocusGrant` | taker→giver | PA=landing ratioX, PB=landing ratioY (0..1000), **PData=landing monitor index (v2; -1 = legacy virtual-desktop)** |
| 6 | `FocusAck` | giver→taker | OwnerId, PData=ok(1)/refused(0) |
| 7 | `OwnerTook` | broadcast | OwnerId |
| 8 | `Yield` | old owner→new | — (park your cursor) |
| 9 | `OwnerAll` | broadcast | PData=1 on/0 off, OwnerId=initiator |
| 10 | `Heartbeat` | unicast, 2 s | UptimeMs, StateFlags |
| 11 | `ClipboardAnnounce` | broadcast | CbFormat, CbSize, CbHash |
| 12 | `ClipboardRequest` | receiver→holder | CbFormat, CbSize, CbHash |
| 13 | `ClipboardData` | holder→receiver | + ChunkIndex, TotalChunks, Chunk bytes |
| 14 | `ClipboardEnd` | holder→receiver | PData=1 ok / 0 fail |
| 15 | `Bye` | either | graceful shutdown |
| 16 | `Error` | either | ErrorCode |
| 17 | `Topology` | unicast, on link-up | `TopoBlob` = encoded monitor layout (§8) |
| 18 | `KeyRotation` | giver→peer | `KeyBytes` = u32 LE length + UTF-8 new key (§9) |
| 19 | `KeyAck` | peer→giver | — (no payload) |
| 20 | `FocusLock` | broadcast | PData=target machine id (0=unlock), Src=issuer — pins grid-wide input focus; handoffs + directed requests are ignored until unlocked (v2.1) |
| 21 | `AgentCred` | unicast | [u32 agentPort LE][u16 tokenLen LE][token UTF-8] — agent-endpoint credential share for brain mode (v2.4, docs/BRAIN_MODE.md): sent on link-up when AgentShareWithGrid is on; receiver stores ip:port+token in memory for its brain; dropped on link loss; pre-2.4 peers ignore it |

`ErrorCodes`: `1=BadKey`, `2=VersionMismatch`, `3=IdConflict`, `4=Busy`.
`ClipboardFormats`: `1=Text` (UTF-16LE), `2=Image` (PNG).

## 6. Input packets in detail

### MouseEvents flags (u16, `Packet.cs`)

```
None=0  Move=1  LeftDown=2  LeftUp=4  RightDown=8  RightUp=16
MiddleDown=32  MiddleUp=64  Wheel=128  XDown=256  XUp=512
Absolute=0x8000  Relative=0x10000
```

`Move` is **combined** with `Absolute` or `Relative` on the wire
(e.g. `0x10001` = relative move). ⚠️ **Receive-side dispatch must bit-test
(`if ((flags & Move) != 0)`), never exact-match the enum** — an exact-match
`switch` silently drops every combined move (this was a real bug, caught by
self-test step 3).

- **Relative move** (driven mode AND ALL mode): PA=dx, PB=dy in pixels;
  receiver injects `SendInput(MOUSEEVENTF_MOVE)` deltas. ALL mode broadcasts
  the same relative deltas to everyone — every machine's input stays native
  and every peer injects it (MWB `DesMachineID = ID.ALL` semantics).
- **Absolute move** (handoff landing only): PA/PB normalized 0..65535.
  v2: normalized **within the monitor the cursor is leaving** (not the whole
  virtual desktop), and `FocusGrant`'s PData names the monitor on the
  *receiver* to land on (index into the receiver's published `Topology`;
  -1 = legacy whole-desktop normalization). This is what stops a handoff
  from clicking a button on the wrong monitor when machines have different
  layouts.
- Buttons/wheel/X: PA/PB unused; `PData` = wheel delta (signed 16-bit) or
  x-button number.

### Key packets

`VK`, `Scan` (hardware scan code), `KeyFlags` (bit1=up, bit2=extended,
bit4=unicode), `UnicodeChar` for KEYEVENTF_UNICODE injection.

## 7. Clipboard flow

```
holder                          receiver
  │  ClipboardAnnounce(fmt,size,hash)  │
  │ ─────────────────────────────────▶ │  (skip if hash == applied or local)
  │        ClipboardRequest(fmt,hash)  │
  │ ◀───────────────────────────────── │
  │        ClipboardData(idx,total,chunk) × N   (256 KiB chunks)
  │ ─────────────────────────────────▶ │
  │        ClipboardEnd(ok)            │
  │ ─────────────────────────────────▶ │  apply → set applied-hash (echo guard)
```

`CbHash` = low 64 bits of SHA-256 over the raw content bytes. The echo guard
on the receiver side is an **OR**: skip an announce when `hash == localHash`
*or* `hash == lastAppliedHash` (using AND re-announced forever — real bug,
caught by the GUI smoke test).

## 8. Monitor topology (v2)

Every machine publishes its monitor layout so handoffs can land on the
*right* monitor instead of treating each PC as one big screen.

- **When:** each side sends `Topology` to a peer as soon as that link comes
  up (`Session.SendTopologyTo` on neighbor-connected). Layout changes are
  picked up on the next link-up (reconnect / key rotation restart).
- **Wire (`TopoBlob`, `Input/MonitorTopology.cs`):**
  `u32 LE count` + 20 bytes per monitor, count ≤ 32:

  | Offset | Size | Field |
  |---|---|---|
  | 0 | 4 | i32 Left |
  | 4 | 4 | i32 Top |
  | 8 | 4 | i32 Width |
  | 12 | 4 | i32 Height |
  | 16 | 4 | u32 IsPrimary (0/1) |

  Coordinates are in the same virtual-desktop space `SetCursorPos` uses
  (per-monitor DPI virtualization off). Garbage/short blobs decode to an
  empty list → landing falls back to legacy mode (-1).
- **Landing:** the focus **giver** computes the landing using the
  **receiver's** published topology: pick the monitor adjacent on the handoff
  side (`PickLandingMonitorIndex`), normalize the cursor position within the
  monitor being left, and put that monitor's index in `FocusGrant` PData.
  The receiver denormalizes inside the targeted monitor and injects the
  absolute move there. PData = -1 (or an out-of-range index) → legacy
  whole-virtual-desktop normalization (v1 behavior).

## 9. Key rotation (v2)

One click rotates the grid-wide key without re-typing it anywhere:

```
rotating machine                    peer (online)
  │ generate/enter new key             
  │ save config (new key)               
  │ KeyRotation(KeyBytes=new key) ────▶ │  (encrypted under the OLD mesh key)
  │                                     │ save config, rebuild mesh with new key
  │ ◀──────────────────────── KeyAck ── │  (under the NEW key)
  │ restart mesh with new key           
```

- Peers that are **offline** keep the old key and must re-join via a pairing
  window (§10) — their links simply fail GCM auth until then (Mesh retries,
  logs, and the tray shows the peer down).
- The listener allows rebinding (`ExclusiveAddressUse=false`) so the mesh can
  restart in-place while old sockets are in TIME_WAIT.
- Self-test coverage: steps 8/9 (wire round-trips, crypto) + 10 (full pairing
  E2E on loopback).

## 10. LAN pairing (v2, UDP 15201)

Kills the "key expired / re-type it on every client" pain: the host opens a
**time-boxed pairing window** (default 120 s, started only by a physical
click); joiners on the LAN discover it and receive the current key wrapped
for them. The window itself is the authentication — short-lived, explicit,
LAN-only.

```
host (PairingManager.StartHost)              joiner (PairingManager.JoinAt)
  │ bind UDP *:15201                           
  │ (optional: rotate key first)               
  │ ◀──────────── probe (broadcast/unicast) ── │  discovery: "Scan for PCs…"
  │ ──────────── offer{pairId,hostId,port,ver} ▶ │
  │ ◀──────────── join{pairId,nonce,name,...} ─ │  ECDH P-256 keypair generated
  │   assign free id + side, save config       
  │   wrap key: AES-256-GCM                    
  │ ──────────── grant{wrap,tag,...} ─────────▶ │  unwrap with HKDF(ECDH, pairId)
  │                                             │ install key+neighbor, save, done
```

- **Crypto (`PairingCrypto`):** ephemeral ECDH P-256 per join →
  HKDF-SHA256 (salt = `pairId`, fixed info) → 32-byte wrap key →
  AES-256-GCM; AAD binds `pairId`+`nonce` so a grant can't be replayed
  across windows or machines. Wrong pairId / tampered / truncated ciphertext
  ⇒ `deny` (self-test step 9 covers all four rejection paths).
- **Messages** are small JSON (`V`, `T`=probe/offer/join/grant/deny,
  `PairId`, `Ver`, …); `Ver` must equal `Packet.ProtocolVersion` (v2) or the
  host refuses with `deny`.
- **Slot assignment:** the host mints the joiner a free machine id and the
  first free side slot; re-pairs from the same IP/name update that slot
  in place (name refresh, same id/side).
- The host unicasts the grant back to the joiner's source address — no
  multicast trust required. Broadcast discovery is best-effort (some
  networks don't loop it back); unicast join by address always works.
- Firewall: `Program.cs` adds best-effort rules at startup (TCP grid port +
  UDP 15201, add-only-if-missing, needs admin to stick).

## 11. Virtual screens (sideband, TCP grid port + 102)

View-only live streaming of a machine's monitors to key-holding peers.
Deliberately **off the mesh link**: video must never add latency to input
handoff, so it gets its own TCP listener on `grid port + 102` (15200 →
15302) and its own framing.

```
viewer (ScreenClient)                        host (ScreenServer)
  │ ── len | Enc([ver=1][u32 myId], "ob-screen-hello") ──▶ │  auth gate:
  │                                                          │  decrypt fails ⇒ close;
  │ ◀──────── len | Enc(monitor list JSON, "ob-screen-ack") │  nothing leaks
  │ ── len | Enc([1=view][u32 monitorIdx], "ob-screen-cmd") ▶ │
  │ ◀──────── len | Enc(keyframe|delta, "ob-screen-frame") ── │  ~20 fps, q65,
  │              [0]=kf [jpeg] | [1]=delta [u16 n]{[i16 x][i16 y][u16 w][u16 h][u32 len][jpeg]} │  dirty-rect dedupe
  │ ── len | Enc([u64 tick], "ob-screen-ping") ─────────▶ │  1 Hz latency probe:
  │ ◀──────── len | Enc([u64 tick], "ob-screen-ping") ─── │  peer echoes verbatim (RTT ms)
  │ ── len | Enc([8=audio-start]|[9=audio-stop], cmd) ──▶ │
  │ ◀──────── len | Enc([rate][ch][bits], "ob-audio-hdr") │  grid audio: host output
  │ ◀──────── len | Enc([u32 len][pcm16 stereo], adata) ─ │  -> viewer, 16-bit stereo
  │ ── len | Enc([10=list]|[11+name=fetch], cmd) ───────▶ │  remote file browser:
  │ ◀──────── len | Enc([{n,s,t}...], "ob-screen-filelist") │  share-root listing /
  │ ◀──────── len | Enc(Begin/chunks/End, file AADs) ──── │  file pulled back
  │ ── len | Enc([3=move][u16 xN][u16 yN], "ob-screen-cmd") ▶ │  click-to-control:
  │ ── len | Enc([4=button]/[5=wheel]/[6=key]/[7=release]) ▶ │  injected on host
  │ ── len | Enc([1=begin][idx][name][size][sha256], file) ▶ │
  │ ── len | Enc([u32 len][chunk], "ob-screen-filedata") ▶ │  file-drop relay:
  │ ── len | Enc([2=end][idx], "ob-screen-file") ─────────▶ │  verify + write to
  │ ◀──────── len | Enc([3=ack][idx][ok], "ob-screen-file") │  Downloads\OpenBorders
  │ ── len | Enc([0=quit]|[2=stop], "ob-screen-cmd") ──────▶ │
```

- **Auth = the grid key.** Key derivation and AES-256-GCM are the same
  `CryptoSession` as the mesh (PBKDF2 of the grid key), with per-class AADs
  (`ob-screen-hello` / `-ack` / `-cmd` / `-frame`). The hello is encrypted
  *before* the server reveals anything — a wrong-key peer is refused at the
  gate and never sees the monitor list (self-test step 11 asserts both
  directions).
- **Framing:** every message is `[u32 LE len][ciphertext]`; length caps:
  hello/cmd 4 KiB, ack 1 MiB, frame 8 MiB. Commands: `0`=quit,
  `1`=view (+ `u32 LE` monitor index; replaces any current capture),
  `2`=stop, `3`–`7`=input passthrough (see below), `8`/`9`=grid audio
  start/stop, `10`=file list, `11`=file fetch, `12`=**CAD request** (v2.1 —
  the viewer's CAD button asks the host to raise its secure desktop; the
  host relays to the optional SAS helper service, `OpenBorders.Svc`). Frames are
  JPEG q65 from GDI `CopyFromScreen` at ~20 fps with tile-hash dedupe
  (skip / delta rects / keyframe — self-test step 15).
- **Input passthrough (phase 2, click-to-control):** cmd kinds extend with
  `3`=move (`u16` x/y normalized 0..65535 *within the viewed monitor*; host
  maps `DenormalizeWithin` → virtual desktop → `MoveAbsolute`),
  `4`=button (`u8` 0=left/1=right/2=middle + down), `5`=wheel (`i16`
  ±120/notch), `6`=key (`i32` vk, `u16` scan, flags: bit0 up, bit1
  extended), `7`=release-all. Injection is stamped with the OBMK echo
  marker, so the host's own hooks let these through **without edge handoff
  or re-forwarding** — controlling a remote screen never yanks focus around
  and never leaks input to other peers. Input is accepted only while a view
  is active on that connection; on disconnect or control loss (alt-tab,
  toggle off) the host runs `ReleaseAll` — stuck-key safety, same rule as
  mesh handoff.
- **File-drop relay (phase 3):** drag files from Explorer onto the viewer's
  picture and each file ships over the same sideband: `Begin` =
  `[1][u32 fileIndex][u32 nameLen][name][u64 size][sha256]` under AAD
  `ob-screen-file`, then 256 KiB chunks `[u32 chunkLen][bytes]` under
  `ob-screen-filedata`, then `End` = `[2][u32 fileIndex]`. The host
  reassembles, checks size + SHA-256, sanitizes the name (directories
  stripped, invalid chars → `_`, reserved device names prefixed, ≤200 chars —
  a drop can never escape the drop dir) and writes it to
  `%USERPROFILE%\Downloads\OpenBorders` (collision → `" (1)"` suffix), then
  acks `[3][u32 fileIndex][u8 ok]` under `ob-screen-file`. 100 MB per-file
  cap (MWB parity); refused files are never written.
- **Latency probe:** while connected the viewer pings at 1 Hz — `[u64
  TickCount64]` under AAD `ob-screen-ping`; the host echoes the bytes
  verbatim and the viewer shows the round trip in milliseconds next to
  fps/KB-s. Self-test step 11b asserts the echo comes back.
- **Grid audio (VB-Cable over the network):** cmd kinds `8`=start /
  `9`=stop turn the host's output audio into a stream on that viewer
  connection: WASAPI loopback capture normalized to 16-bit stereo PCM —
  a one-time `ob-audio-hdr` (`[u32 rate][u16 ch][u16 bits]`), then
  `[u32 pcmLen][pcm]` chunks under `ob-audio-data` (~192 KB/s at
  48 kHz). Same AES-GCM session, same grid-key auth — the encrypted
  sibling of VBAN (reverse-engineering notes: `docs/VBCABLE-RE.md`).
  Self-test step 13 plays a local tone and asserts the PCM arrives.
- **Dirty-rect dedupe (perf):** the host runs ONE capture loop per monitor,
  shared by every viewer watching it. Each frame is hashed in 64px tiles;
  unchanged tiles are never re-encoded, so a static desktop costs a single
  keyframe and then zero traffic. Partial changes go out as delta frames
  (only the merged dirty rects, each a JPEG); viewer joins and >60%-area
  changes get a full keyframe. Deltas are exact at tile granularity and
  TCP+AEAD make loss/desync impossible, so a viewer's canvas stays
  pixel-perfect with no refresh timer. Self-test step 15 covers the
  differ, the combiner, and the capture decisions on synthetic frames.
- **Remote file browser (pull side):** cmd `10` = list the share root
  (the drop folder) → JSON `[{n,s,t}]` under `ob-screen-filelist`; cmd
  `11`+name = fetch one file → the drop-relay Begin/chunks/End mirrored
  in the S→C direction (same AADs), SHA-256 verified client-side, written
  locally sanitized + collision-suffixed, acked `[3][idx][ok]` back.
  Sanitized name + path-containment check: a fetch can never escape the
  share root; 100 MB cap both ways. Self-test step 14 covers listing,
  byte-identity, and traversal refusal.
- **Firewall:** `Program.cs` adds a best-effort rule for the sideband port
  alongside the grid/pairing rules.
- Not part of the mesh protocol: no new `PacketType`s, no topology exchange —
  the viewer learns the peer's layout from the encrypted ack.

## 12. Versioning rules

1. Additive changes (new packet type, new payload field at the end) → keep
   the current version; old peers ignore what they don't know.
2. Semantic changes (renamed fields, changed units, new crypto) → bump
   `ProtocolVersion`; mismatch ⇒ `Error(VersionMismatch)` + close.
3. Never reuse a renumbered type value.

## PacketType 22 - SwarmRoster (v2.6)

Opaque payload produced by `SwarmRosterCodec.Build` (Core/SwarmRoster.cs;
design: docs/SWARM.md):

```
[u32 version = 1][u32 masterId][u16 count]
per member: [u32 id][u16 nameLen][name UTF-8][u16 ipLen][ip UTF-8]
            [i32 port][i16 gridX][i16 gridY][u8 flags]
```

Broadcast by the master (brain machine) on every link-up (throttled 1/s);
peers adopt it as relative neighbor cells and reload the mesh - the full mesh
falls out of the existing higher-id dial rule. Flags (bit tests, append-only):
1 FMaster, 2 FSyncEnabled, 4 FCanTakeFocus, 8 FAgentReady. Old builds parse
the unknown type as empty and ignore it.
