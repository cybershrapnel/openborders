using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OpenBorders.Core;

/// <summary>
/// Hot rollover (v2.5): fetch a new build, verify it, and hand the running
/// exe over to a detached child that replaces + relaunches it — so an
/// operator (or the brain, on the operator's behalf) can update a machine
/// without touching it. Child mode:
///   OpenBorders.exe --rollover &lt;staged&gt; &lt;target&gt; &lt;pid&gt; [--force-after N]
/// Safety: sha256 verification (before spawn AND after copy), MZ-header
/// check, loopback/LAN-only http, target-directory writability preflight,
/// .prev backup of the old exe (one generation), bounded force-kill, and a
/// rollover log in %TEMP% for post-mortems.
/// </summary>
internal static class HotRollover
{
    internal const long MaxDownloadBytes = 200L * 1024 * 1024;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool DeleteFileW(string path);

    internal static string StageDir => Path.Combine(Path.GetTempPath(), "OpenBorders-update");
    internal static string RolloverLog => Path.Combine(Path.GetTempPath(), "OpenBorders-rollover.log");

    internal static void Log(string msg)
    {
        try
        {
            File.AppendAllText(RolloverLog,
                DateTime.UtcNow.ToString("o") + " | pid" + Environment.ProcessId + " | " + msg + Environment.NewLine);
        }
        catch { /* the rollover path must never throw on logging */ }
    }

    internal static string Sha256File(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>Plain http is allowed only for loopback + RFC1918/ULA hosts
    /// (LAN distributors); anything routable must be https.</summary>
    internal static bool IsLoopbackOrLanHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out IPAddress? ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        byte[] b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (b[0] == 10) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        }
        else if ((b[0] & 0xFE) == 0xFC) return true; // IPv6 ULA fc00::/7
        return false;
    }

    /// <summary>Download + verify. Returns (stagedPath, sha256, size).
    /// Deletes the staged file and throws on sha mismatch or a non-PE body.
    /// bearerToken: optional auth for private-repo asset URLs (api.github.com
    /// .../releases/assets/N with Accept: application/octet-stream); it is
    /// masked in audits and never persisted.</summary>
    internal static async Task<(string Staged, string Sha, long Size)> DownloadAsync(
        string url, string? bearerToken, string? expectedSha)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
            throw new ArgumentException("url is not absolute");
        if (u.Scheme != Uri.UriSchemeHttps && !IsLoopbackOrLanHost(u.Host))
            throw new ArgumentException("http is only allowed for loopback/LAN hosts; use https for anything else");

        Directory.CreateDirectory(StageDir);
        string staged = Path.Combine(StageDir, "OpenBorders-" + Guid.NewGuid().ToString("N") + ".exe");

        using (HttpClient http = new())
        {
            http.Timeout = TimeSpan.FromMinutes(5);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenBorders-rollover/1");
            if (!string.IsNullOrEmpty(bearerToken))
            {
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                http.DefaultRequestHeaders.Accept.ParseAdd("application/octet-stream");
            }
            using HttpResponseMessage resp =
                await http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long? declared = resp.Content.Headers.ContentLength;
            if (declared > MaxDownloadBytes) throw new InvalidDataException("download exceeds the 200 MB cap");
            await using (FileStream fs = File.Create(staged))
            {
                await resp.Content.CopyToAsync(fs).ConfigureAwait(false);
            }
            long size = new FileInfo(staged).Length;
            if (size > MaxDownloadBytes)
            {
                File.Delete(staged);
                throw new InvalidDataException("download exceeds the 200 MB cap");
            }
            byte[] magic = new byte[2];
            using (FileStream hf = File.OpenRead(staged)) hf.ReadExactly(magic);
            if (magic[0] != (byte)'M' || magic[1] != (byte)'Z')
            {
                File.Delete(staged);
                throw new InvalidDataException("body is not a Windows executable (no MZ header) - wrong URL or an error page");
            }
        }

        string sha = Sha256File(staged);
        if (!string.IsNullOrEmpty(expectedSha) &&
            !sha.Equals(expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(staged);
            throw new InvalidDataException("sha256 mismatch: expected " + expectedSha.Trim() + " got " + sha);
        }
        // Strip any Mark-of-the-Web stream so the unattended relaunch never
        // trips SmartScreen (best effort - NTFS-only, harmless otherwise).
        try { DeleteFileW(staged + ":Zone.Identifier"); } catch { }
        return (staged, sha, new FileInfo(staged).Length);
    }

    /// <summary>The exe this process runs from + whether its directory is
    /// writable (an update cannot replace the exe otherwise).</summary>
    internal static (string Exe, bool Writable) Preflight()
    {
        string exe = Environment.ProcessPath
            ?? Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("cannot determine the current executable path");
        bool writable = false;
        string? dir = Path.GetDirectoryName(exe);
        if (dir != null)
        {
            try
            {
                string probe = Path.Combine(dir, ".ob-rollover-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                writable = true;
            }
            catch { }
        }
        return (exe, writable);
    }

    /// <summary>Spawn the detached rollover child (this same exe, headless
    /// --rollover mode). Returns the child's pid as a string.</summary>
    internal static string SpawnRolloverChild(string staged, string targetExe, int pid, int forceAfterSeconds = 30)
    {
        string exe = Environment.ProcessPath
            ?? Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("cannot determine the current executable path");
        string args = "--rollover \"" + staged + "\" \"" + targetExe + "\" " + pid
            + " --force-after " + forceAfterSeconds;
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(targetExe) ?? StageDir,
        };
        using Process? p = Process.Start(psi);
        if (p == null) throw new InvalidOperationException("rollover child failed to start");
        Log("spawned rollover child pid=" + p.Id + " args=" + args);
        return p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Child mode — runs INSTEAD of the app (dispatched from
    /// Program.cs before any GUI/mutex/config). Waits for the old instance
    /// to exit (bounded, then force-kill), backs the old exe up as .prev,
    /// replaces it with the staged build, re-verifies the sha, relaunches,
    /// and keeps the staged file for rollback.</summary>
    internal static int RunChild(string[] args)
    {
        // args: --rollover <staged> <target> <pid> [--force-after N]
        try
        {
            string staged = args[1];
            string target = args[2];
            int pid = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
            int forceAfter = 30;
            for (int i = 4; i < args.Length - 1; i++)
                if (args[i].Equals("--force-after", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(args[i + 1], out forceAfter);

            Log("child start: staged=" + staged + " target=" + target + " waiting_pid=" + pid);
            if (!File.Exists(staged)) { Log("ABORT: staged file missing"); return 2; }
            if (!File.Exists(target)) { Log("ABORT: target exe missing"); return 2; }
            string shaStaged = Sha256File(staged);

            // 1. Wait for the old instance to exit; force-kill past the bound.
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < forceAfter)
            {
                try { Process.GetProcessById(pid); }
                catch (ArgumentException) { break; } // already gone
                Thread.Sleep(250);
            }
            try
            {
                using Process? old = Process.GetProcessById(pid);
                if (!old.HasExited)
                {
                    Log("force-killing stuck pid=" + pid);
                    old.Kill(entireProcessTree: true);
                    old.WaitForExit(5000);
                }
            }
            catch (ArgumentException) { }

            // 2. Replace the exe (backup + copy + re-verify), retrying while
            //    the OS/AV holds the old file.
            bool replaced = false;
            for (int attempt = 0; attempt < 20 && !replaced; attempt++)
            {
                try
                {
                    string prev = target + ".prev";
                    try
                    {
                        if (File.Exists(prev)) File.Delete(prev);
                        File.Move(target, prev); // keep one generation for rollback
                    }
                    catch { /* backup is best effort */ }
                    File.Copy(staged, target, true);
                    if (!Sha256File(target).Equals(shaStaged, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("sha mismatch after copy");
                    replaced = true;
                }
                catch (Exception ex)
                {
                    Log("replace attempt " + attempt + " failed: " + ex.Message);
                    Thread.Sleep(500);
                }
            }
            if (!replaced)
            {
                Log("ABORT: could not replace target; restoring .prev if present");
                try
                {
                    string prev = target + ".prev";
                    if (File.Exists(prev)) File.Move(prev, target, true);
                }
                catch { }
                return 3;
            }

            // 3. Relaunch (shell-exec: the new instance gets a normal
            //    desktop/tray context), keep the staged file, exit clean.
            Log("launching " + target);
            var lpsi = new ProcessStartInfo(target)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(target),
            };
            Process.Start(lpsi);
            Log("relaunch ok; staged kept for rollback: " + staged);
            return 0;
        }
        catch (Exception ex)
        {
            Log("child fatal: " + ex);
            return 1;
        }
    }

    /// <summary>Spawn the detached restart child (this same exe, headless
    /// --restart mode). Returns the child's pid as a string.</summary>
    internal static string SpawnRestartChild(int pid, int forceAfterSeconds = 30)
    {
        string exe = Environment.ProcessPath
            ?? Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("cannot determine the current executable path");
        string args = "--restart " + pid + " --force-after " + forceAfterSeconds;
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? StageDir,
        };
        using Process? p = Process.Start(psi);
        if (p == null) throw new InvalidOperationException("restart child failed to start");
        Log("spawned restart child pid=" + p.Id + " args=" + args);
        return p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Child mode — runs INSTEAD of the app (dispatched from
    /// Program.cs before any GUI/mutex/config). Waits for the old instance to
    /// exit (bounded, then force-kill), then relaunches the SAME exe. No
    /// download, no replacement — a pure restart.</summary>
    internal static int RunRestartChild(string[] args)
    {
        // args: --restart <pid> [--force-after N]
        try
        {
            int pid = int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
            int forceAfter = 30;
            for (int i = 2; i < args.Length - 1; i++)
                if (args[i].Equals("--force-after", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(args[i + 1], out forceAfter);

            string exe = Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("cannot determine the current executable path");
            Log("restart child start: waiting_pid=" + pid + " exe=" + exe);

            // 1. Wait for the old instance to exit; force-kill past the bound.
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < forceAfter)
            {
                try { Process.GetProcessById(pid); }
                catch (ArgumentException) { break; } // already gone
                Thread.Sleep(250);
            }
            try
            {
                using Process? old = Process.GetProcessById(pid);
                if (!old.HasExited)
                {
                    Log("force-killing stuck pid=" + pid);
                    old.Kill(entireProcessTree: true);
                    old.WaitForExit(5000);
                }
            }
            catch (ArgumentException) { }

            // 2. Relaunch the same exe (shell-exec: normal desktop/tray context).
            Log("launching " + exe);
            var lpsi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe),
            };
            Process.Start(lpsi);
            Log("restart relaunch ok");
            return 0;
        }
        catch (Exception ex)
        {
            Log("restart child fatal: " + ex);
            return 1;
        }
    }
}