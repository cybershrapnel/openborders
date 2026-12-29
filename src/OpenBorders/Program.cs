using OpenBorders.Core;
using OpenBorders.Ui;

namespace OpenBorders;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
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
            if (first.ShowDialog() != DialogResult.OK)
                return 0; // user cancelled first-run setup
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
        Application.Run(app);
        return 0;
    }
}