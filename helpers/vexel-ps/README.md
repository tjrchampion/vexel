# vexel-ps

**vexel-ps** is the PlayStation Remote Play helper for [Vexel](../../README.md). It pairs with a PS5 or PS4, wakes it and streams it, using the core library of [chiaki-ng](https://github.com/streetpea/chiaki-ng) (`lib/`, no GUI). Vexel starts it as a child process and talks to it over a pipe; Vexel decodes and shows the picture and sound, and sends the controller.

## A separate program, under the AGPL

vexel-ps is free software under the **GNU Affero General Public License 3.0, with the OpenSSL exception** (see [LICENSE](LICENSE)), the same terms as chiaki-ng, which it's built on. It's a separate program from Vexel:

- Everything that includes, links or derives from chiaki-ng is in this folder (and the chiaki-ng checkout the build script fetches). Vexel's own code (MIT, the rest of this repository) contains none of it and links none of it.
- The two only exchange messages over standard input and output, in a protocol written for Vexel: [docs/PS-HELPER-PROTOCOL.md](../../docs/PS-HELPER-PROTOCOL.md).

### Source

The complete corresponding source of a vexel-ps binary is:

1. this folder (`helpers/vexel-ps/` in Vexel's repository, at the same version as the Vexel release it came with), and
2. chiaki-ng at the commit in [CHIAKI_COMMIT](CHIAKI_COMMIT) (`3f8fd712cbc0becd3a5ea588340d72bf451c12b5`, tag v1.9.9), from https://github.com/streetpea/chiaki-ng, with its submodules `third-party/nanopb` (zlib licence), `third-party/jerasure` and `third-party/gf-complete` (BSD 3-clause), and
3. OpenSSL (Apache 2.0): 3.0.15 from https://github.com/openssl/openssl for the Windows and Linux builds, Homebrew's `openssl@3` for the Mac build.

`vexel-ps --source` prints where to get it. If you modify vexel-ps and let people use it over a network, the AGPL asks you to offer them your source too.

## What it uses from chiaki-ng, and what it leaves out

The build compiles chiaki-ng's `lib/src` files directly ([CMakeLists.txt](CMakeLists.txt)) instead of chiaki-ng's own CMake project, so it needs none of chiaki-ng's GUI, FFmpeg, Opus, curl, json-c or miniupnpc dependencies:

- **Used:** registration (pairing), discovery's wake packet, the session and its control channel, Takion, the stream crypto, FEC (jerasure), the video and audio receivers, feedback (controller state, with motion through chiaki-ng's orientation tracker), congestion control, the haptics receiver (its PCM is passed to Vexel as it comes) and the audio sender (the microphone: Vexel sends ready-made 40-byte Opus packets, the helper hands them to chiaki-ng).
- **Left out:** Remote Play over the internet (PSN hole punching): `src/holepunch_stub.c` stands in for chiaki-ng's `lib/src/remote/holepunch.c` and reports it unavailable; vexel-ps only streams on the local network. Decoding and encoding (Vexel does them, so no Opus library is linked), and driving the controller itself (Vexel does that: triggers, lights, haptics playback).

Code in `src/`:

| File | |
| --- | --- |
| `main.c` | Command line, the frame loop, `--self-test` |
| `frame.c` | Framing on stdin/stdout, video/audio/controller frames |
| `json.c` | A small JSON reader and writer for control messages |
| `stream.c` | Pairing, wake and streaming through chiaki-ng |
| `fake.c` | `--fake`: a pretend console behind the same protocol, for testing Vexel without one |
| `holepunch_stub.c` | See above |

## Building

```sh
scripts/build-ps-helper.sh          # this machine: mac (arm64) or linux (x64)
scripts/build-ps-helper.sh win      # Windows x64, cross-compiled with MinGW-w64 (from macOS or Linux)
```

The script fetches chiaki-ng at the pinned commit into `.cache/chiaki-ng`, protoc (a release binary) and Python's protobuf package (for nanopb's generator) into `.cache/ps-helper-tools`, and, for Windows and Linux, builds OpenSSL's libcrypto from source. It needs git, curl, unzip, cmake, make, a C compiler, Python 3 with pip, and perl (OpenSSL's build); on a Mac also `brew install openssl@3`. Nothing is installed on the system.

Output: `.cache/ps-helper/<osx-arm64|linux-x64|win-x64>/vexel-ps[.exe]`, one file of about 4 MB that needs only the operating system (OpenSSL is linked in statically). The script checks that and runs `--self-test`. Vexel's publish scripts put it next to the app (inside `natives.zip` on Windows); a Vexel without it says the PlayStation helper isn't installed.

By hand:

```sh
cmake -S helpers/vexel-ps -B build -DCHIAKI_DIR=/path/to/chiaki-ng -DPROTOC=/path/to/protoc -DPYTHON=python3
cmake --build build
build/vexel-ps --self-test
```

## Trying it

```sh
vexel-ps --version
vexel-ps --self-test
xstream ps helper                       # Vexel's CLI: where it is, its version and self-test
xstream ps stream --fake --windowed     # the whole path, vexel-ps pretending to be a console
```

PlayStation, PS4, PS5 and DualSense are trademarks of Sony Interactive Entertainment. Neither vexel-ps nor Vexel is made, endorsed or supported by Sony.
