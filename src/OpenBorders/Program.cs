using System.Diagnostics;
using OpenBorders.Core;
using OpenBorders.Ui;

namespace OpenBorders;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Headless hot-rollover child (v2.5): replace the running exe with a
        // staged build, verify, relaunch. Spawned by the agent's `update`
        // method; fully headless - no GUI, no mutex, no config.
        if (args.Length >= 4 && args[0].Equals("--rollover", StringComparison.OrdinalIgnoreCase))
            return HotRollover.RunChild(args);

        // Headless restart child (v2.6.14): wait for the old instance to exit,
        // then relaunch the SAME exe. Spawned by the agent's `restart` method;
        // fully headless - no GUI, no mutex, no config.
        if (args.Length >= 2 && args[0].Equals("--restart", StringComparison.OrdinalIgnoreCase))
            return HotRollover.RunRestartChild(args);

        // Headless end-to-end test (two sessions on loopback). See SelfTest.cs.
        if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
            return SelfTest.Run();

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        AppConfig cfg = AppConfig.Load();

        // Single instance per grid port. (The self-test runs two sessions on
        // purpose and bypasses this check entirely.)
        bool createdNew;
        using Mutex mutex = new(true, $"OpenBorders-Grid-{cfg.Port}", out createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                $"OpenBorders is already running for port {cfg.Port}.\n" +
                "Check the system tray, or exit the other instance first.",
                "OpenBorders", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        if (cfg.FirstRun)
        {
            using SetupForm first = new(cfg);
            // Cancel/close no longer kills the app: we drop to the tray with
            // the (fresh, valid) config and the user can reopen Setup from the
            // tray menu any time. "No tray icon after cancelling" was a real
            // complaint — the app used to exit here.
            if (first.ShowDialog() == DialogResult.OK)
                cfg = AppConfig.Load();
        }
        else
        {
            List<string> problems = cfg.Validate();
            if (problems.Count > 0)
            {
                // Config is broken (bad ids, missing key, ...): let the user fix it.
                Session.Log("config invalid on start: " + string.Join("; ", problems));
                using SetupForm fix = new(cfg);
                fix.ShowDialog();
                cfg = AppConfig.Load();
            }
        }

        using TrayApp app = new(cfg);

        // Best-effort firewall rules so peers can reach the listener (TCP)
        // and the pairing window (UDP). Needs admin to succeed; silently
        // skipped otherwise — README documents the manual one-liner.
        TryOpenFirewallPorts(cfg.Port);

        Application.Run(app);
        return 0;
    }

    private static void TryOpenFirewallPorts(int port)
    {
        try
        {
            EnsureFirewallRule($"OpenBorders input (TCP {port})",
                $"dir=in action=allow protocol=TCP localport={port}");
            EnsureFirewallRule("OpenBorders pairing (UDP 15201)",
                "dir=in action=allow protocol=UDP localport=15201");
            EnsureFirewallRule($"OpenBorders screens (TCP {port + 102})",
                $"dir=in action=allow protocol=TCP localport={port + 102}");
        }
        catch { /* best effort — never block startup */ }
    }

    private static void EnsureFirewallRule(string name, string addArgs)
    {
        try
        {
            // Only add when missing (netsh would otherwise accumulate duplicates).
            using Process? check = Process.Start(new ProcessStartInfo("netsh",
                $"advfirewall firewall show rule name=\"{name}\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            string output = string.Empty;
            if (check != null)
            {
                try { output = check.StandardOutput.ReadToEnd(); }
                catch { /* pipe race — treat as "rule not found" is wrong, so just skip adding */ output = "OK"; }
            }
            check?.WaitForExit(3000);
            if (output.Contains("No rules match"))
            {
                using Process? add = Process.Start(new ProcessStartInfo("netsh",
                    $"advfirewall firewall add rule name=\"{name}\" {addArgs}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                add?.WaitForExit(3000); // fails silently without admin — fine
            }
        }
        catch { /* best effort */ }
    }
}