using System.Reflection;

namespace OpenBorders.Core;

/// <summary>Single source of truth for the version string shown in the UI
/// (hub status strip, tray menu + tooltip) and the startup log line. Comes
/// from the assembly metadata stamped by the csproj Version, so ping, logs,
/// and UI can never disagree about which build a machine is running.</summary>
internal static class BuildInfo
{
    /// <summary>Full version, e.g. "2.6.17.0".</summary>
    internal static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0";

    /// <summary>Major.minor.build, e.g. "2.6.17" — for UI labels.</summary>
    internal static string VersionShort =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "1.0";
}
