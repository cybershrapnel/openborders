# SWARM.md — the unified grid (v2.6)

One layout, one mesh, every machine able to drive every other. This doc covers
the v2.6 "unified swarm" layer: the roster broadcast, layout sync (+ the dev
unsync escape hatch), the scan-detection notice, and the input-commandeer model.

## Topology: from star to full mesh

Pairing always goes through the master (the brain machine, `BrainModeEnabled`):
a guest is added to the MASTER's config only. Pre-v2.6 that left every guest
knowing only the master — a star. Edge handoffs, focus grants and screen
mirroring worked master<->guest, but guests could not see or reach each other.

v2.6 fixes this with a **roster broadcast**:

- The master builds the canonical roster: itself (cell `(0,0)`, the origin)
  plus every configured neighbor with its configured cell.
- It broadcasts the roster (PacketType 22, `SwarmRoster`) over the encrypted
  mesh to all peers — on **every link-up**, throttled to 1/s. That single
  trigger covers everything that changes membership or layout: pairing grants,
  key rotation, matrix chip drags (all of them end in a mesh restart +
  link-up).
- A peer **adopts** the roster: it computes each other member's cell relative
  to its OWN canonical cell (`canonical[other] - canonical[me]`), persists the
  result as its neighbor list, and reloads the mesh.

Because the mesh dial rule is "dial neighbors with a HIGHER machine id",
adopting the full roster turns the star into a **full mesh for free**:
4 machines => 6 links (1-2, 1-3, 1-4, 2-3, 2-4, 3-4), no duplicates, no
election. Every machine now sees every other machine in its matrix hub, and
cursor handoffs work machine-to-machine, not just through the master.

### Convergence (no feedback loops)

Adoption is diffed (`SwarmRosterCodec.Unchanged`): membership, endpoint and
cell must ALL match before a peer reloads its mesh. The master rebroadcasts on
every link-up — including the link-ups caused by adoption — but peers that
already match simply ignore the roster. The swarm settles in one round.

A small jitter (200-900 ms, the key-rotation pattern) delays the mesh reload
so a whole swarm adopting at once does not reconnect-storm the master.

## Layout sync + the dev unsync hatch

All machines share ONE canonical layout (the master's). `AppConfig.SwarmLayoutSync`
(default `true`) is the per-machine escape hatch for development:

- **Sync ON (default):** adopt the master's roster as described above.
- **Sync OFF:** keep the LOCAL layout/links. The machine tells the master it
  is unsynced (a 1-member state report over the mesh); the master logs it and
  marks the member `FSyncEnabled = 0` in its next roster. Edge behavior with
  an unsynced machine can glitch (cells disagree) — that is expected and is
  exactly why the hatch exists.

The master owns the canonical layout; unsync is visible and traceable in the
master's log and roster flags. (Full remote control of the flag from the
master's UI is phase 2.)

## Roster wire format (PacketType 22)

```
[u32 version = 1]
[u32 masterId]
[u16 count]
per member:
  [u32 id]
  [u16 nameLen][name UTF-8]
  [u16 ipLen][ip UTF-8]
  [i32 port]        ; mesh port (15200)
  [i16 gridX]       ; canonical cell, master-relative
  [i16 gridY]
  [u8 flags]
```

Flags (bit tests, append-only):

| bit | name           | meaning                                              |
|-----|----------------|------------------------------------------------------|
| 1   | `FMaster`      | member is the swarm master (broadcast origin)        |
| 2   | `FSyncEnabled` | member honors the canonical layout (dev: can be off) |
| 4   | `FCanTakeFocus`| member may commandeer input focus (policy, v2.6.1)   |
| 8   | `FAgentReady`  | member's agent credential is in the grid registry    |

Old builds parse the unknown packet type as an empty payload and ignore it —
incremental rollout is safe: new-build machines form the unified mesh while
old-build peers keep their star links (which still work).

## Scan detection ("someone is looking for us")

Every machine runs a resident **ProbeWatcher** (Core/ProbeWatcher.cs) on the
pairing UDP port (15201). It hears LAN machines broadcasting pairing probes —
even when no pairing window is open — and TrayApp pops a notice:

> *<name> (<ip>) is scanning the network for the swarm. Open a pairing window
> so it can join?*

Buttons: **Open pairing window** / **Not now** / **Don't ask again for this
IP** (persisted in `AppConfig.ProbeNotifyIgnoreIps`). `AppConfig.ProbeNotify`
(default `true`) disables the whole feature.

Port etiquette: the pairing HOST window owns UDP 15201 while open, so the
watcher **pauses** for the duration of a pairing window and rebinds after.
Probes carry the scanner's machine name (additive JSON field; old hosts
ignore it). The watcher never throws out of its loop; bind failures back off.

## Input commandeer model

With the full mesh + one canonical layout, ANY machine's mouse/keyboard can
commandeer focus on ANY other machine — edge handoffs and matrix chip jumps
work guest-to-guest, not just from the master. Per-machine policy
(`FCanTakeFocus`, "may this machine take focus from others") rides in the
roster flags and is enforced from v2.6.1; the roster carries the state now so
the UI/policy layer has something to bind to.

The master's physical input always overrides the app (unchanged since v2.3):
real local mouse movement reclaims focus no matter who is driving.

## Master conflict

Two machines with `BrainModeEnabled` would both claim master. v2.6 resolves
this conservatively: each master IGNORES any foreign roster (logged), so the
swarm keeps two independent canonical layouts rather than flapping. Unify by
turning brain mode off on exactly one machine.

## Self-test

Step 29 (hermetic): codec round-trip (fields, flags, names), garbage/version
rejection, PeerViews relative-cell math (including "I'm absent" => null), and
the Unchanged convergence diff (same => true; cell/endpoint/membership change
=> false).