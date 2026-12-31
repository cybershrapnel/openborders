# Brain mode (freefall variant) — the grid orchestrator

**Shipped v2.4.0.** Brain mode turns the OpenBorders app on the **main PC** into a
freefall-style BRAIN for the linked-machine grid: an operator (Hermes, a script,
any token holder) talks to the brain, and the brain routes actions to the other
machines' agent endpoints. The brain is the orchestrator — the operator addresses
it as "do X on machine Y", never reaches around it (though the **direct path
still exists**: `obctl`/`obcall` → any machine's agent endpoint on 15411 keeps
working exactly as before; both paths are first-class).

```
                       ┌────────────────────────── main PC (OpenBorders app) ─────────────────────────┐
 Hermes / operator ──▶ │  BrainServer :15412 (loopback bind by default)                                │
   JSON-lines + token  │   • dry-run default (freefall): input-gated actions planned, not routed        │
                       │   • act / act_batch (≤8 steps, per-step results, early stop) / release / finish│
                       │   • brain-audit.log (tokens masked, never logged)                              │
                       │        │ routes with peer tokens shared over the mesh                          │
                       │        ▼                                                                        │
                       │  Session (mesh :15200) ◀── AgentCred=21 shares (opt-in, encrypted link) ──┐    │
                       └──────────────────────────────────────────────────────────────────────────│────┘
                                                                                                   ▼
                                        laptop agent endpoint :15411 (AgentServer)  ◀── routed calls
```

## Freefall → our variant (mapping)

| freefall (canonical)            | OpenBorders brain variant                                        |
|---------------------------------|------------------------------------------------------------------|
| Python BRAIN process            | `Core/BrainServer.cs` inside the app on the main PC               |
| Swift/Rust CLIENT per machine   | each machine's `AgentServer` (:15411, token auth, audit)          |
| WebSocket protocol v1 + schema  | JSON-lines TCP, same envelope shape as the agent protocol (v1)    |
| client registry                 | the mesh grid: peers + AgentCred token shares over the encrypted link |
| dry-run DEFAULT mode            | `live:false` default — gated methods planned, never routed        |
| `act_batch` (≤8) + per-step results + early stop | `act_batch` — same caps, same semantics, steps may target *different machines* |
| `finish` (planner terminal)     | `finish` — session summary (actions/ok/dry + recent tail)         |
| executor vocabulary             | the agent endpoint's methods (click/drag/type/key/...) — unchanged |

**Modified logic for our linked machines** (the deltas freefall doesn't have):
machine resolution by grid id/name/`self`; credentials auto-exchanged over the
mesh instead of configured; the target's own `AgentDryRun` (Live control) is a
**second lock** — even a live-routed input call is refused there while the
target has Live control off; loopback-default bind because the brain can drive
the whole grid.

## Setup

1. **Main PC**: Setup → *Brain (freefall variant)* → enable → token auto-generates
   (or paste one) → Save & connect. Bind stays `127.0.0.1` unless you deliberately
   set a LAN IP. For the brain to drive **itself**, Agent mode must also be on here.
2. **Each peer to be controlled**: Setup → Agent mode → tick **"Share my agent
   token with grid peers"** → Save & connect. The share rides the encrypted mesh
   link on link-up (in-memory only; dropped on link loss; re-sent on every
   re-link). Peers without the tick are simply not routable.
3. Operator side: point a JSON-lines client at the brain (see below).

## Wire (brain protocol v1)

```
C→S: {"method":"auth","token":"<brain token>"}        (first line; failure closes)
S→C: {"ok":true,"brain":"ob-brain/1","variant":"freefall-mesh","machine":...,"machine_id":...,"protocol":1}
C→S: {"id":N,"method":"m","args":{...}}
S→C: {"id":N,"ok":true,"result":{...}}  |  {"id":N,"ok":false,"error":"..."}
```

Methods:

- `ping` — liveness + identity + uptime.
- `status` — brain info, `dry_run_default`, `agent_share_with_grid`, `self_agent`
  (enabled/port/has_token), `peers[]` (id/name/ip/port — **never tokens**).
- `machines` — addressing view: `self` + `peers[]` with `agent_ready`.
- `act` — `{machine: <id|"name"|"self">, method: <agent method>, args: {...}, live?: bool}`
  - gated methods (click/move/scroll/type/key/drag/mouse_down/mouse_up/open)
    with `live` unset/false → `{dry_run:true, plan...}`, nothing routed;
  - everything else (shell/clipboard/observation/release) routes immediately
    (agent-mode posture — data-side actions stay live);
  - `live:true` routes gated methods — the target's Live control gate still applies.
- `act_batch` — `{rationale, steps:[{machine, method, args}...], live?: bool}`, ≤8 steps:
  - dry (default): **fully planned, nothing routed** (the batch is the plan unit);
  - live: ordered execution, per-step results `{index, machine, method, ok, result?/error?, ms}`,
    early stop on the first failed step (`stop_note`).
- `release` — `{machine}` → routes `release_input` (panic brake; never gated).
- `finish` — session summary since brain start: `{actions, ok, dry_planned, started_utc, recent[]}`.

Operator client: `driverlab/obcall.py` (token via `OB_AGENT_TOKEN` env, `--port 15412`):

```
python obcall.py 127.0.0.1 act --port 15412 '{"machine":"self","method":"ping"}'
python obcall.py 127.0.0.1 act_batch --port 15412 '{"rationale":"...","steps":[...],"live":true}'
```

## Security posture

- Token auth, **fails closed** on an empty configured token (endpoint refuses to start).
- Loopback bind by default; LAN exposure is a deliberate `BrainBind` choice.
- Dry-run default at the brain level **and** the target's Live control gate
  (two locks for input injection).
- Peer tokens: shared only over the AES-GCM-authenticated mesh link, only to
  configured+paired peers, only with the explicit per-machine opt-in tick;
  held in memory only; masked in logs, never logged raw (both `agent-audit.log`
  and `brain-audit.log`).
- Every call — including auth failures and every route — is audit-logged on the
  brain **and** on the target machine.
- The brain adds no new trust: a peer is routable iff the grid key authenticates
  it (mesh link) **and** it opted into credential sharing.

## AgentCred wire (PacketType 21, append-only)

```
payload: [u32 agentPort LE][u16 tokenLen LE][token UTF-8]
header:  PData unused on the wire (port lives in the payload); Src = sender id
```

Sent by Session on link-up when `AgentModeEnabled && AgentShareWithGrid &&
AgentToken != ""`; received packets are stored per-peer (id → ip:port+token)
and fed to the brain; removed on link loss. Unknown-to-old-peers handling: a
pre-2.4 peer receiving AgentCred parses it as an empty payload (default case)
and ignores it — no crash, no misrouting (it just never shares back).

## Versioning

New packet type 21 (append-only, golden rule #1). No ProtocolVersion bump:
the change is additive; old peers interoperate (they ignore AgentCred and
simply don't send shares).

## Rollover from the brain (v2.5)

The brain can update any machine on the grid (including its own) with one
call. `update` is in the gated set, so `live:true` is required, and the
target's own Live-control gate is a second lock:

    act {machine: <id|"self">, method: "update",
         args: {url, sha256, confirm: true, token?}, live: true}

The answer arrives before the target exits (`rollover_scheduled`, child pid,
staged path, sha256). After the target relaunches, the mesh re-links and —
if the target opted in to sharing — credentials are re-shared automatically;
the machine reappears in `machines` on its own. Updating the brain's own
machine (`"self"`) takes the brain down with the app: the operator
reconnects to the new instance (that is expected, not a failure).

Distribution without GitHub tokens on the fleet: the main PC serves the new
exe over plain http on the LAN (allowed for RFC1918 hosts), and peers pull
from it — no bearer token ever reaches a peer.


## Static peer credentials (v2.5.1): routing without peer cooperation

`AppConfig.StaticPeerAgents` seeds the brain's routing table straight from
this machine's config — no share checkbox, no mesh AgentCred exchange needed
on the peer side. Each entry: `{MachineId, Name, Ip, Port, Token}` — the
peer's agent endpoint + its agent token (same trust level as AgentToken:
local config file only, never synced, masked in audits).

- Injected at Session start (before the brain), so `machines`/`act` see them
  immediately. A mesh-shared credential for the same id overwrites the entry
  on link-up (fresher ip/name); static entries SURVIVE link loss — the agent
  endpoint is independent of the mesh link.
- Invalid entries are skipped (own id, id 0, empty token, port <= 0).
- Self-test step28: injection filtering + a headless Session whose brain
  routes live to a local agent with zero mesh sharing, plus the gated-method
  double-gate through a static peer.

## v2.6 - unified swarm

- `machines` merges the swarm roster: EVERY machine in the unified grid is
  listed, not just credential-sharing peers. Roster-only entries carry
  `agent_ready: false`. New fields: `swarm_master_id`, `layout_sync`.
- The master (the BrainModeEnabled machine) broadcasts the canonical roster
  on every link-up; peers adopt it and dial every member. The brain sees the
  whole swarm even before agent credentials are shared.
- Details: docs/SWARM.md.
