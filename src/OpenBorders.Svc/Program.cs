using System.Diagnostics;
using System.ServiceProcess;

namespace OpenBorders.Svc;

/// <summary>
/// OpenBorders SAS/UAC helper service (runs as SYSTEM).
///
/// Windows only honors SendSAS (Ctrl+Alt+Del) from a service process running
/// as the current user or LocalSystem, with the SoftwareSASGeneration policy
/// allowing services (bit 0x1) — the same design Mouse Without Borders uses
/// (its MouseWithoutBordersSvc takes a "CAD" argument and calls Sas.dll's
/// SendSAS from the service). This service exposes a tiny named-pipe API:
///
///   CAD             -> SendSAS(false)
///   UACSECURE:0|1   -> HKLM PromptOnSecureDesktop (0 = UAC prompts render on
///                      the NORMAL desktop, where a remote viewer can see and
///                      click them; 1 = default secure desktop)
///   STATUS          -> "OK uac=&lt;0|1&gt; sasgen=&lt;n&gt;"
///   PING            -> "OK"
///
/// Install (elevated):   OpenBorders.Svc.exe --install
/// Uninstall (elevated): OpenBorders.Svc.exe --uninstall
/// </summary>
internal static class Program
{
    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant().Trim() : "service";
        switch (mode)
        {
            case "--install":
            case "install":
                return Install();
            case "--uninstall":
            case "uninstall":
                return Uninstall();
            case "cad":
                // Direct attempt — only honored if the policy/context allows;
                // the installed-service path is the reliable one.
                return SasOps.SendSas() ? 0 : 1;
            default:
                ServiceBase.Run(new SasService());
                return 0;
        }
    }

    static int Install()
    {
        string exe = Environment.ProcessPath ?? "";
        if (exe.Length == 0) { Console.Error.WriteLine("cannot resolve own path"); return 1; }

        int rc = RunSc($"create {SasService.ServiceNameConst} binPath= \"\\\"{exe}\\\"\" start= demand");
        if (rc != 0) return rc;
        RunSc($"description {SasService.ServiceNameConst} \"OpenBorders SAS/UAC helper: remote Ctrl+Alt+Del + secure-desktop policy\"");
        SasOps.EnableSasForServices(); // SoftwareSASGeneration |= 0x1 (needs admin)
        RunSc($"start {SasService.ServiceNameConst}");
        Console.WriteLine("OpenBorders SAS helper installed and started.");
        return 0;
    }

    static int Uninstall()
    {
        RunSc($"stop {SasService.ServiceNameConst}");
        Thread.Sleep(800);
        int rc = RunSc($"delete {SasService.ServiceNameConst}");
        Console.WriteLine(rc == 0 ? "OpenBorders SAS helper removed." : "remove failed (already gone?)");
        return rc;
    }

    static int RunSc(string args)
    {
        try
        {
            Process p = Process.Start(new ProcessStartInfo("sc.exe", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            if (p.ExitCode != 0) Console.Error.WriteLine($"sc {args} -> {p.ExitCode}: {output.Trim()}");
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("sc failed: " + ex.Message);
            return 1;
        }
    }
}