using System.Runtime.InteropServices;

namespace OpenBorders.Svc;

/// <summary>
/// Sas.dll interop + the two HKLM policies this service exists for. Running
/// as SYSTEM, the registry writes need no extra elevation.
/// </summary>
internal static class SasOps
{
    const string SystemPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

    // Mouse Without Borders imports it exactly like this (NativeMethods.cs:
    // DllImport("sas.dll", SetLastError = true), SendSAS(bool AsUser)).
    // Nonzero/true = success.
    [DllImport("sas.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);

    public static bool SendSas() => SendSAS(false);

    /// <summary>Install-time: let services simulate SAS (SoftwareSASGeneration
    /// bit 0x1). Without it Windows silently refuses SendSAS — even here.</summary>
    public static void EnableSasForServices()
    {
        using Microsoft.Win32.RegistryKey k =
            Microsoft.Win32.Registry.LocalMachine.OpenSubKey(SystemPolicyKey, writable: true)
            ?? Microsoft.Win32.Registry.LocalMachine.CreateSubKey(SystemPolicyKey)!;
        int cur = k.GetValue("SoftwareSASGeneration") is int v ? v : 0;
        if ((cur & 0x1) == 0)
            k.SetValue("SoftwareSASGeneration", cur | 0x1, Microsoft.Win32.RegistryValueKind.DWord);
    }

    /// <summary>UACSECURE:0 -> PromptOnSecureDesktop=0 (UAC prompts render on
    /// the NORMAL desktop, so a remote viewer can see and click them);
    /// UACSECURE:1 -> default (secure desktop).</summary>
    public static string SetUacSecureDesktop(string cmd)
    {
        string arg = cmd.Split(':', 2)[1].Trim();
        int val = arg == "0" ? 0 : 1;
        try
        {
            using Microsoft.Win32.RegistryKey k =
                Microsoft.Win32.Registry.LocalMachine.OpenSubKey(SystemPolicyKey, writable: true)
                ?? Microsoft.Win32.Registry.LocalMachine.CreateSubKey(SystemPolicyKey)!;
            k.SetValue("PromptOnSecureDesktop", val, Microsoft.Win32.RegistryValueKind.DWord);
            return "OK";
        }
        catch (Exception ex) { return "ERR " + ex.Message; }
    }

    public static string Status() => $"OK uac={ReadDword("PromptOnSecureDesktop", 1)} sasgen={ReadDword("SoftwareSASGeneration", 0)}";

    static int ReadDword(string name, int def)
    {
        try
        {
            using Microsoft.Win32.RegistryKey? k =
                Microsoft.Win32.Registry.LocalMachine.OpenSubKey(SystemPolicyKey);
            return k?.GetValue(name) is int v ? v : def;
        }
        catch { return def; }
    }
}