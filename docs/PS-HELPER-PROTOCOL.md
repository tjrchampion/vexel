# The vexel-ps pipe protocol

Vexel (MIT) streams a PlayStation through **vexel-ps**, a separate program (AGPL-3.0, based on chiaki-ng; see [helpers/vexel-ps](../helpers/vexel-ps/README.md)). Vexel starts it as a child process and the two talk over the child's standard input and output with the protocol below. This document is the whole contract between them: Vexel's code knows nothing about Remote Play beyond it, and vexel-ps knows nothing about Vexel beyond it.

Protocol version: **2**.

| Version | Added |
| --- | --- |
| 1 | Pairing, wake, streaming, controller frames with optional motion |
| 2 | A sensor timestamp on motion (PAD), HAPTICS frames and the `haptics` stream option, the microphone (`mic`, MIC frames), `dualsense_intensity` |

Each side learns the other's version from `ready` (`protocol`) and only uses what both know: Vexel doesn't ask a version 1 helper for haptics or send it the microphone, and a version 2 helper still takes version 1 controller frames.

## Framing

Every message in both directions is one frame:

| Bytes | Field |
| --- | --- |
| 4 | Length `N`, unsigned, little-endian: the number of bytes that follow (kind + payload). `1 ≤ N ≤ 16 MiB`. |
| 1 | Kind |
| N − 1 | Payload |

| Kind | Name | Direction | Payload |
| --- | --- | --- | --- |
| `0x01` | CONTROL | both | One UTF-8 JSON object with a string `"type"` |
| `0x02` | VIDEO | helper → Vexel | Video header + one access unit |
| `0x03` | AUDIO | helper → Vexel | Audio header + one Opus packet |
| `0x04` | HAPTICS | helper → Vexel | Haptics header + one haptics packet (2) |
| `0x10` | PAD | Vexel → helper | Controller state |
| `0x11` | MIC | Vexel → helper | Microphone header + one Opus packet (2) |

A receiver ignores kinds it doesn't know, and fields it doesn't know in a control message, so either side can grow without breaking the other. A frame with a length outside the range ends the conversation (vexel-ps answers with an `error` of op `protocol` first). Standard error carries nothing in the protocol: vexel-ps writes human-readable text there only for `--self-test`.

The helper serves one operation at a time (a pairing, a wake or a stream). It exits when its standard input closes or it gets `exit`; closing the pipe ends anything in progress.

### VIDEO

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | Time in microseconds since the stream started (u64 LE), taken when the access unit was complete |
| 8 | 4 | Sequence number (u32 LE), counting up from 0 |
| 12 | 1 | Flags: bit 0 keyframe (IDR or parameter sets), bit 1 recovered (rebuilt from a different reference after loss), bit 2 HEVC (else H.264) |
| 13 | 1 | Reserved (0) |
| 14 | 2 | Frames lost just before this one (u16 LE) |
| 16 | … | The access unit: Annex-B (start codes), parameter sets in line with keyframes |

Vexel decodes it.

### AUDIO

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | Time in microseconds since the stream started (u64 LE) |
| 8 | 4 | Sequence number (u32 LE) |
| 12 | … | One Opus packet |

The format (channels, rate, frame size) comes first in an `audio_format` control message.

### HAPTICS (2)

Only when the `stream` asked for them (`haptics: true`) and the session is a DualSense one.

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | Time in microseconds since the stream started (u64 LE) |
| 8 | 4 | Sequence number (u32 LE) |
| 12 | … | PCM as the console sent it: 16-bit signed little-endian, 3000 Hz, two channels (left actuator, right actuator), interleaved. A PS5 sends 120 bytes (30 frames, 10 ms) at a time |

The helper passes them on unchanged. Vexel plays them on a DualSense's USB sound card (48 kHz, four channels, the actuators on channels 3 and 4) or turns them into rumble.

### MIC (2)

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | Sequence number (u32 LE) |
| 4 | … | One Opus packet: 48 kHz, stereo, 480 samples (10 ms), constant 32 kbps, so **exactly 40 bytes**; Remote Play takes nothing else |

Vexel encodes it (its own encoder); the helper drops MIC frames that aren't 40 bytes, and all of them while the microphone is off (`mic`).

### PAD

30 bytes, 54 with motion, or 62 with motion and its timestamp. Little-endian.

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | Buttons (u32), bits below |
| 4 | 2 | Left stick X (i16, −32768..32767, right positive) |
| 6 | 2 | Left stick Y (i16, down positive) |
| 8 | 2 | Right stick X |
| 10 | 2 | Right stick Y |
| 12 | 1 | L2 (0..255) |
| 13 | 1 | R2 (0..255) |
| 14 | 6 | Touch 0: down (u8: 1 or 0), reserved (u8), X (u16, 0..65535 across the pad), Y (u16, 0..65535 down the pad) |
| 20 | 6 | Touch 1, the same |
| 26 | 1 | Flags: bit 0 motion follows, bit 1 its timestamp follows (2) |
| 27 | 3 | Reserved (0) |
| 30 | 12 | Gyro X, Y, Z (f32, rad/s), only with motion |
| 42 | 12 | Accelerometer X, Y, Z (f32, g, gravity included), only with motion |
| 54 | 8 | When the sensors read it (u64, µs, any monotonic clock), only with bit 1 (2) |

Each PAD is the whole state, not a change; send one whenever anything changes (and the helper keeps the last one). Touch coordinates cover the whole pad whatever the console: the helper scales them to the console's own range and keeps a finger's identity while it stays down.

Motion is the controller's own sensors, axes as SDL reports them (X right, Y up, Z towards the player; gyro X is pitch, Y yaw, Z roll). The helper works out the controller's orientation from it, as the console expects, timed by the sensor timestamp when there is one (a state sent again with the same reading then adds no turning), else by when the frame arrived.

Buttons:

| Bit | Button | Bit | Button |
| --- | --- | --- | --- |
| 0 | Cross | 8 | Options |
| 1 | Circle | 9 | Create (Share) |
| 2 | Square | 10 | PS |
| 3 | Triangle | 11 | Touchpad click |
| 4 | L1 | 12 | D-pad up |
| 5 | R1 | 13 | D-pad down |
| 6 | L3 | 14 | D-pad left |
| 7 | R3 | 15 | D-pad right |

## Control messages: Vexel → helper

Common fields: `host` is the console's IP address as text; `console` is `"ps5"` or `"ps4"`; keys are lower-case hex exactly as the helper gave them in `registered`.

| `type` | Fields | Answer |
| --- | --- | --- |
| `register` | `host`, `console`, `account_id` (base64 of the PSN account ID's 8 bytes, 12 characters), `pin` (8 digits, as text), optional `target` (number, see `registered`) | `registered`, or `error` (op `register`) |
| `wake` | `host`, `console`, `regist_key` | `woken` (the wake was sent; the console takes 10-20 s), or `error` (op `wake`) |
| `stream` | `host`, `console`, `regist_key`, `rp_key`, optional: `account_id`, `width`, `height`, `fps`, `bitrate_kbps` (defaults 1920, 1080, 60, 15000), `codec` (`"h264"` (default), `"hevc"`, `"hevc_hdr"`; a PS4 always sends H.264), `dualsense` (default true), `packet_loss_max` (default 0.05), `haptics` (2; default false: send HAPTICS frames) | `connecting`, then `connected` or `quit`; or `error` (op `stream`) |
| `mic` (2) | `on` (true: the console hears the microphone; false: muted) | Nothing, or `error` (op `mic`, code `not_streaming` before `connected`). The first `on` tells the console a microphone is connected |
| `keyframe` | | The helper asks the console for a fresh keyframe |
| `standby` | | The console goes to rest mode; the stream ends with `quit` (reason `shutdown`) |
| `login_pin` | `pin` | For a console that asked with `login_pin_request` |
| `stop` | | Ends the stream (the console is told); `quit` (reason `stopped`) follows |
| `cancel` | | Abandons a pairing in progress |
| `exit` | | The helper ends (as when its input closes) |

## Control messages: helper → Vexel

| `type` | Fields |
| --- | --- |
| `ready` | Sent once at start: `version`, `protocol` (1), `chiaki` (the chiaki-ng commit built in), `fake` (true in `--fake` mode), `license`, `source` |
| `log` | `level` (`error`, `warn`, `info`, `debug`), `message` |
| `error` | `op` (the command, or `protocol`), `code` (a short word: `bad_request`, `failed`, `unknown_command`, …), `message` (for people) |
| `registered` | `console`, `target` (the console's Remote Play version: 1000100 PS5; 800, 900 or 1000 for PS4 system software 8, 9 or 10 and later), `nickname`, `mac` (hex), `regist_key` (hex, 16 bytes), `rp_key` (hex, 16 bytes), `rp_key_type` (number). Vexel saves these and gives `regist_key` and `rp_key` back unchanged; it doesn't interpret them |
| `woken` | |
| `connecting` | The session has started |
| `connected` | The picture the console agreed to: `width`, `height`, `fps`, `bitrate_kbps`, `codec` |
| `audio_format` | `codec` (`"opus"`), `channels`, `rate`, `frame_size` (samples per channel per packet) |
| `nickname` | `nickname` |
| `rumble` | `left` (low-frequency motor), `right` (high-frequency), 0..255 |
| `trigger_effects` | `type_left`, `type_right` (numbers), `left`, `right` (arrays of 10 bytes): DualSense adaptive triggers, as the console sent them: the effect mode (0x05 off, 0x21 resistance, 0x26 vibration, …) and its ten parameter bytes, which go into the DualSense's output report unchanged |
| `dualsense_intensity` (2) | `haptics` and/or `triggers`: the console's own DualSense settings (0 off, 1 strong, 2 medium, 3 weak) |
| `led` | `r`, `g`, `b` (0..255): the lightbar colour the game asked for |
| `player_index` | `index` |
| `login_pin_request` | `incorrect` (true when the last one was wrong) |
| `stats` | Once a second while streaming: `bitrate_mbps`, `packet_loss` (0..1), `frames` and `frames_lost` (in the last second), `rtt_ms` |
| `quit` | The stream ended: `reason`, `error` (true when it's a failure rather than a goodbye), `message` |
| `fake_report` | `--fake` mode, after `stop`: what the helper received (`pads`, `last_buttons`, `keyframe_requests`, `rumbles`; 2: `motion_pads` (frames with motion), `mic_packets` (40-byte packets while the mic was on), `mic_on`) |

`quit` reasons: `stopped`, `shutdown` (the console ended it: rest mode or turned off), `refused`, `in_use` (another device is streaming it), `crashed`, `version`, `unreachable`, `disconnected`, `regist`, `unknown`.

## Pretend mode

`vexel-ps --fake [--fake-video FILE]` speaks the same protocol with no network access at all, so Vexel can be tested end to end without a console:

- `register` succeeds with PIN `12345678` (any host and account) and answers fixed keys; any other PIN gets `error` with code `failed`.
- `wake` answers `woken`.
- `stream` with the fixed keys sends `connecting`, `connected`, `audio_format`, then video access units at the asked frame rate (from `FILE`, an H.264 Annex-B file, looped; small synthetic units without it), Opus silence every 20 ms and `stats` every second, and a `rumble` each time Cross goes down. With other keys it answers `quit` with reason `refused`.
- Each time Triangle goes down it sends what a PS5 game's DualSense effects look like: `trigger_effects` (left `0x21` `[248,3,0,72,146,36,0,0,0,0]`: resistance from zone 3 at strength 5; right `0x26` `[255,3,255,255,255,63,0,0,40,0]`: a full-strength 40 Hz vibration), `led` (255, 0, 64), `player_index` 1 and, when the stream asked for haptics, ten HAPTICS packets of a 150 Hz buzz (amplitude 12000 on both actuators).
- `mic` and MIC frames are counted for the `fake_report`.
- `keyframe` restarts the video at the latest keyframe; `standby` ends with reason `shutdown`; `stop` ends with reason `stopped` and a `fake_report`.

Vexel has the same pretend helper built in (`PsFakeHelper`, in-process, MIT) for when vexel-ps hasn't been built. `XSTREAM_PS_FAKE=1` makes Vexel use one or the other.

## Command line

| | |
| --- | --- |
| `vexel-ps` | The protocol on stdin/stdout |
| `vexel-ps --fake [--fake-video FILE]` | Pretend mode |
| `vexel-ps --self-test` | Checks the protocol code and the chiaki-ng library (with OpenSSL), prints the result on stderr, exit code 0 when everything passed |
| `vexel-ps --version` | `vexel-ps <version> protocol <n> chiaki-ng <commit>` |
| `vexel-ps --source` | Where its source code is |

Environment: `VEXEL_PS_VERBOSE=1` adds chiaki-ng's debug logging to `log` messages.
