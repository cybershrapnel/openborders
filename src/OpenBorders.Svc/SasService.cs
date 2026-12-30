using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;

namespace OpenBorders.Svc;

/// <summary>
/// The service body: one LOOPBACK-ONLY TCP listener (127.0.0.1:15399) serving
/// CAD / UACSECURE / STATUS / PING commands from the (non-elevated)
/// OpenBorders app. Nothing off-machine can reach it, and everything it can
/// do (raise a Ctrl+Alt+Del screen, flip the UAC desktop policy) is something
/// someone at the console can do anyway.
///
/// Wire: [u32 len][utf8 command line]  ->  [u32 len][utf8 reply line].
/// (Named pipes were the first design, but .NET 10 removed the PipeSecurity
/// overloads of NamedPipeServerStream, and a default-ACL service pipe would
/// lock out non-elevated users — loopback TCP is simpler and equivalent.)
/// </summary>
public sealed class SasService : ServiceBase
{
    public const string ServiceNameConst = "OpenBordersSas";

    /// <summary>Must match SasClient.Port in the main app.</summary>
    internal const int Port = 15399;

    volatile bool _running;
    TcpListener? _listener;

    public SasService()
    {
        ServiceName = ServiceNameConst;
        CanStop = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        _running = true;
        Thread t = new(ListenerLoop) { IsBackground = true, Name = "sas-listener" };
        t.Start();
    }

    protected override void OnStop()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }
    }

    void ListenerLoop()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start(); // port taken -> unhandled on this thread -> service stops (app sees a clear failure)

        while (_running)
        {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch { return; } // listener stopped
            try { Handle(client); }
            catch { /* per-connection errors die here */ }
            finally { client.Dispose(); }
        }
    }

    void Handle(TcpClient client)
    {
        client.ReceiveTimeout = 5000;
        client.SendTimeout = 5000;
        using NetworkStream ns = client.GetStream();

        byte[]? lenBuf = ReadExact(ns, 4);
        if (lenBuf == null) return;
        int len = BitConverter.ToInt32(lenBuf, 0);
        if (len <= 0 || len > 4096) return;
        byte[]? cmdBuf = ReadExact(ns, len);
        if (cmdBuf == null) return;
        string cmd = Encoding.UTF8.GetString(cmdBuf).Trim();

        string reply;
        if (cmd.Equals("CAD", StringComparison.OrdinalIgnoreCase))
            reply = SasOps.SendSas()
                ? "OK"
                : $"ERR SendSAS failed (Win32 {Marshal.GetLastWin32Error()})";
        else if (cmd.Equals("PING", StringComparison.OrdinalIgnoreCase))
            reply = "OK";
        else if (cmd.StartsWith("UACSECURE:", StringComparison.OrdinalIgnoreCase))
            reply = SasOps.SetUacSecureDesktop(cmd);
        else if (cmd.Equals("STATUS", StringComparison.OrdinalIgnoreCase))
            reply = SasOps.Status();
        else
            reply = "ERR unknown command";

        byte[] rb = Encoding.UTF8.GetBytes(reply);
        byte[] header = new byte[4 + rb.Length];
        BitConverter.GetBytes(rb.Length).CopyTo(header, 0);
        rb.CopyTo(header, 4);
        ns.Write(header);
        ns.Flush();
    }

    static byte[]? ReadExact(NetworkStream ns, int n)
    {
        byte[] buf = new byte[n];
        int off = 0;
        while (off < n)
        {
            int read = ns.Read(buf, off, n - off);
            if (read <= 0) return null;
            off += read;
        }
        return buf;
    }
}