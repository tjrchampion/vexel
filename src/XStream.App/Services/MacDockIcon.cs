using System.Runtime.InteropServices;

namespace XStream.App.Services;

/// <summary>
/// The Mac Dock shows the bundle's icon only when Vexel runs from Vexel.app; run any other way (dotnet XStream.dll,
/// a dev build) the launcher and the stream window each get the generic "exec" icon. Setting it at start-up gives
/// both the Vexel icon however they're started.
/// </summary>
internal static class MacDockIcon
{
    public static void Apply()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            using var s = typeof(MacDockIcon).Assembly.GetManifestResourceStream("dock-icon.png");
            if (s is null) return;
            var bytes = new byte[s.Length];
            s.ReadExactly(bytes);
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                // NSData copies the bytes; NSImage decodes them; NSApp shows it in the Dock.
                nint data = Send(Class("NSData"), Sel("dataWithBytes:length:"), handle.AddrOfPinnedObject(), bytes.Length);
                nint image = Send(Send(Class("NSImage"), Sel("alloc")), Sel("initWithData:"), data);
                if (image == 0) return;
                nint app = Send(Class("NSApplication"), Sel("sharedApplication"));
                Send(app, Sel("setApplicationIconImage:"), image);
            }
            finally { handle.Free(); }
        }
        catch { /* the generic icon, as before */ }
    }

    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint arg1, nint arg2);
    private static nint Class(string name) => objc_getClass(name);
    private static nint Sel(string name) => sel_registerName(name);
}
