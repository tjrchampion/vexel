# PlayStation Remote Play in Vexel

Vexel finds PS5 and PS4 consoles on the local network, pairs with one using its PIN, wakes it and streams it. Pairing, wake and the stream itself go through **vexel-ps**, a separate program based on chiaki-ng; Vexel shows the picture, plays the sound and sends the controller, as it does for an Xbox.

PlayStation, PS4 and PS5 are trademarks of Sony Interactive Entertainment. Vexel isn't made, endorsed or supported by Sony.

## How it fits together

```
Vexel (MIT)                                     vexel-ps (AGPL-3.0, helpers/vexel-ps)
  discovery (UDP SRCH, C#)                        chiaki-ng's lib: registration, wake, session,
  setup page, Home tiles, playstation.json  <-->  Takion, crypto, FEC, video/audio receivers,
  PsHelperClient / PsStream / PlayStationSession  controller feedback, congestion control
  decoders, window, overlay, sound, controller    (stdin/stdout, docs/PS-HELPER-PROTOCOL.md)
```

- **The licence boundary.** chiaki-ng is the open implementation of Remote Play, under the AGPL. Vexel is MIT. So everything that uses chiaki-ng lives in its own program, vexel-ps, with its own licence and source ([helpers/vexel-ps](../helpers/vexel-ps/README.md)). Vexel starts it as a child process and exchanges messages with it in a protocol written for Vexel ([PS-HELPER-PROTOCOL.md](PS-HELPER-PROTOCOL.md)). No chiaki-ng code, ported logic or keys are in Vexel's own code.
- **Discovery stays in Vexel.** Finding consoles is a plain UDP question and answer (the PS4 second-screen protocol as ps4-waker (MIT) describes it; the PS5 uses the same shape on port 9302) and needs no pairing, so the setup page and Home can show consoles even without the helper. **Wake moved to the helper**, because the wake credential comes from the pairing keys, which Vexel treats as opaque.
- **The stream.** Vexel sends `stream` with the saved keys and the picture it wants (1080p or 720p from Settings, 60 fps, the bitrate cap from Settings, H.264). vexel-ps sends back H.264 access units with timestamps and keyframe flags, Opus packets, rumble, stats and why the stream ended. Vexel's existing decoders (VideoToolbox, FFmpeg/D3D11, VA-API), overlay and audio player do the rest.
- **The controller.** `PsInputMap` turns Vexel's controller into a DualSense state: A is Cross, B Circle, X Square, Y Triangle, the bumpers L1/R1, Menu is Options and the Xbox button PS. On an Xbox pad, View presses the touchpad (a finger in the middle and a click) and View + LB is Create. A DualSense or DualShock 4 sends its own Create, touchpad click and two fingers, and any controller with sensors sends its gyro and accelerometer (motion controls). The state goes to the helper as a PAD frame; rumble comes back.
- **The DualSense.** `DualSenseFx` (Core/Input/DualSense.cs) puts the game's adaptive trigger effects, lightbar colour and player number on a DualSense, through `SDL_GameControllerSendEffect` with the DualSense's output report layout (`DualSenseReport`); the triggers go slack while the stream menu is open and when the stream ends. Haptics arrive as 3 kHz PCM (`HapticsOutput`): on a USB cable they're played on the DualSense's own sound card (found by name: "DualSense Wireless Controller", or "Wireless Controller" on Windows; channels 3 and 4 are the actuators), over Bluetooth they become rumble. Each controller's connection is read from its HID path when it's opened (`PadLinkDetect`: the Bluetooth HID service in a Windows path, the bus in Linux's `HID_ID`, IOKit's `Transport` on macOS), so a Bluetooth DualSense never gets a second, cabled DualSense's sound card. The mute button turns the microphone on and off (its light lit while muted); Vexel encodes it for Remote Play (`PsMicEncoder`: 48 kHz stereo, 10 ms, 40-byte Opus packets) and the helper hands it to chiaki-ng. All of it is optional on the Mapping page's DualSense card. On a Mac, haptics need the DualSense's sound card set to four channels (Audio MIDI Setup › DualSense › Configure Speakers › Quadraphonic); without that macOS mixes them down.

## Status

| Part | State |
| --- | --- |
| Discovery, on / rest mode / running game | Done (C#). Not yet tried on a real console |
| Pairing (PIN and PSN account ID) | Through vexel-ps (chiaki-ng's registration). Not yet tried on a real console |
| Wake | Through vexel-ps |
| Streaming: video, sound, controller, rumble, keyframe requests, rest mode, stats | Through vexel-ps. Tested end to end against vexel-ps's pretend console; not yet on a real console |
| HEVC / HDR | The protocol and helper support it; Vexel asks for H.264, which all its decoders take |
| Gyro / motion | Done: raw gyro and accelerometer with the sensor's timestamp (protocol 2). Not yet tried on a real console |
| DualSense adaptive triggers, lightbar, player lights | Done (`DualSenseFx`). Tested with a pretend DualSense; not yet on a real one |
| DualSense haptics | Done: USB to the DualSense's actuators, Bluetooth as rumble. Not yet tried on a real console or controller |
| Microphone | Done: the mute button (or F9, or the mic button), the DualSense's mic unless another is chosen. Not yet tried on a real console |
| On-screen keyboard, login PIN | Not used yet |
| Remote Play over the internet (PSN) | Left out of vexel-ps (local network only) |
| PSN sign-in in the app | Not done: see "Account ID" |

## In the launcher

- **Devices → PlayStation** (`PlayStationSetupView` / `PlayStationSetupViewModel`): consoles found on the network, Register (account ID and PIN), Wake and Forget. Without vexel-ps it says "PlayStation helper isn't installed" (finding consoles still works).
- **Home** (`PlayStationHomeSource`): one tile per console, because Remote Play can't start a particular game. The title is the running game when discovery reports one, otherwise "PS5 Home" or "PS4 Home". Play wakes the console if it's in rest mode, then streams it. Tiles are sorted by when Vexel last streamed that console.
- The stream runs in the usual child process (`play-child --ps <host id>`), in `PlayStationSession`, which starts vexel-ps in turn. It's separate from the Xbox `PlayerSession`, so Xbox streams are unchanged.

Where Vexel looks for vexel-ps (`PsHelperLocator`): `XSTREAM_PS_HELPER`, next to the app (Mac: `Vexel.app/Contents/MacOS`, Linux: the AppImage's `usr/bin`), the unpacked native libraries folder (Windows: packed in `natives.zip`), then a developer build in `.cache/ps-helper/<rid>/`.

## Account ID

Since PS4 system software 7.0, consoles pair with a PSN **account ID**, not an Online ID. It's an 8-byte number; the protocol carries it as base64 of its little-endian bytes (12 characters ending in `=`). Vexel accepts either form. The console's own menus don't show it.

Vexel doesn't sign in to PSN. Doing that from the app would mean using another app's OAuth client credentials, and Sony's terms forbid unauthorized software on PSN services. So the ID is typed in (with help text) and saved in `~/.xstream/playstation.json` with the pairings. The file is readable by its owner only on macOS and Linux, and is never logged.

## Building vexel-ps

`scripts/build-ps-helper.sh` (mac, linux, or win cross-compiled with MinGW-w64). See [helpers/vexel-ps/README.md](../helpers/vexel-ps/README.md). The publish scripts and the release workflow bundle it.

## Testing without a console

- `PsFakeHelper` (`src/XStream.Core/PlayStation/Testing/`, MIT) is Vexel's own pretend helper, in process: it pairs with PIN 12345678, streams the built-in H.264 test pattern and Opus silence, rumbles when Cross goes down, and records what it receives. `vexel-ps --fake` does the same in the real helper. `PsFakeDiscovery` answers discovery on 127.0.0.1.
- Tests (`tests/XStream.Tests/PlayStationTests.cs`): discovery messages and a loopback search, account IDs and PINs, the protocol's framing and controller frames, registration requests and answers, a missing helper, pairing and wake, a stream (video, sound, input, rumble, keyframe request, stats, rest mode), a refused session and a helper that dies, `PlayStationSession` headless end to end, and, when vexel-ps has been built, its self-test and the same flow through `vexel-ps --fake` with real H.264.
- `xstream ps stream --fake [--windowed] [--seconds N]` runs the real player against a pretend console (vexel-ps --fake when it's built). `xstream ps fake` answers discovery for the app: set the printed `XSTREAM_PS_PORTS` and `XSTREAM_PS_FAKE=1`. `xstream ps helper` shows where vexel-ps is and runs its self-test.
- `XSTREAM_DEMO_PS=1|register|nohelper` fills PlayStation setup (Devices) and the Home source with sample consoles, with no network access. `XSTREAM_DEMO_PS_PAGE=1` shows the setup section as the page, and `XSTREAM_DEMO_SHOT=file.png` saves a screenshot.

Nothing in the tests or demos sends packets to a real device.

## History

An earlier attempt implemented Remote Play in C# without reading chiaki-ng (a clean-room rule), and stopped at key tables and wire details that are only published in AGPL code. That code (a guessed Takion stack, crypto stand-ins and a fake console that spoke it) was replaced by vexel-ps. Discovery, the pairing store, the setup page, the Home source and the player integration were kept.
