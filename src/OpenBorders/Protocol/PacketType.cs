namespace OpenBorders.Protocol;

/// <summary>
/// Wire message types. Values are part of the wire protocol (PROTOCOL.md) —
/// never renumber released values; add new ones at the end.
///
/// Focus model (see docs/ARCHITECTURE.md):
///   FocusGrant       "receiver, take input focus and land your cursor here;
///                     I will become driven by you" (edge handoff / hotkey)
///   FocusAck         grant response (ok/refused)
///   OwnerTook        broadcast by the machine that just took focus
///   Yield            "you are no longer my input target; park your cursor"
///   OwnerAll         broadcast: ALL-mode on/off + who the host is
/// </summary>
public enum PacketType : ushort
{
    Hello = 1,             // link init: identity + protocol version
    HelloAck = 2,          // link init response
    InputMouse = 3,        // mouse move / button / wheel event for the owner to inject
    InputKey = 4,          // keyboard event for the owner to inject
    FocusGrant = 5,        // focus handoff request (landing ratios in PA/PB)
    FocusAck = 6,          // grant response: OwnerId + ok flag
    OwnerTook = 7,         // broadcast: machine OwnerId now holds input focus
    Yield = 8,             // park your cursor; you are no longer my target
    OwnerAll = 9,          // ALL-mode broadcast: PData=1 on / 0 off, OwnerId=host
    Heartbeat = 10,        // presence, every 2s
    ClipboardAnnounce = 11, // "my clipboard changed to this format/size/hash"
    ClipboardRequest = 12,  // "send me the clipboard data you announced"
    ClipboardData = 13,     // clipboard payload chunk
    ClipboardEnd = 14,      // clipboard transfer complete (ok/fail)
    Bye = 15,               // graceful shutdown
    Error = 16,             // error notice (bad key, protocol version, etc.)
    Topology = 17,          // v2: monitor layout. Blob = u32 count + 20 bytes per
                            //   monitor (x,y,w,h i32 + isPrimary u32), virtual-
                            //   desktop pixels, in EnumDisplayMonitors order.
    KeyRotation = 18,       // v2: new grid-wide security key (u32 len + UTF-8
                            //   key). Receiver saves it, acks, restarts its mesh.
    KeyAck = 19,            // v2: "I have the new key" (rotator logs coverage;
                            //   peers that never ack must re-pair).
    FocusLock = 20,         // v2.1: grid-wide focus lock. PData = target machine
                            //   id (0 = unlock); Src = issuer. While locked, every
                            //   edge/chain handoff is suspended and all input
                            //   routes to the target (Session.ApplyFocusLock).
    AgentCred = 21,         // v2.4: agent-endpoint credential share (brain mode).
                            //   Payload = [u32 agentPort][u16 tokenLen][token UTF-8].
                            //   Sent over the encrypted mesh link on link-up when
                            //   AgentShareWithGrid is on, so the grid's brain can
                            //   route calls to this machine's agent endpoint.
                            //   In-memory only; dropped on link loss. Old peers
                            //   parse unknown types as empty payloads and ignore.
    SwarmRoster = 22,       // v2.6: swarm roster (unified grid). The master
                            //   (brain machine) broadcasts the canonical
                            //   member list + layout; peers adopt it as
                            //   relative neighbor cells (docs/SWARM.md).
                            //   Payload = opaque SwarmRosterCodec bytes.
                            //   Old peers parse unknown types as empty and ignore.
}

public static class MachineIds
{
    public const uint None = 0;
    public const uint All = 0xFFFFFFFF; // broadcast target / ALL-mode pseudo-owner
    public const uint Max = 254;        // ids 1..254 are valid
}