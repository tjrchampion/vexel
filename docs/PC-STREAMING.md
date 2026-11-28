# PC streaming (GameStream / Sunshine)

Vexel streams a gaming PC running Sunshine (or another GameStream-compatible host) with its own MIT-licensed client.
No code from Moonlight, moonlight-common-c or Sunshine (all GPL) was read, fetched or copied: everything here was written
from public protocol descriptions and general knowledge of the wire format (ports, URL paths, XML fields, packet layouts).

## Sources relied on

- Games on Whales "Wolf" protocol documentation (prose pages): <https://games-on-whales.github.io/wolf/stable/protocols/index.html>
  and its pages on HTTP pairing, RTSP, video (RTP + FEC), audio (Opus), the control stream and input data. Used for: the
  ports, the pairing phases, the encrypted control envelope (type 0x0001 | length | sequence | GCM tag | payload), the
  control message type ids, input type ids and button bits, the video flags and the "PING" port discovery.
- The ENet protocol as generally documented (reliable UDP: header, commands, acknowledgements).
- RFC 6762 (multicast DNS, legacy unicast queries) and RFC 6716 (Opus).
- Reed-Solomon erasure coding as generally described (systematic code with Cauchy parity rows over GF(2^8), polynomial 0x11D).

## Where the code is

| Piece | File |
|---|---|
| HTTP API: serverinfo, pairing, applist, appasset, launch / resume / cancel | `src/XStream.Core/Pc/GameStreamClient.cs`, `GameStreamXml.cs` |
| Pairing crypto (client and host halves), client certificate | `PcPairing.cs`, `PcIdentity.cs` |
| Saved PCs | `PcHosts.cs` (`~/.xstream/pc/hosts.json`; certificate and key in `~/.xstream/pc/client.pem`/`.key`) |
| Discovery (`_nvstream._tcp` over mDNS) | `PcDiscovery.cs` |
| RTSP set-up and ANNOUNCE | `PcRtsp.cs` |
| ENet (control stream transport) | `Enet.cs` |
| Control messages, encryption, input packets | `PcControl.cs` |
| Video packets, FEC, frame reassembly | `PcVideo.cs`, `ReedSolomon.cs` |
| Audio packets, decryption, audio FEC | `PcAudio.cs` |
| One stream session | `PcStreamClient.cs` |
| Fake host for tests and `xstream pc fake-host` | `PcFakeHost.cs` |
| Player (window, overlay, decoder, sound, controllers, keyboard and mouse) | `src/XStream.Player/PcSession.cs` |
| Launcher: PC setup section and Home's PC games | `src/XStream.App/ViewModels/PcSetupViewModel.cs`, `PcHomeSource.cs`, `PcServices.cs`, `Views/PcSetupView.axaml` |
| CLI | `src/XStream.Cli/PcCommands.cs` |

## What's tested, and what isn't

Everything is tested over loopback against the fake host (`tests/XStream.Tests/PcTests.cs`): PIN pairing (and a wrong
PIN being caught), HTTPS with the pinned certificate (and a stranger refused), app list and box art, launch, RTSP,
encrypted control stream over ENet, H.264 video with a packet dropped and rebuilt by FEC (decoded by FFmpeg when
installed), encrypted audio with a packet rebuilt by FEC, controller / keyboard / mouse input, rumble back, and quitting.

Not yet tried against a real Sunshine. The details most likely to need adjusting there:

- the 12-byte nonce of the encrypted control stream (sequence little-endian, then 'C'/'H' direction bytes at 10-11);
- the Reed-Solomon parity matrix (must match the host's exactly for recovery to work; with no loss it doesn't matter);
- the 8-byte frame header at the start of each frame's payload, and the termination / rumble payload layouts;
- the ENet session-id handling in CONNECT / VERIFY_CONNECT.

Not done: HEVC / AV1 (the decoders here are H.264), HDR, surround sound, encrypted video (a host that insists on it is
refused with a message), encrypted RTSP (`rtspenc://`), Wake-on-LAN, reference-frame invalidation (a loss asks for a
keyframe), touch / pen / motion input, the GFE (pre-Sunshine) control encryption.
