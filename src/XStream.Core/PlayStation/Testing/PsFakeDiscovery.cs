using System.Net;
using System.Net.Sockets;
using System.Text;

namespace XStream.Core.PlayStation.Testing;

/// <summary>
/// A pretend console's discovery answer on 127.0.0.1 (an ephemeral port: set XSTREAM_PS_PORTS to it), so the
/// setup page, Home and the CLI find a console without one on the network. Pair with <c>XSTREAM_PS_FAKE=1</c> for a
/// helper that pretends to be that console. Answers "SRCH" with its name, id and power state; nothing else.
/// </summary>
public sealed class PsFakeDiscovery : IDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();

    public PsConsoleKind Kind { get; init; } = PsConsoleKind.PS5;
    public string HostId { get; init; } = "FAKE0000PS5";
    public string Name { get; init; } = "Fake PS5";
    public PsPower Power { get; set; } = PsPower.On;
    public string? RunningTitle { get; set; }
    public IPAddress Address => IPAddress.Loopback;
    public PsEndpoints Ports => new(((IPEndPoint)_udp.Client.LocalEndPoint!).Port);
    public int Searches;

    public PsFakeDiscovery() => _ = Task.Run(Loop);

    private async Task Loop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var r = await _udp.ReceiveAsync(_stop.Token);
                if (!Encoding.ASCII.GetString(r.Buffer).StartsWith("SRCH ", StringComparison.Ordinal)) continue;
                Interlocked.Increment(ref Searches);
                var reply = PsDiscovery.Reply(Kind, Power, HostId, Name, 997, "09000000", RunningTitle is null ? null : "PPSA00000", RunningTitle);
                await _udp.SendAsync(reply, r.RemoteEndPoint, _stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
    }
}
