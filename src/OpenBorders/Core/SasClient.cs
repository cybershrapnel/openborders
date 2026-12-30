using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpenBorders.Core;

/// <summary>
/// Client for the optional OpenBorders.Sas helper service (runs as SYSTEM).
/// Windows only honors SendSAS (Ctrl+Alt+Del) from a service process with the
/// SoftwareSASGeneration policy bit set — so the main app never touches
/// sas.dll itself; it hands the request to the helper over a loopback-only
/// TCP port ([u32 len][utf8 line] framing). The helper also owns the UAC
/// secure-desktop policy (PromptOnSecureDesktop), which needs HKLM writes
/// only SYSTEM/admin can do.
/// </summary>
public static class SasClient
{
    public const string ServiceName = "OpenBordersSas";

    /// <summary>Must match SasService.Port in OpenBorders.Svc.</summary>
    const int Port = 15399;

    /// <summary>The helper exe must sit next to the main app exe.</summary>
    public static string ServiceExePath =>
        Path.Combine(AppContext.BaseDirectory, "OpenBorders.Svc.exe");

    /// <summary>Send one line command to the helper; returns its one-line
    /// reply, or "ERR …" when the service is missing/unreachable (never
    /// throws — callers treat any ERR as "helper not installed").</summary>
    public static string SendCommand(string command, int timeoutMs = 2500)
    {
        try
        {
            using TcpClient tcp = new();
            tcp.Connect(IPAddress.Loopback, Port); // refused instantly when the service is absent
            tcp.ReceiveTimeout = timeoutMs;
            tcp.SendTimeout = timeoutMs;
            using NetworkStream ns = tcp.GetStream();

            byte[] cb = Encoding.UTF8.GetBytes(command);
            byte[] header = new byte[4 + cb.Length];
            BitConverter.GetBytes(cb.Length).CopyTo(header, 0);
            cb.CopyTo(header, 4);
            ns.Write(header);
            ns.Flush();

            byte[]? lenBuf = ReadExact(ns, 4);
            if (lenBuf == null) return "ERR no reply";
            int len = BitConverter.ToInt32(lenBuf, 0);
            if (len <= 0 || len > 4096) return "ERR bad reply length";
            byte[]? body = ReadExact(ns, len);
            return body == null ? "ERR short reply" : Encoding.UTF8.GetString(body);
        }
        catch (Exception ex)
        {
            return "ERR " + ex.GetType().Name;
        }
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

    /// <summary>(installed, running, human detail) via `sc query` — no admin
    /// needed to query.</summary>
    public static (bool Installed, bool Running, string Detail) QueryState()
    {
        try
        {
            Process p = Process.Start(new ProcessStartInfo("sc.exe", $"query {ServiceName}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            bool installed = p.ExitCode == 0;
            bool running = output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
            string detail = !installed ? "not installed" : running ? "installed · running" : "installed · stopped";
            return (installed, running, detail);
        }
        catch (Exception ex)
        {
            return (false, false, "query failed: " + ex.Message);
        }
    }

    /// <summary>Launch the helper's install/uninstall elevated (UAC prompt).
    /// Install also sets the SoftwareSASGeneration policy bit so the service
    /// may send SAS.</summary>
    public static string InstallElevated() => RunElevated("--install");

    public static string UninstallElevated() => RunElevated("--uninstall");

    static string RunElevated(string args)
    {
        try
        {
            if (!File.Exists(ServiceExePath))
                return "ERR OpenBorders.Svc.exe not found next to the app — redeploy";
            Process.Start(new ProcessStartInfo(ServiceExePath, args)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            return "elevated install launched — accept the UAC prompt";
        }
        catch (Exception ex)
        {
            return "ERR elevate failed: " + ex.Message;
        }
    }
}