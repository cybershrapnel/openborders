namespace OpenBorders.Ui;

/// <summary>
/// The one app icon (two monitors + a cursor crossing between them), embedded
/// as "ob.ico". Every window and the tray icon load it from here so the whole
/// app looks like one product. Falls back to the system icon if the resource
/// is somehow missing — never crash over cosmetics.
/// </summary>
internal static class AppIcon
{
    private static Icon? _cached;

    public static Icon Get()
    {
        if (_cached != null) return _cached;
        try
        {
            Stream s = typeof(AppIcon).Assembly.GetManifestResourceStream("ob.ico")
                ?? throw new InvalidOperationException("ob.ico resource missing");
            using (s) _cached = new Icon(s);
        }
        catch
        {
            _cached = SystemIcons.Application;
        }
        return _cached;
    }
}