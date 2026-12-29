# OpenBorders Wire Protocol v1

Everything on the wire is **encrypted and authenticated**. This document is
the contract between machines — if you change any of it, bump
`Packet.ProtocolVersion` and expect old peers to reject you with an
`Error(VersionMismatch)`.

Source of truth: `Protocol/PacketType.cs`, `Protocol/Packet.cs`,
`Protocol/CryptoSession.cs`, `Net/PeerLink.cs`.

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
| `HelloVersion` | protocol version (1) | same |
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
| 5 | `FocusGrant` | taker→giver | PA=landing ratioX, PB=landing ratioY (0..1000) |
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
- **Absolute move** (handoff landing only): PA/PB normalized 0..65535
  against the *virtual desktop*; receiver maps to its own screen.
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

## 8. Versioning rules

1. Additive changes (new packet type, new payload field at the end) → keep
   version 1, old peers ignore what they don't know.
2. Semantic changes (renamed fields, changed units, new crypto) → bump
   `ProtocolVersion`; mismatch ⇒ `Error(VersionMismatch)` + close.
3. Never reuse a renumbered type value.