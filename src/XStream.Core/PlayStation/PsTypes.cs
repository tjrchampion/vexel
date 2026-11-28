using System.Net;

namespace XStream.Core.PlayStation;

public enum PsConsoleKind { PS4, PS5 }

/// <summary>What a console said when asked: on, or asleep in rest mode (it can be woken).</summary>
public enum PsPower { Unknown, On, Standby }

/// <summary>A console that answered on the local network.</summary>
public sealed record PsFoundConsole(
    IPAddress Address, PsConsoleKind Kind, PsPower Power, string HostId, string Name,
    int RequestPort, string SystemVersion, string ProtocolVersion, string? RunningTitleId, string? RunningTitle)
{
    public string KindName => Kind == PsConsoleKind.PS5 ? "PS5" : "PS4";
}

/// <summary>
/// Where consoles answer discovery: PS4 on UDP 987, PS5 on 9302 (Sony lists these for Remote Play). Tests and the
/// pretend console move it, so nothing ever reaches a real device: XSTREAM_PS_PORTS=port does the same for the CLI and
/// the app (testing). Everything after discovery (pairing, wake, the stream) is the helper's business (vexel-ps).
/// </summary>
public sealed record PsEndpoints(int Discovery)
{
    public const int DiscoveryPs4 = 987, DiscoveryPs5 = 9302;

    public static PsEndpoints For(PsConsoleKind kind) =>
        Override ?? new(kind == PsConsoleKind.PS5 ? DiscoveryPs5 : DiscoveryPs4);

    /// <summary>XSTREAM_PS_PORTS (testing: the first number, as older versions also gave session and stream ports), or null for the real ports.</summary>
    public static PsEndpoints? Override =>
        Environment.GetEnvironmentVariable("XSTREAM_PS_PORTS")?.Split(',') is [var d, ..] && int.TryParse(d, out int dp) && dp > 0 ? new(dp) : null;
}

/// <summary>Something went wrong talking to a console; the message is meant for the person using Vexel.</summary>
public class PsException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// vexel-ps, the separate program that pairs with and streams a PlayStation, isn't on this computer (see
/// <see cref="PsHelperLocator"/>). Finding consoles still works without it.
/// </summary>
public sealed class PsHelperMissingException(string message) : PsException(message);
