# Reverse-Engineering Findings: Microsoft Garage Mouse Without Borders

What we learned tearing down the real MWB installed on this PC, the tooling
used, and how those findings shaped OpenBorders. The full decompiled C#
(~18.9k lines) lives in `re/decompiled/` for later reference.

## 1. Tooling

| Tool | What | Where |
|---|---|---|
| **REA** (Reverse Engineer Anything) | agent-facing RE toolkit (CLI + MCP), v7.2.0 | npm global (`rea`); MCP registration in the 2070-rtx Hermes profile config (`mcp_servers.rea`) — loads on next Hermes restart; skill at `...\skills\reverse-engineer-anything\` |
| **ILSpy / ilspycmd** | .NET decompiler → readable C# | `%USERPROFILE%\.dotnet\tools\ilspycmd.cmd` (note: only a `.cmd` shim exists, no `.exe`) |
| **.NET SDK 10.0.405** | build tooling for our reimplementation | dev machine had it installed outside the default location (not on PATH) |

MWB is **managed code**: all three executables are .NET Framework 4.5
(`BSJB` header + mscoree). That made ILSpy decompilation the right tool — we
got near-source C# instead of fighting a native disassembler. (REA's engines
— Ghidra/IDA/etc. — are bring-your-own and weren't needed for managed targets;
`rea doctor` confirms the catalog: 231 CLI commands, 288 MCP tools.)

Decompile commands used:

```
ilspycmd "C:/Program Files (x86)/Microsoft Garage/Mouse without Borders/MouseWithoutBorders.exe" -p -o re/decompiled/mwb-main
# ... same for MouseWithoutBordersHelper.exe → mwb-helper, MouseWithoutBordersSvc.exe → mwb-svc
```

## 2. MWB architecture (as decompiled)

Three processes:

| Process | Role |
|---|---|
| `MouseWithoutBorders.exe` | everything that matters: input hooks, injection, wire protocol, edge switching, clipboard over a second socket |
| `MouseWithoutBordersHelper.exe` | .NET Remoting/IPC relay for clipboard **and drag-drop** between Explorer instances + the status-dot UI |
| `MouseWithoutBordersSvc.exe` | Windows service: installs firewall rules, launches processes into the input desktop session (elevation/SAS support) |

Key files in `re/decompiled/mwb-main/`:

| File | Contents |
|---|---|
| `MouseWithoutBorders/Common.cs` | ~5.8k lines: protocol dispatch, crypto, edge-switch state machine, `nextMachine` relay chaining, fake-cursor show/hide |
| `SocketStuff.cs` | TCP listener/connect, the random-echo handshake, registry-backed settings |
| `InputHook.cs` | WH_MOUSE_LL / WH_KEYBOARD_LL capture, hotkey tap detection |
| `InputSimu.cs` | SendInput injection, 0–65535 absolute mapping, `RealData` echo flag, Ctrl+Alt+Del routing to the service |
| `DATA.cs`, `MOUSEDATA.cs`, `KEYBDDATA.cs`, `PackageType.cs`, `ID.cs`, `SharedConst.cs` | wire types |
| `MouseWithoutBorders.Properties/Setting.cs` | config accessors (registry) |

## 3. Ports & live topology

- **15100** = clipboard server (`BasePort` in SharedConst) — separate sockets
  per peer for clipboard traffic.
- **15101** = message/input server — all mouse/keyboard/focus traffic.
- Confirmed live on this PC via netstat while MWB was running: listening on
  both; established connections to peers `192.168.1.109`, `192.168.1.111`,
  `192.168.7.109`, `192.168.7.216` (this PC is dual-homed `192.168.1.214` /
  `192.168.7.214`). All inter-PC input traffic observed on 15101.

OpenBorders uses a single port **15200** for everything (input + focus +
clipboard packets share the encrypted mesh) — one connection per peer instead
of MWB's two socket families, and deliberately clear of MWB's ports so both
apps can coexist during transition.

## 4. MWB wire protocol (summary)

- Fixed **32-byte `DATA` records** (64-byte "big" variant for clipboard
  chunks). No length prefix — the record size *is* the framing.
- `PackageType` enum tags every record; `MOUSEDATA`/`KEYBDDATA` carry events.
- Mouse wire event codes = **WM_MOUSE* IDs offset by 512** (e.g. WM_MOUSEMOVE
  0x200 → 0x400-range codes).
- Absolute coordinates in **0–65535 space**, mapped against the virtual
  desktop.
- `RealData` flag marks injected (echo) events so hooks don't re-forward.
- Broadcasts (`SkSend`) go to a machine id or ALL, with a global package id
  for dedup at every receiver.

## 5. MWB crypto (and why we improved it)

From `Common.cs` (~lines 3100–3280):

- AES with **PBKDF2, 50,000 iterations**, salt = the string
  `"18446744073709551615"` (i.e. ulong.MaxValue as text).
- **Fixed IV** derived from a constant — every packet under one key uses the
  same IV. For a stream/CBC-style CryptoStream over TCP this is a genuine
  weakness (identical plaintext prefixes leak; IV reuse is catastrophic for
  any mode where it matters).
- Key proof = **random-echo handshake**: client sends 10 handshakes with
  random 64-byte payloads; the peer returns them *inverted*; a match proves
  both sides hold the same key.
- Config in registry: `HKCU\SOFTWARE\Microsoft\MouseWithoutBorders`
  (`Setting.cs` LoadInt/LoadString helpers).

OpenBorders keeps the trust model (shared passphrase = "security key") but:

| | MWB | OpenBorders |
|---|---|---|
| KDF | PBKDF2 50k, fixed salt string | PBKDF2-HMAC-SHA256 **150k**, versioned salt |
| Cipher | AES, fixed IV, stream over TCP | **AES-256-GCM**, per-packet nonce (random prefix ‖ counter), header as AAD |
| Integrity | none (no MAC) | **authenticated** — tampering kills the link |
| Key proof | 10 echo rounds | 1 GCM-authenticated Hello echo round |
| Config | registry | JSON file |

## 6. Behavior we reproduced (and where we differ)

- **Screen matrix**: 4 adjacency slots `[left, right, up, down]` with
  circular wrap — reproduced as `NeighborSide` + `RequestFocusTo`.
- **Edge switching**: `MoveToMyNeighbourIfNeeded` compares cursor position
  against desktop/primary bounds; reproduced in `InputHooks` (Owner mode
  watches WM_MOUSEMOVE against virtual-screen bounds).
- **Relay chaining**: a controlled machine at the far edge tells the host to
  chain to *its* neighbor (`nextMachine` packet); reproduced via relay
  parking in `Session`.
- **Hotkeys**: Ctrl×4 tap → all-PC mode; Ctrl+Alt+F1..F4 → machine switch;
  Ctrl+Alt+Lock/Settings/Capture specials; Ctrl+Alt+Del routed to the Svc.
  We reproduce the first three groups (F1..F4, Ctrl×4, plus Ctrl+Alt+S/Q and
  Win+L take-back). **Ctrl+Alt+Del/SAS is not reproducible without a service**
  — documented as a v2 item in MODDING.md.
- **ALL-mode**: MWB's Ctrl×4 → `SwitchToMultipleMode` → `DesMachineID =
  ID.ALL`: every machine's input stays native and is broadcast to everyone;
  receivers accept `des == me || des == ALL` **from any peer** (no host
  concept anywhere in the receive path). We first built a host-gated variant
  that locked ALL-mode peers out (their input was suppressed *and* dropped)
  and dropped key-UP events for the "host" (stuck keys on every peer); both
  fixed to MWB semantics, regression-covered by self-test step 7.
- **Fake cursor**: MWB shows/hides a fake cursor while a machine is driven;
  we park+hide the real cursor instead (simpler, same user-visible effect).
- **Echo suppression**: MWB `RealData` bool; we use the `dwExtraInfo` "OBMK"
  marker (thread-safe across mesh/UI threads).

## 7. MWB quirks & bug classes observed (avoid these)

1. **Fixed IV** — see §5.
2. **Stuck modifiers**: held keys during handoff can stick if the driver
   dies mid-stream; we `ReleaseAll()` on every focus change. (We hit this
   exact bug class ourselves in v1: the ALL-mode host path forwarded key-DOWN
   events only, stranding key-UPs on every peer — fixed, see §6.)
3. **Two socket families** (15100/15101) with separate handshakes — more
   moving parts, more failure modes; we use one mesh.
4. **Pointer acceleration** applies to injected relative moves on machines
   with "Enhance pointer precision" (observed live: a 40 px synthetic move
   landed ~59–87 px depending on thread/timing). Our self-test step 3
   therefore asserts *direction and nonzero movement*, not exact pixel
   counts. MODDING.md documents the absolute-move fallback idea.
5. **Helper Remoting IPC** (clipboard/drag-drop between Explorer instances)
   is the most intricate part of the original (COM + .NET Remoting + drag
   source/dataobject plumbing). Deliberately out of scope for v1 — it's the
   first thing to add if cross-machine file drag-drop is wanted; the decompiled
   `mwb-helper/` tree is the reference.

## 8. Where the decompiled reference lives

```
re/decompiled/mwb-main/     MouseWithoutBorders.exe   (start with Common.cs)
re/decompiled/mwb-helper/   MouseWithoutBordersHelper.exe (drag-drop relay reference)
re/decompiled/mwb-svc/      MouseWithoutBordersSvc.exe    (firewall + elevation reference)
```

These are ILSpy output — readable but not idiomatic; use them to answer
"how did the original do X" questions (e.g. exact edge-detection bounds
math, the ShakeHand clipboard header, drag-drop data formats). They are
reference material only; nothing in `src/` depends on them.