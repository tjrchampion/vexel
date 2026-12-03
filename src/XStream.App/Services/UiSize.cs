namespace XStream.App.Services;

/// <summary>How big Vexel's text (and everything with it, so nothing gets out of line) is drawn: Settings › Look › Text size.</summary>
public static class UiSize
{
    public static readonly (string Key, string Name, double Scale)[] Choices = [("small", "Small", 0.88), ("medium", "Medium", 1), ("large", "Large", 1.14)];
    public static double Scale { get; private set; } = 1;
    public static event Action? Changed;

    public static void Set(string key)
    {
        double s = Choices.FirstOrDefault(c => c.Key == key) is { Scale: > 0 } c ? c.Scale : 1;
        if (s == Scale) return;
        Scale = s;
        Changed?.Invoke();
    }
}
