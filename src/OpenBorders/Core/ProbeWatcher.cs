using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace OpenBorders.Core;

/// <summary>Resident pairing-probe watcher (v2.6): hears LAN machines that
/// broadcast "probe" discovery messages even when NO pairing window is open,
/// so the operator gets told "someone is scanning for the swarm — open up?"
/// instead of the scan silently vanishing.

/// Lifecycle: Start() once; Pause() while a pairing window is open (the
/// window owns UDP 15201 — binding twice fails), Resume() after it closes.
/// The loop never throws out: bind failures back off 1 s (port busy), parse
/// failures are skipped, and handler exceptions are swallowed.
/// </summary>
public sealed class ProbeWatcher : IDisposable
{
    /// <summary>(source IP, machine name the probe carried — may be empty).</summary>
    public event Action<string, string>? ProbeHeard;

    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _paused;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(WatchLoop) { IsBackground = true, Name = "probe-watch" };
        _thread.Start();
    }

    /// <summary>Yield UDP 15201 (a pairing window is taking it over).</summary>
    public void Pause() => _paused = true;

    /// <summary>Re-bind after the pairing window closed.</summary>
    public void Resume() => _paused = false;

    private void WatchLoop()
    {
        while (_running)
        {
            if (_paused) { Thread.Sleep(250); continue; }
            UdpClient? udp = null;
            try
            {
                udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, PairingManager.UdpPort));
                udp.Client.ReceiveTimeout = 500;
                IPEndPoint any = new(IPAddress.Any, 0);
                while (_running && !_paused)
                {
                    if (udp.Available <= 0) { Thread.Sleep(50); continue; }
                    byte[] data;
                    try { data = udp.Receive(ref any); }
                    catch (SocketException) { break; } // socket torn down under us
                    PairMessage? msg = PairingManager.TryParseProbe(data);
                    if (msg == null) continue;         // not a probe / wrong version / garbage
                    // v2.6.6: file-log every probe heard — the "someone is
                    // scanning" popup is transient; this is the evidence trail
                    // for who is broadcasting and when.
                    try { Session.Log($"probe heard: {(msg.Name ?? "?")} ({any.Address})"); } catch { }
                    try { ProbeHeard?.Invoke(any.Address.ToString(), msg.Name ?? ""); }
                    catch { /* a UI handler must never kill the watcher */ }
                }
            }
            catch { /* port busy (window open / another app) — back off and retry */ }
            finally { try { udp?.Close(); } catch { } }
            if (_running && !_paused) Thread.Sleep(1000);
        }
    }

    public void Dispose()
    {
        _running = false;
        _paused = false;
        try { _thread?.Join(500); } catch { }
    }
}