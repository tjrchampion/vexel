using Avalonia;
using Avalonia.Media;
using XStream.Player;

namespace XStream.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Windows: Vexel's admin helper for power limits (started by the quick menu with Windows' admin prompt).
        if (args.Length == 3 && args[0] == XStream.Core.Handheld.ElevatedHelper.Arg)
            return XStream.Core.Handheld.ElevatedHelper.Run(args[1], args[2]);
        bool child = args.Length >= 2 && args[0] == StreamLauncherArgs.ChildCommand;
        CrashLog.Install(child ? "stream" : "launcher");
        // Instead of the Windows desktop: if Vexel crashes, the desktop opens so you're never left with a black screen.
        if (!child && XStream.Core.Native.StartupApp.RunningAsShell(args))
            AppDomain.CurrentDomain.UnhandledException += (_, _) => XStream.Core.Native.StartupApp.OpenDesktop();

        // Single-file Windows build: SDL2/FFmpeg live in a folder unpacked from the exe (see NativeBundle).
        Services.NativeBundle.Register();
        // The Vexel icon in the Dock for the stream window too, once SDL has made the app (not before: SDL and Avalonia
        // each set up their own application object only when there isn't one yet).
        XStream.Core.Video.VideoWindow.AfterVideoInit = Services.MacDockIcon.Apply;

        // Child mode: the launcher started us to run one stream (see StreamLauncher). The launcher has
        // already unpacked the libraries; this is a safety net that reports instead of crashing.
        if (child)
        {
            try { Services.NativeBundle.EnsureExtracted(); }
            catch (Exception ex)
            {
                Console.Out.WriteLine(new PlayerEvent
                {
                    Type = "stage", Stage = PlayerStage.Failed,
                    Message = $"Couldn't prepare the video and controller libraries in {Services.NativeBundle.Location}: {ex.Message}",
                }.ToLine());
                return 1;
            }
            // Play together: watching a friend's stream (no sign-in needed).
            if (args[1] == PlayerHost.JoinArg && args.Length > 2)
                return Done(PlayerHost.RunGuestChild(args[2], args.Length > 3 ? args[3] : null, args.Length > 4 ? args[4] : null));
            // A gaming PC (Sunshine): no sign-in needed either.
            if (args[1] == PlayerHost.PcArg && args.Length > 3)
                return Done(PlayerHost.RunPcChild(args[2], args[3], args.Length > 4 ? args[4] : null, args.Length > 5 ? args[5] : null));
            // A PlayStation: no Xbox sign-in (the pairing is in playstation.json).
            if (args[1] == PlayerHost.PlayStationArg && args.Length > 2)
                return Done(PlayerHost.RunPlayStationChild(args[2], args.Length > 3 ? args[3] : null));
            return Done(PlayerHost.RunChild(args[1], args.Length > 2 ? args[2] : null, args.Length > 3 ? args[3] : null));
        }

        // An update downloaded last time: install it and open the new version instead (before any window).
        if (Services.Updater.TryInstallPending()) return 0;
        Services.InstallInfo.Refresh(); // installed with Vexel-Setup.exe: show this version in Settings > Apps

        // Already running: hand this launch (e.g. a shortcut's --stream) to that copy instead of opening a second one.
        if (Services.SingleInstance.TryForward(args)) return 0;

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// A stream child ends here, whatever threads a library left running (one that isn't a background thread keeps the
    /// process open, and the launcher waits for it to close).
    /// </summary>
    private static int Done(int code)
    {
        try { Console.Out.Flush(); Console.Error.Flush(); } catch { }
        Environment.Exit(code);
        return code;
    }

    public static AppBuilder BuildAvaloniaApp()
    {
#if DEBUG
        // Screenshots on a computer whose screen is off (or none): Skia renders into memory; XSTREAM_DEMO_SHOT saves it.
        if (Environment.GetEnvironmentVariable("XSTREAM_HEADLESS") == "1")
            return Avalonia.Headless.AvaloniaHeadlessPlatformExtensions.UseHeadless(AppBuilder.Configure<App>().UseSkia(),
                new Avalonia.Headless.AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .WithInterFont().With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" });
#endif
        return Desktop();
    }

    private static AppBuilder Desktop() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
        // Linux: the window class docks and taskbars match to the desktop file (StartupWMClass=Vexel), so Vexel's window
        // gets its name and icon (the Mac app menu's name is Application.Name in App.axaml).
        .With(new X11PlatformOptions { WmClass = "Vexel" })
        .LogToTrace();
}

/// <summary>Writes any unhandled crash, with its stack trace, to ~/.xstream/logs/crash-*.txt.</summary>
internal static class CrashLog
{
    public static void Install(string who) => AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        try
        {
            var path = Path.Combine(XStream.Core.Config.AppPaths.Logs, $"crash-{who}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, $"Vexel {who} crash at {DateTime.Now:O}\n{Environment.OSVersion}, .NET {Environment.Version}\n\n{e.ExceptionObject}");
            Console.Error.WriteLine($"Crash details saved to {path}");
        }
        catch { /* nothing more we can do */ }
    };
}

internal static class StreamLauncherArgs
{
    public const string ChildCommand = "play-child";
}
