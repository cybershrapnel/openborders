using NAudio.CoreAudioApi;

namespace OpenBorders.Core;

/// <summary>
/// Render-endpoint (output device) enumeration for grid-audio wiring.
/// Host side streams the pinned endpoint via WASAPI loopback capture; viewer
/// side plays received audio on the pinned local endpoint. When the signed
/// OpenBorders virtual-audio-cable driver is installed, its speaker endpoint
/// shows up here as a normal render endpoint and can be pinned in SetupForm —
/// no special-casing anywhere else in the audio path.
/// </summary>
public static class AudioEndpoints
{
    public sealed record EndpointInfo(string Id, string FriendlyName, bool IsDefault);

    /// <summary>All active render endpoints; the system default first, then
    /// alphabetical. Empty list = no audio output hardware/driver present.</summary>
    public static List<EndpointInfo> ListRender()
    {
        List<EndpointInfo> list = new();
        string defaultId = "";
        using var e = new MMDeviceEnumerator();
        try
        {
            using MMDevice def = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = def.ID;
        }
        catch { /* no default render endpoint on this machine */ }

        var coll = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        for (int i = 0; i < coll.Count; i++)
        {
            MMDevice dev = coll[i];
            list.Add(new EndpointInfo(dev.ID, dev.FriendlyName, dev.ID == defaultId));
        }
        list.Sort((a, b) =>
        {
            if (a.IsDefault != b.IsDefault) return a.IsDefault ? -1 : 1;
            return string.Compare(a.FriendlyName, b.FriendlyName, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    /// <summary>Resolve a persisted endpoint id to a live device, or null when
    /// the id is empty or the device disappeared (callers fall back to the
    /// system default). Caller owns the returned device — hand it to NAudio
    /// (which disposes it with the capture/output) or dispose it yourself.</summary>
    public static MMDevice? FindRender(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            using var e = new MMDeviceEnumerator();
            var coll = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int i = 0; i < coll.Count; i++)
            {
                MMDevice dev = coll[i];
                if (dev.ID == id) return dev;
            }
        }
        catch { /* enumeration failure = treat as not found */ }
        return null;
    }

    /// <summary>Heuristic tag for the UI: names that smell like a virtual
    /// cable (ours or VB-Cable's) get an "(virtual)" suffix so users can tell
    /// routing endpoints from physical speakers.</summary>
    public static bool LooksVirtual(string friendlyName)
    {
        string n = friendlyName.ToLowerInvariant();
        return n.Contains("cable") || n.Contains("vb-audio") || n.Contains("openborders")
            || n.Contains("virtual") || n.Contains("loopback");
    }
}
