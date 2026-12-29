# OpenBorders

Our own version of Microsoft Garage **Mouse Without Borders**: share one mouse,
keyboard and clipboard across multiple Windows PCs. Built from scratch in
C#/.NET 10 after a full reverse-engineering teardown of the original MWB
installation on this machine (see `docs/RE-FINDINGS.md`).

**Status: working.** All 7 self-test steps pass end-to-end (mesh + key-proof
handshake, edge handoff, mouse forwarding, keyboard forwarding, clipboard
sync, focus take-back). Verified on this PC 2026-12-29.

```
 ┌────────────┐   mouse/keyboard/clipboard   ┌────────────┐
 │  PC A      │ ───────────────────────────▶ │  PC B      │
 │  (owner)   │ ◀─────────────────────────── │  (driven)  │
 └────────────┘        focus handoff         └────────────┘
      push the cursor off a screen edge (or Ctrl+Alt+F2) and it reappears
      on the neighbor's screen, driving that machine.
```

## Run it

A self-contained single-file exe is built and ready — no .NET install needed:

```
C:\Users\shrap\openborders\OpenBorders.exe
```

First launch opens the **setup wizard**:

1. Name this machine, pick a unique machine id (1–254), port (default 15200).
2. A security key is auto-generated — **the same key must be entered on every
   machine** in the grid (it's the only shared secret; think of it as MWB's
   "security key").
3. Assign up to 4 neighbors to screen sides (Left/Right/Up/Down) with their
   host (IP or name), id and side.
4. Save → the app minimizes to the system tray. Right-click the tray icon for
   status, per-neighbor "Switch to", All-PC mode, clipboard toggle, setup and
   exit.

Port **15200** was chosen deliberately: the real MWB uses 15100/15101, so both
apps can run side by side during the transition.

> Coexistence note: two mouse-sharing apps both install global input hooks.
> That works (hooks chain), but two apps fighting over edge handoffs will be
> confusing. Run one grid at a time.

## Build from source

SDK: .NET 10.0.405 at `C:\Users\shrap\mqtools\dotnet` (**not** on the global
PATH — prefix your shell):

```bash
export PATH="/c/Users/shrap/mqtools/dotnet:$PATH"
cd C:/Users/shrap/openborders/src/OpenBorders

dotnet build                              # debug build
dotnet run -- --selftest                  # full end-to-end self-test (moves the real cursor ~15s)
dotnet publish -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true
# -> bin/Release/net10.0-windows/win-x64/publish/OpenBorders.exe (~52 MB)
```

The standalone exe needs no `DOTNET_ROOT`; a plain `dotnet build` output
(`bin/Debug/.../OpenBorders.exe`) DOES need `DOTNET_ROOT=C:\Users\shrap\mqtools\dotnet`
because the SDK lives outside `C:\Program Files\dotnet`.

## The self-test is the safety net

`dotnet run -- --selftest` runs **two full sessions in one process**
(A = machine id 1 on port 15200, B = machine id 2 on port 15201, loopback,
input hooks off, real message pump) and verifies the whole stack:

| Step | What it proves |
|------|----------------|
| 1 | TCP links come up, AES-GCM handshake + key proof succeed |
| 2 | Edge handoff: A grants focus, B lands the cursor at the edge, A parks |
| 2b | A's cursor is genuinely parked/hidden after handoff |
| 3 | Mouse moves: A forwards relative deltas, B injects them (cursor moves) |
| 4 | Keyboard: a key event is forwarded and injected by B |
| 5 | Clipboard: A announces content, B requests, receives chunks, applies it |
| 6 | Take-back: A reclaims focus, B yields, state resets |
| 7 | ALL mode (Ctrl×4): input broadcasts BOTH ways (A→B and B→A inject) |

**Run it after every change.** It caught five real bugs during development
(enum exact-match dispatch, clipboard echo-guard `&&`/`||`, sync-context
dependency, ALL-mode peer lockout, stuck key-UP events in ALL mode). See
`docs/MODDING.md` for how to extend it.

## Repository layout

```
openborders/
├── OpenBorders.exe              # ready-to-run self-contained build (win-x64)
├── README.md                    # this file
├── docs/
│   ├── ARCHITECTURE.md          # components, threading, focus state machine
│   ├── PROTOCOL.md              # wire format, crypto, packet table
│   ├── RE-FINDINGS.md           # what we learned reverse-engineering MWB
│   └── MODDING.md               # how to change things safely
├── re/
│   └── decompiled/              # ILSpy output of the real MWB (reference only)
│       ├── mwb-main/            #   MouseWithoutBorders.exe (~18.9k lines C#)
│       ├── mwb-helper/          #   MouseWithoutBordersHelper.exe
│       └── mwb-svc/             #   MouseWithoutBordersSvc.exe
└── src/OpenBorders/
    ├── OpenBorders.csproj       # net10.0-windows, WinForms, x64
    ├── Program.cs               # entry: --selftest | tray app | first-run wizard
    ├── SelfTest.cs              # the two-session end-to-end test
    ├── Protocol/                # PacketType, Packet (24B header), CryptoSession (AES-GCM)
    ├── Net/                     # PeerLink (one TCP peer), Mesh (listener + dialing)
    ├── Core/                    # Session (the brain), AppConfig (JSON config), ClipboardSync
    ├── Input/                   # Native (SendInput/Win32), Injector, InputHooks (LL hooks)
    └── Ui/                      # SetupForm (wizard), TrayApp (notify icon)
```

## Feature comparison vs. the original MWB

| Feature | MWB | OpenBorders v1 |
|---|---|---|
| Mouse/keyboard sharing across PCs | ✓ | ✓ |
| Shared security key | ✓ | ✓ (AES-256-**GCM**, MWB uses fixed-IV AES) |
| Edge handoff + screen matrix | ✓ 4 sides | ✓ 4 sides |
| All-PC mode (Ctrl×4) | ✓ | ✓ |
| Hotkeys Ctrl+Alt+F1..F4 / S / Q, Win+L take-back | partial | ✓ |
| Clipboard sync (text + image) | ✓ + drag-drop relay | ✓ (text + image; **no drag-drop relay yet**) |
| Ctrl+Alt+Del / SAS routing | ✓ (via service) | ✗ (needs a service; see MODDING.md) |
| Config storage | registry | JSON file (backupable/diffable) |
| Wire protocol | 32/64B fixed records | 24B header + GCM, versioned |
| Elevation-aware input | ✓ (helper svc) | ✗ (runs at user level) |

Deliberate non-goals for v1: drag-drop file relay, SAS/Ctrl+Alt+Del, per-user
certificates (the shared passphrase is the trust root, same as MWB).

## Known limitations (v1)

- **Clipboard sync is poll-based** (~350 ms latency, dedicated STA thread).
  Event-driven detection via a listener window is the documented upgrade path
  (see the header comment in `Core/ClipboardSync.cs`).
- **One cursor at a time per machine** (plus ALL-mode broadcasting). MWB's
  "stacked control" of multiple simultaneous drivers is not implemented.
- **No UAC/elevation awareness**: input forwarded to an elevated window on the
  target machine will be blocked by Windows UIPI unless OpenBorders itself
  runs elevated (and even then MWB's service does more).
- **Pointer acceleration** affects forwarded relative moves on machines with
  "Enhance pointer precision" on (injected moves get accelerated like real
  ones). Absolute-move fallback exists for handoffs; see MODDING.md.
- Self-test runs on one machine with a shared screen; multi-monitor geometry
  and real two-PC behavior are verified by hand (the protocol is identical).