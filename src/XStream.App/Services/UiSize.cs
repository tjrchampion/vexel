namespace XStream.App.Services;

/// <summary>What Vexel's on: a monitor or laptop, a handheld's own screen, or a TV a handheld's plugged into.</summary>
public enum UiScreen { Desktop, Handheld, Tv }

/// <summary>How big Vexel's text (and everything with it, so nothing gets out of line) is drawn: Settings › Look › Text size,
/// kept apart for a handheld's own screen and the TV it's plugged into.</summary>
public static class UiSize
{
    public static readonly (string Key, string Name, double Scale)[] Choices = [("small", "Small", 0.88), ("medium", "Medium", 1), ("large", "Large", 1.14)];
    public static double Scale { get; private set; } = 1;
    public static UiScreen Screen { get; private set; }
    /// <summary>Quick settings: a panel of fixed size, drawn at the text size (on a handheld's small screen it was made smaller, and read as cramped).</summary>
    public static double Panel => Scale;
    public static event Action? Changed;
    private static (string Own, string Tv) _keys = ("medium", "medium");
    public static string Key => Screen == UiScreen.Tv ? _keys.Tv : _keys.Own;

    public static void Set(string own, string tv) { _keys = (own, tv); Apply(); }
    public static void On(UiScreen screen) { if (screen == Screen) return; Screen = screen; Apply(always: true); }

    private static void Apply(bool always = false)
    {
        double s = Choices.FirstOrDefault(c => c.Key == Key) is { Scale: > 0 } c ? c.Scale : 1;
        if (s == Scale && !always) return;
        Scale = s;
        Changed?.Invoke();
    }
}
