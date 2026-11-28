using XStream.App.Services;

namespace XStream.App.ViewModels;

/// <summary>
/// Everything PC streaming adds to the launcher, in one place for the shell to wire up: <see cref="Setup"/> (the
/// Devices page's PC section) and <see cref="Home"/> (the PCs' games on Home). Setup changes refresh Home.
/// </summary>
public sealed class PcServices : IDisposable
{
    public PcService Service { get; } = new();
    public PcSetupViewModel Setup { get; }
    public PcHomeSource Home { get; }

    public PcServices(StreamViewModel stream)
    {
        Setup = new PcSetupViewModel(Service);
        Home = new PcHomeSource(Service, stream);
        Setup.Changed += () => _ = Home.RefreshAsync();
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PCS") is { Length: > 0 } demo) Demo(demo);
        else _ = Home.RefreshAsync();
    }

    /// <summary>XSTREAM_DEMO_PCS=1|pair|empty (testing): sample PCs in setup and sample PC games on Home, no network.</summary>
    public void Demo(string mode)
    {
        Setup.Demo(mode);
        if (mode != "empty") Home.Demo();
    }

    public void Dispose() => Service.Dispose();
}
