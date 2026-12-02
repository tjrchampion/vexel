<p align="center">
  <img src="src/XStream.App/Assets/xstream-1024.png" width="112" alt="Vexel icon" />
</p>

<h1 align="center">Vexel</h1>

<p align="center">
  <b>Every game you play, one app.</b><br />
  Stream your Xbox, play Xbox Cloud Gaming, stream your gaming PC and (in preview) your PlayStation, all from one controller-first app for Windows, Mac, Linux and the Steam Deck.
</p>

<p align="center">
  <a href="https://github.com/tjrchampion/vexel/releases/latest"><b>Download Vexel</b></a> ·
  <a href="https://tjrchampion.github.io/vexel/">Website</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="#features">Features</a> ·
  <a href="https://github.com/tjrchampion/vexel/discussions">Discussions</a>
</p>

<p align="center">
  <img src="docs/screenshots/home.png" width="900" alt="Vexel's Home page: a large banner for the game you played last (Halo Infinite on the Living Room Xbox), then Jump back in mixing an Xbox game, a Cloud game and a PC game, with filters for Xbox, Cloud, PC and PlayStation" />
</p>

Vexel puts every game you can stream on one page, whatever it runs on: your Xbox, Microsoft's cloud, your gaming PC or your PlayStation. Pick one and press Play; Vexel wakes the device if it needs to. It's built for a controller: it opens full screen, every menu works with the D-pad, and the in-game menu is one button combo away. Adaptive bitrate, hardware decoding and automatic reconnects keep the picture smooth and the latency low, and it tells you plainly when the connection is struggling.

- **Xbox remote play:** your own console, over your home network or away from home.
- **Xbox Cloud Gaming:** Game Pass Ultimate games with no console.
- **PC streaming:** your gaming PC through [Sunshine](https://github.com/LizardByte/Sunshine), at your screen's resolution.
- **PlayStation (preview):** your PS5 or PS4 through Remote Play, with DualSense haptics and adaptive triggers.
- **Play together:** a friend at another house joins your Xbox stream as Player 2, with voice chat.

Free and open source (MIT). Your sign-ins stay on your computer, in the system keychain.

> Vexel is an independent, open-source project. It is not affiliated with, endorsed by or supported by Microsoft, Xbox, Sony or PlayStation. It uses the same unofficial streaming service as the Xbox web player, which Microsoft can change at any time.

## Features

- **Every game you play, in one place:** **Home** puts your Xbox games, Xbox Cloud Gaming, your gaming PC's games and your PlayStation together, artwork first. **Jump back in** has what you played last on any device, then there's a row per console, PC and PlayStation, with filters and search across all of them. Press Play and Vexel wakes the device if it needs to. Consoles, PCs and PlayStations are set up on the **Devices** page.
- **Look around before you sign in:** without an Xbox account, Home shows what's in Xbox Cloud Gaming (new releases and genre rows, from Microsoft's public catalogue), and pressing Play asks you to sign in. PCs and PlayStations don't need an Xbox account at all.
- **Play together:** a friend at another house joins your stream. They see the picture, hear the game, and their controller becomes Player 2 on your console, like Steam Remote Play Together. Talk to each other with built-in voice chat. They need Vexel, not Game Pass or an Xbox. [How it works](#play-together)
- **Your console and the cloud:** stream your own Xbox, or play **Xbox Cloud Gaming** games with Game Pass Ultimate, no console needed. Both get the same player, menu and controls.
- **Controller-first:** full screen on handhelds, D-pad navigation everywhere, and controller and connection status at a glance.
- **Couch mode:** a full-screen layout for the TV, made for a controller: every device's games in big rows, the game you're on in a spotlight with its artwork behind everything, and search with an on-screen keyboard. It opens by itself from Steam Big Picture and the Steam Deck's Game Mode. [More](#couch-mode)
- **Add to Steam:** one button puts Vexel in your Steam library, with artwork. Consoles and games can have their own tiles that go straight into a stream.
- **Your games, front and centre:** each console card shows the game running on it (or your last played game), and the connecting screen fills the display with art from your library.
- **In-game stream menu:** hold <kbd>View</kbd> + <kbd>Menu</kbd> (or tap the screen) to change bitrate, picture, clarity, volume, rumble and microphone without leaving the game. It has four tabs (**Game**, **Picture**, **Sound & controls** and **Stream**) switched with <kbd>LB</kbd> / <kbd>RB</kbd> (<kbd>Tab</kbd> or <kbd>Q</kbd> / <kbd>E</kbd> on a keyboard), with **Disconnect** along the bottom.
- **Stable streaming:**
  - adaptive bitrate that backs off before the picture freezes
  - lost-packet recovery
  - fast keyframe repair
  - automatic reconnect when the connection drops
- **Low latency:**
  - hardware decoding drawn straight from the GPU (Direct3D 11 on Windows, Metal on macOS)
  - controller input sent the instant it changes
  - no frames queued for display
- **Clear feedback:** short messages when the network, frame rate or battery needs attention, and when things are back to normal.
- **Sharper picture:**
  - **Quality:** Sharpest (1440p, 4K where offered) or Fastest (720p, about 10 ms quicker and far less data)
  - **Enhance:** a stream smaller than your screen is enlarged edge-aware, in the style of AMD FSR 1, so text and edges stay crisp
  - an optional halo-free Clarity boost, plus Fit, Fill and Stretch for screens that aren't 16:9
- **Accessibility: colour filter** for red-green (deuteranopia, protanopia) or blue-yellow (tritanopia) colour blindness. It shifts colours that look alike to you apart, so team colours, map markers and health bars are easier to tell apart; it doesn't just simulate the condition. Choose it and its strength in Settings, or switch it live from the stream menu. Done on the GPU, and costs nothing when off ([before and after](docs/screenshots/colour-filter.png)).
- **Mini player:** F8 (or **Mini player** in the stream menu) shrinks the stream to a small window that stays on top in a corner of the screen, for watching a queue, matchmaking or a cutscene while you do something else. Drag it anywhere and Vexel remembers the spot; double-click it to go back. The controller keeps playing; the mouse and keyboard are yours again ([screenshot](docs/screenshots/mini-player.png)).
- **Connection advice:**
  - while connecting, a warning if this device is on 2.4 GHz or weak Wi-Fi, or the console is on Wi-Fi;
  - about 20 seconds in, if the stream's own numbers show trouble, a short message and **Connection tips** in the stream menu, with **Suggested settings** to apply a fix;
  - the tips again in the summary after the stream;
  - **Test connection** on the Sessions page runs a 12-second test stream before you play.
- **Stats on screen:** F3 (or the stream menu) shows a one-line readout; press again for a detailed panel with where the delay goes, the network, the picture, the controller and the last minute as a graph.
- **Play from anywhere:** at home or away. Vexel finds a direct path to your console over the internet, and shows which route it's using.
- **Type on the console:** type with a keyboard, or the touch keyboard on a handheld, and the text goes straight into the console's text box (search, sign-ins, messages), updating as you type.
- **Console control:** turn your Xbox off or restart it from its card, or end a stream with "End and turn off Xbox".
- **Start a game from Vexel:** **Your games** on the Devices page lists the games installed on your console, the ones you played last first. Pick one and Vexel wakes the console, starts the game and opens the stream as it loads. With more than one console, choose whose games to show. Needs remote features on the console. Right-click a game to copy a shortcut that goes straight into it.
- **One library, console and cloud:** games under **Your games** that are also in the cloud get a **Cloud** button, so you can stream them without waking the console. Recently played games that aren't installed show below, ready to play in the cloud. Filter by **All**, **On console** or **Cloud**, and search both at once. On the Cloud page, games installed on one of your consoles say so ("On Living Room") with **Play on console**.
- **Picks up after sleep:** put a handheld to sleep mid-game and the stream reconnects by itself when it wakes, once Wi-Fi is back.
- **Instant replay:** keep the last 30 seconds and save them as an MP4 clip (F10, or the stream menu). Off by default.
- **Clips:** the **Clips** page shows your screenshots, clips and achievement clips, newest first and grouped by game, with All / Screenshots / Clips / Achievements filters. Open one to see it full size or play a clip, trim a clip into a shorter copy (no re-encoding, so it's instant), or show, copy, rename or delete it. Works with a controller ([screenshot](docs/screenshots/clips-page.png)).
- **Go live:** broadcast your stream to **Twitch**, **YouTube** or any RTMP(S) server from the stream menu (**Stream** tab), with a small LIVE badge while you're on air. The console's own video goes out as it is, without re-encoding, so it adds no lag and almost no work for your device; game sound goes too. It reconnects by itself if the connection drops. [How it works](#go-live)
- **Keyboard and mouse:** play without a controller. WASD and the mouse drive the sticks, clicks are the triggers, and every key can be changed on the Mapping page. On by default when no controller is connected; click the picture to start. Mouse sensitivity changes live from the stream menu.
  - **Real keyboard and mouse (experimental):** for games and apps that support them (Edge, Flight Simulator, Halo…), keys and the mouse reach the console as a real keyboard and mouse. Tap Esc for the game; hold Esc for Vexel's menu.
- **Your controller, your layout:** the **Mapping** page shows your games with their art and a picture of the controller: click a button to change what it does. Give each game its own layout and Vexel switches to it by itself when that game starts, even mid-stream. Elite / DualSense Edge back paddles, and gyro aiming on a DualSense, DualShock 4 or Switch Pro controller. Make any button (triggers too) **turbo** (presses repeatedly while held, 2 to 20 times a second) or **toggle** (tap to hold, tap again to let go); keys get it too when you play with keyboard and mouse. Each game can also have its own keyboard and mouse (real keyboard and mouse for Edge, Flight Simulator or Halo, controller emulation everywhere else), mouse speed and picture (Enhance, Clarity), switched with the game.

  <img src="docs/screenshots/mapping-turbo.png" width="860" alt="The Mapping page: a game with turbo and toggle buttons tagged on the controller, the Normal / Turbo / Toggle choice, and its own keyboard, mouse and picture settings" />
  - **Sticks and triggers:** set each stick's deadzone, where full speed starts, its response curve (Linear, Smooth, Aggressive or your own) and an anti-deadzone to get past the game's own deadzone; a trigger deadzone and hair trigger (any pull is a full pull). Connect a controller and the Mapping page shows your stick and what the console gets, live.
  - **Macros:** one press plays a short sequence ("A, wait 50 ms, B"), started by a back paddle, a button combo or a key. Type it, build it from buttons, or record it from your controller. Press again to stop; up to 10 seconds; it waits while the stream menu is open.
  - Sticks, macros and touch controls can be set per game too, or left as "Same as all games".

  <img src="docs/screenshots/mapping-sticks.png" width="860" alt="The Mapping page: stick deadzones and response curve with a live preview of the stick, hair trigger, and a list of macros with one being made" />
- **Touch controls:** on a touchscreen handheld or tablet with no controller, two sticks, A B X Y, bumpers, triggers, the D-pad and View / Xbox / Menu appear over the stream when you touch the screen (or always, or never). Set their size and opacity on the Mapping page; tap anywhere else for the stream menu.

  <img src="docs/screenshots/touch-controls.png" width="860" alt="On-screen touch controls over the stream: left stick pushed up and right, A and RT pressed" />
- **Launch shortcuts:** add Vexel to Steam, Armoury Crate or Playnite with `--stream` and go straight into a stream (see [Shortcuts](#shortcuts)).
- **Party chat and Discord:** your mic goes to the console, so Xbox party chat works, and so does Discord voice moved to the Xbox (Discord app: join a voice channel, then Transfer to Xbox). F9 or a controller button (a back paddle suits it) mutes, or is held to talk with push to talk. The stream menu mutes the mic while open, and a small icon shows when you're muted or talking. Pick the microphone and test its level in Settings. **Party & Discord chat…** in the stream menu opens the console's guide.
- **Friends and achievements:** the **Friends** page shows who's online and what they're playing, and your games' achievements and gamerscore. Unlocks pop up while you stream.
  - **Achievements in the stream menu:** **Achievements** on the Game tab shows the game you're playing: your gamerscore, how much is done, and every achievement with its icon, gamerscore, and when you unlocked it or how far along you are (34 / 50). The closest to unlocking come first; hide the ones you've already got. Secret ones keep their description hidden until you unlock them. The menu also shows what's next ("Next: Road Trip · 34/50") ([screenshot](docs/screenshots/achievements-panel.png)).
  - **Achievement clips:** when you unlock an achievement, Vexel saves a 25-second clip of the moment (20 seconds before, 5 after) to Videos › Vexel, named after the achievement. On by default for console streams; turn it off in Settings.
- **Messages without leaving the game:** when a friend sends you an Xbox message, it pops up in a corner for a few seconds ("Sam: you on tonight?"). **Messages…** in the stream menu lists your conversations; open one to read it and reply with a quick reply (**On my way**, **5 minutes**…) or type your own. Game invites show there too, with **Accept on the console** (it opens the guide, where the invite is). Choose alerts from everyone, favourites only or nobody in Settings; the **Friends** page has a **Messages** tab, and the sidebar shows how many are unread ([screenshot](docs/screenshots/messages-panel.png)).
- **Game audio, rumble and screenshots.**
- **Made for the ROG Ally:**
  - runs the 120 Hz panel at the stream's 60 Hz
  - keeps the device awake
  - turns off Wi-Fi background scans while streaming
  - warns when the battery is low
- **Discord status:** "Playing *game* via Vexel" with the game's art while you stream, the party size when you play together, and a **Get Vexel** button for friends who want to join in.
- **Safe updates:** new versions install themselves on Windows, Mac and Linux, and every update is checked against Vexel's signature first. Or install with [Scoop](#install-windows) or [Homebrew](#install-mac).
- **Private sign-ins, no password prompts:** your sign-ins are kept in the system's own secret store (the Keychain on a Mac, encrypted for your account on Windows, the keyring on Linux), and Vexel never makes it ask for your password. [Details](docs/ACCOUNTS.md#where-sign-ins-are-kept)

## Screenshots

| Connecting | In-game stream menu |
|---|---|
| <img src="docs/screenshots/connecting-with-art.png" alt="Full-screen connecting screen with game art and a progress bar" /> | <img src="docs/screenshots/stream-menu.png" alt="Stream menu over the game: live stats on the left, and on the right the Game tab (Resume, Xbox button, typing, party chat, screenshot, clip, mini player) with Disconnect and End and turn off Xbox along the bottom" /> |

| Connection message | Reconnecting |
|---|---|
| <img src="docs/screenshots/stream-toast.png" alt="A short in-game message about network trouble" /> | <img src="docs/screenshots/stream-reconnecting.png" alt="Reconnecting screen over the last frame, with a Disconnect button" /> |

| Settings | Sign in with your phone |
|---|---|
| <img src="docs/screenshots/settings.png" alt="Settings page with stream profiles, quality and bitrate" /> | <img src="docs/screenshots/phone-sign-in.png" alt="Connect Microsoft / Xbox: a QR code to scan with your phone, or microsoft.com/link and a short code" /> |

| Devices | Couch mode search |
|---|---|
| <img src="docs/screenshots/devices.png" alt="The Devices page: gaming PCs running Sunshine (one playing Cyberpunk 2077, one to pair, one offline) and PlayStations on the network (on, in rest mode, not paired yet)" /> | <img src="docs/screenshots/couch-search.png" alt="Couch mode's search: an on-screen keyboard on the left and matching games from every device on the right" /> |

| Mini player | Colour filter (red-green) |
|---|---|
| <img src="docs/screenshots/mini-player.png" alt="The stream in a small always-on-top window in the bottom-right corner, over another app" /> | <img src="docs/screenshots/colour-filter.png" alt="A test card before and after the deuteranopia colour filter, and both as seen with deuteranopia: the hidden digit shows after correction" /> |

<sub>Home and couch mode show games from Microsoft's public Xbox Cloud Gaming catalogue, with the catalogue's own artwork; in the app you see your own games. Clips and Play together use sample content. Game names and artwork belong to their publishers.</sub>

## Getting started

### What you need

- **An Xbox Series X|S or Xbox One** with remote play turned on:
  1. On the console, go to **Settings → Devices & connections → Remote features**.
  2. Turn on **Enable remote features**.
  3. Under **Power mode**, choose **Sleep**, so Vexel can wake the console.
- **A Windows 10 or 11 PC or handheld** (x64), **a Mac with Apple Silicon** (macOS 13 or later), or **a Linux PC or Steam Deck** (x64).
- **A good home network.** The console on Ethernet and this device on 5 or 6 GHz Wi-Fi works best.

### Install (Windows)

1. Download **Vexel-Setup.exe** from the [latest release](../../releases/latest) and run it. It installs Vexel for you only, so there's no admin prompt, adds it to the Start menu (and the desktop, if you tick the box), and you can remove it from **Settings › Apps** like any other app. Rather not install anything? Download **Vexel.exe** instead: it's the whole app in one file and runs from anywhere.
2. Open Vexel. The first launch unpacks its video libraries, which takes a few seconds, behind a progress window.
3. Press **Connect** on Home to sign in with your Microsoft account: scan the QR code with your phone (or go to microsoft.com/link and type the code) and approve. Your password never goes through Vexel. Only streaming your gaming PC or PlayStation? Skip this and add them on **Devices**.
4. Your games show up on Home: pick one and press **Play**.

From then on, Vexel updates itself: new versions download in the background and install when you restart.

> **Windows will warn you the first time.** Vexel's Windows builds aren't code-signed (a certificate costs money every year), so Windows shows "Windows protected your PC": choose **More info → Run anyway**. If your PC has **Smart App Control** turned on (some new Windows 11 PCs), it blocks unsigned apps with no way to run them; you'd have to turn Smart App Control off in Windows Security, which Windows won't let you turn back on without resetting the PC.

**Is it safe?** Every release is built from this repository's source by GitHub Actions ([the workflow](.github/workflows/release.yml)), and Vexel only installs updates whose manifest is signed with the project's own release key and whose file matches its SHA-256 (see [docs/RELEASING.md](docs/RELEASING.md)).

**With Scoop:** if you use [Scoop](https://scoop.sh), add Vexel's bucket and install it from there:

```powershell
scoop bucket add vexel https://github.com/tjrchampion/vexel
scoop install vexel/vexel
```

### Install (Mac)

1. Download **Vexel.dmg** from the [latest release](../../releases/latest) and open it.
2. Drag **Vexel** onto the **Applications** shortcut next to it.
3. The first time, right-click Vexel and choose **Open**, then **Open** again. Vexel isn't notarized by Apple (that needs a paid Apple developer account), so macOS asks once.

**With Homebrew:** add Vexel's tap, trust it (Homebrew asks this for taps outside its own), then install:

```bash
brew tap tjrchampion/vexel https://github.com/tjrchampion/vexel
brew trust tjrchampion/vexel
brew install --cask vexel
```

The first time you open it, macOS still blocks it: choose **Open Anyway** for Vexel in **System Settings › Privacy & Security**.

From then on Vexel updates itself, like the Windows version: new versions download in the background, are checked against Vexel's signature, and install when you restart. Updates don't bring the macOS prompt back.

### Install (Linux / Steam Deck)

1. Download **Vexel-x86_64.AppImage** from the [latest release](../../releases/latest). On a Steam Deck, do this in **Desktop Mode** (press the Steam button, then **Power → Switch to Desktop**).
2. Put it somewhere you'll keep it, for example a folder called `Applications` in your home folder. Vexel updates the file in place, so it needs to be in a folder you own.
3. Make it executable: right-click it, choose **Properties → Permissions** and tick **Is executable**. Or in a terminal: `chmod +x Vexel-x86_64.AppImage`.
4. Double-click it to open Vexel, sign in with your Microsoft account (you approve a short code on your phone), and pick your console.

Everything Vexel needs is inside the AppImage. It runs on SteamOS 3.5 or later and on current Linux distributions (Ubuntu 22.04, Fedora 38 and newer, and others). From then on, Vexel updates itself like the Windows and Mac versions.

> If double-clicking does nothing on a desktop Linux, your system may need FUSE to run AppImages (Ubuntu: `sudo apt install libfuse2t64`, or `libfuse2` on 22.04). SteamOS already has it. Or run it with `--appimage-extract-and-run`.

**Add to Steam as a non-Steam game** (to play from Game Mode on the Deck):

The quick way: in Vexel, open **Settings → Launcher** and choose **Add to Steam**, then restart Steam. Vexel adds itself, with artwork, for every Steam account on the computer. Or by hand:

1. In Desktop Mode, open **Steam**.
2. Choose **Games → Add a Non-Steam Game to My Library…**, then **Browse…**.
3. Change the file type to **All Files**, find **Vexel-x86_64.AppImage**, and choose **Open**, then **Add Selected Programs**.
4. Optional: right-click Vexel in your library, choose **Properties**, and add `--stream` under **Launch options** to go straight into your last console (see [Shortcuts](#shortcuts)). You can set the artwork there too.
5. Go back to Game Mode (the **Return to Gaming Mode** icon on the desktop). Vexel is in your library under **Non-Steam**.

**Game Mode notes:**

- **Controls:** Steam presents the Deck's controls to Vexel as an Xbox controller, so the default controller layout is the right one. The Steam and **…** buttons stay Steam's; use **View + Menu** for the stream menu and the stream menu's **Xbox button** for the console's guide.
- **Typing:** **Type on the console** in the stream menu opens Steam's on-screen keyboard. **Steam + X** opens it too.
- **Screen:** the launcher and the stream fill the screen. The Deck's screen is 1280 × 800, so **Quality → Fastest** (720p) in Settings looks the same there, with less delay and far less data. The 16:9 picture gets thin bars top and bottom; choose **Fill** in the stream menu to cover the screen instead.
- **Performance overlay:** Steam's performance overlay (the **…** button → battery icon) works over Vexel. Leave the frame limit off: Vexel paces itself to the console's 60 frames a second.
- **Sign-in and settings:** both are kept in `~/.xstream`, the same for Desktop Mode and Game Mode.
- Screenshots and clips are saved in **Pictures › Vexel** and **Videos › Vexel** in your home folder.

### Cloud gaming (no console needed)

Open **Cloud** in the sidebar to play Xbox Cloud Gaming games from Microsoft's servers. You get the same player, stream menu, controls and connection messages as for your console.

- **What you need:** **Xbox Game Pass Ultimate** for the full cloud library. Without it, free-to-play games (such as Fortnite) still work where cloud gaming is offered. Cloud gaming isn't available in every country.
- **How it works:** recently played games come first, then your whole library, with search. Pick a game and Vexel finds a server.
- **Queues:** at busy times there may be a queue, and the connecting screen shows the estimated wait.
- **Picture:** cloud streams run at up to 1080p. A Series X at home can send 1440p.

### Gaming PCs (Sunshine)

Vexel can also stream a gaming PC running [Sunshine](https://github.com/LizardByte/Sunshine), the free GameStream host, with its own client code. It's new and hasn't been tried against a real Sunshine yet (see [docs/PC-STREAMING.md](docs/PC-STREAMING.md)).

- **Set up:** install and start Sunshine on the PC. In Vexel's PC setup, PCs on your network show up by themselves, or use **Add PC** with the PC's address. Choose **Pair**, then type the 4-digit PIN Vexel shows into Sunshine's web page (PIN tab). You only pair once.
- **Play:** the PC's apps (Desktop, Steam Big Picture, the games you added in Sunshine) appear on Home with their box art. Pick one to stream it. Leaving the stream keeps the app running on the PC; **Quit** in PC setup closes it.
- **Controls:** your controllers become controllers on the PC, with rumble. Click the picture to use your keyboard and mouse on the PC; hold Esc for the stream menu.
- **Picture:** H.264 at 1080p60 (720p with the 720p setting), at your bitrate setting. Lost video and audio packets are rebuilt from the PC's error-correction data.
- **Command line:** `xstream pc list | pair <address> | apps <address> | stream <address> <app> | quit <address>`. `xstream pc fake-host` runs a pretend PC to try it all without one.

### Playing away from home

Vexel works over the internet as well as on your home network. You don't need to set anything up in Vexel, but your home network has to let the console be reached:

1. On the Xbox, open **Settings → General → Network settings** and check the **NAT type**:
   - **Open** or **Moderate** works.
   - **Strict** usually won't connect. Turn on **UPnP** in your home router's settings, then choose **Test NAT type** on the Xbox.
2. Keep **remote features** on, with power mode on **Sleep**. Vexel wakes the console from anywhere.
3. Away from home, you need a reasonable connection: about 15 Mbps or more, and ideally under about 60 ms ping to home. Choose the **Smooth** profile for patchy networks.

**How it connects:** Vexel asks public STUN servers (Google's and Cloudflare's) for its own internet address, then exchanges addresses with the console through Xbox's servers. The two connect directly, and the game stream never passes through anyone else's servers. The stream menu shows the route (*Home network* or *Internet*), and the full details are in the session log.

**If it can't connect away from home**, Vexel says so instead of hanging. Some networks block direct connections, notably workplaces, hotels and some mobile carriers. Two ways round that:

- **A VPN back to your home network.** For example, [Tailscale](https://tailscale.com/kb/1019/subnets) or WireGuard with a "subnet router" at home. Vexel then sees the console as if you were home.
- **Your own TURN relay server.** For example [coturn](https://github.com/coturn/coturn). Add it to `settings.json` in `%USERPROFILE%\.xstream` (`~/.xstream` on macOS):
  ```json
  "IceServers": [
    "stun:stun.l.google.com:19302",
    "turn:turn.example.com:3478;username;password"
  ]
  ```
  The stream then travels through your relay when no direct path exists. That adds a little latency.

### Play together

<p align="center">
  <img src="docs/play-together.svg" width="860" alt="Your Xbox streams to your Vexel; your Vexel sends the picture and sound to your friend's Vexel, directly and encrypted; your friend's controller comes back and reaches the console as Player 2" />
</p>

A friend at another house can join the game you're streaming. They see your picture and hear the game, and their controller is added to your console as the next player (Player 2, then 3 and 4). Up to three friends can join.

**Invite a friend:**

1. Start a stream as usual.
2. Open the stream menu (hold <kbd>View</kbd> + <kbd>Menu</kbd>, or press <kbd>Esc</kbd>) and choose **Play together…**. Or, in Vexel's main window, open **Play together** in the sidebar (or **Play together** on the Devices page's stream header) and press **Share this stream**.
3. The invite (a code starting `VX1-`) is copied for you. Send it to your friend in any message.

The panel shows who's in, with their ping and loss, a **Remove** button for each friend, and **Stop sharing**. You get a message when a friend joins or leaves.

**From the main window too:** while you stream, the **Play together** page has a **Your stream** card that does the same as the panel: the invite with **Copy invite**, the players with **Remove** (and **Mute** and a volume for each friend's voice), **Voice chat** and **Voice volume**, a box for a friend's reply code, and **Stop sharing**. It's handy on a Mac or PC where Vexel's window stays in view. The page and the stream menu stay in step, whichever you use, and the sidebar shows how many of you are playing.

**Join a friend:** open **Play together** in Vexel's sidebar, paste the invite, check your name and press **Join**. You don't need to sign in: on the sign-in screen, choose **Join a friend's stream**. Your controller works with your own button layout, rumble comes through, and your own stream menu has volume, stats, full screen and **Leave**.

**Voice chat:** while friends are in, you can talk to each other (up to four of you). It's on by default and uses the same microphone as party chat: **F9** or your controller's mic button mutes you, or hold them if you choose push to talk. Turn it off, or change **Voice volume** (friends' voices, separate from the game's), on the stream menu's **Sound & controls** tab or the **Play together** page. Your microphone only goes to the console as well if **Microphone (chat)** is on; a friend's only ever goes to you and the other friends. In the Play together panel (and on the page) a speaker lights up next to whoever's talking, and each friend has **Mute** and a volume, just for you. Over the game, a small card shows who's talking. A friend gets the same: the setting in their stream menu, mute with F9 or the mic button, and who's talking over the game. On a Mac, the first time, macOS asks to allow the microphone.

**What your friend needs:** Vexel on a Windows PC or a Mac, and a controller (or keyboard and mouse). Not Game Pass, not an Xbox, not even an Xbox account.

**Your upload carries their picture.** While you play together, the console's picture is capped at about **15 Mbps** for both of you (most home uploads can't carry a full-quality stream per friend). If a friend keeps losing packets, Vexel lowers it further, down to 5 Mbps, and raises it again when things are clean. It goes back to normal when the last friend leaves. Two settings in `settings.json` change this: `TogetherMaxMbps` (default 15), and `TogetherGuestXboxButton` (default off: a friend's Xbox button is ignored, so they can't open the guide over your game).

**How it connects (no server):** the invite carries the addresses you might be reached at: your local network address (a friend on the same Wi-Fi), your public address (from the same public STUN servers as above) and, where your router allows it, a port it opens for Vexel (UPnP or NAT-PMP, closed again when you stop). Your friend's Vexel tries them all at once and uses the first that answers. Everything is encrypted (AES-256-GCM with a key that's only in the invite, new each time you share), and nothing passes through anyone else's servers. Voice goes the same way: each friend's voice comes to you (Opus, about 32 kbps, with error correction for lost packets) and your Vexel passes it on to the others unchanged, ahead of the picture, so a busy upload doesn't hold up someone talking.

**If it can't connect straight away:** some routers only let a connection in once both sides have tried. After a few seconds your friend's Vexel shows a **reply code** (starting `VXR1-`) and copies it. They send it to you; in the Play together panel (or on the Play together page) choose **Paste reply code**. Both sides then connect at the same moment, which gets through most home routers. If that still fails (both routers are the strictest kind, or a workplace network), a VPN such as Tailscale between you and your friend works.

| Your Play together panel | Your friend's window |
| --- | --- |
| <img src="docs/screenshots/together-host-panel.png" alt="The Play together panel in the stream menu: the invite code, the players (Sam talking, Jordan muted, each with ping, loss, Mute, Volume and Remove; your own Mute mic), and Paste reply code, Copy invite and Stop sharing" /> | <img src="docs/screenshots/together-guest.png" alt="The friend's stream menu while playing together: whose stream it is, that they're Player 2, live stats, volume, stats, full screen and Leave" /> |
| **The Play together page** | **When the routers need a reply code** |
| <img src="docs/screenshots/together-page.png" alt="Vexel's Play together page while sharing: the invite with Copy invite, the players (Player 1 you, Sam talking and Jordan muted, each with Mute, a volume slider and Remove), Voice chat with Voice volume, a box for a reply code, Stop sharing, and below it the Join a friend box" /> | <img src="docs/screenshots/together-reply-code.png" alt="The friend's window asking them to send a reply code back to the host" /> |

### PlayStation (PS5 and PS4) — Preview

<p align="center">
  <img src="docs/screenshots/playstation-setup.png" width="860" alt="PlayStation setup on the Devices page: the Pair with Den PS5 panel with three steps and a PIN box, and three consoles on the network (Living room PS5 on and paired, Bedroom PS4 in rest mode with Wake, Den PS5 not paired with Register)" />
</p>

**Devices → PlayStation** finds the PS5s and PS4s on your home network, shows whether each is on or in rest mode, pairs Vexel with one and wakes it. Each paired console is then a tile on **Home** (showing the game it's running, when it says), and Play wakes it if needed and streams it with the same window, menu and controller handling as an Xbox stream (your controller becomes a DualSense: <kbd>View</kbd> presses the touchpad, <kbd>View</kbd> + <kbd>LB</kbd> is Create).

- **Pairing needs your PSN account ID** (a long number tied to your account, not your Online ID) and the 8-digit PIN the console shows under **Settings → System → Remote Play → Link Device** (PS5) or **Settings → Remote Play Connection Settings → Add Device** (PS4). Vexel doesn't sign in to PSN; the ID and the pairing are kept in `~/.xstream/playstation.json`.
- **Pairing, wake and streaming go through vexel-ps**, a separate AGPL-3.0 program based on [chiaki-ng](https://github.com/streetpea/chiaki-ng) that comes with Vexel ([helpers/vexel-ps](helpers/vexel-ps/README.md)). Vexel starts it and talks to it over a pipe; Vexel itself stays MIT. Without it, Vexel still finds consoles and says the PlayStation helper isn't installed. **Preview:** built and tested against a pretend console, not yet on a real PS5 or PS4. If you have one, please [say how it went](https://github.com/tjrchampion/vexel/issues/new?title=PlayStation%20preview%3A%20&labels=playstation). [docs/PLAYSTATION.md](docs/PLAYSTATION.md) explains how it fits together.
- From the command line: `xstream ps discover | register <ip> | wake <ip> | stream <ip> | standby <ip>`, and `xstream ps stream --fake` runs the whole flow against a pretend console.

PlayStation, PS4 and PS5 are trademarks of Sony Interactive Entertainment. Vexel isn't made, endorsed or supported by Sony.

### Couch mode

<p align="center">
  <img src="docs/screenshots/couch-mode.png" width="860" alt="Couch mode: Forza Horizon 5 in the spotlight (on the Living Room Xbox, played yesterday, a big A Play button) over its artwork, then Jump back in with Xbox, Cloud, PC and PlayStation games and the Living Room's games" />
</p>

A layout for playing from the sofa, in big type you can read from across the room. It has every game you can stream, whatever it runs on: **Jump back in** first, then a row for each console, PC and PlayStation, the Xbox Cloud Gaming library, your consoles with their power state, and the friends who are online. The game you're on fills the top of the screen (its name, where it is, when you last played it) with its artwork behind everything.

Move with the D-pad or stick, <kbd>A</kbd> to play or stream, <kbd>X</kbd> for more (turn a console off or restart it, Add to Steam), <kbd>Y</kbd> to search, <kbd>LB</kbd> / <kbd>RB</kbd> to jump between rows and <kbd>Menu</kbd> for Refresh, Settings or to quit.

<p align="center">
  <img src="docs/screenshots/couch-search.png" width="860" alt="Couch mode's search: an on-screen keyboard on the left and the matching games from every device on the right" />
</p>

**Search** opens an on-screen keyboard: type with <kbd>A</kbd> (<kbd>X</kbd> deletes, <kbd>Y</kbd> adds a space, or just type on a keyboard) and games from every device and the cloud show up beside it.

- Turn it on in **Settings → Launcher → Couch mode**, or start Vexel with `--couch`.
- It comes on by itself when Steam Big Picture or the Steam Deck's Game Mode starts Vexel (turn off **Couch mode from Steam** if you'd rather it didn't).
- To leave, press <kbd>B</kbd> and choose **Exit couch mode**, or use the menu.

Streams start exactly as they do from the usual layout.

### Go live

Broadcast what you're playing to Twitch, YouTube or your own RTMP server, straight from Vexel. No OBS, no capture card.

1. **Settings → Go live:** choose **Twitch**, **YouTube** or **Custom RTMP server** (an `rtmp://` or `rtmps://` address), and paste your **stream key** (Twitch: Creator Dashboard › Settings › Stream; YouTube: Studio › Go live › Stream). The key is kept in its own file in `~/.xstream`, readable only by you, never in `settings.json` or a diagnostics export, and never written to a log.
2. In a stream, open the stream menu, go to the **Stream** tab and choose **Go live**. The item shows how it's going: *Connecting…*, *Live 12:34 · 5.9 Mbps*, *Reconnecting…*, or what went wrong in plain words (for example, a wrong stream key). A **LIVE** badge sits in the top-right corner while you're on air. Choose **Stop live** to end it.

**How it works:** Vexel already receives the console's H.264 video and Opus game sound, so it sends the same video on (repackaged as FLV over RTMP, encrypted with RTMPS for Twitch and YouTube) instead of encoding it again. That's why it costs almost nothing and adds no input lag. The sound is converted to AAC, which every site accepts, with the encoder built into macOS or, on Windows, the one in Vexel's FFmpeg (LGPL). Video and sound keep in step on the stream's own timestamps. Vexel asks the console for a fresh keyframe every 2 seconds while live, as Twitch and YouTube require, so viewers can join at any moment. If the connection drops, Vexel reconnects by itself and carries on.

**Bitrate:** because the video isn't re-encoded, the only way to fit a site's limit is to ask the console for less. With **Cap the bitrate while live** on (the default), Vexel lowers the console's bitrate while you're live: to 6 Mbps for Twitch (its recommended maximum) and up to 51 Mbps for YouTube, or the value you choose. You see the same lower bitrate in your own picture while live; it goes back up when you stop. If you turn the cap off and your stream is above the site's limit, Vexel warns you when you go live.

**Good to know:** your microphone isn't included (only the game's sound). Your upload carries the broadcast, so a 6 Mbps stream needs a bit more than 6 Mbps of upload. Play together and Go live work at the same time; the lower of the two caps applies.

### Controls

| | Controller | Keyboard / touch |
|---|---|---|
| Move around the launcher | D-pad or left stick | Arrow keys, mouse |
| Select / back | A / B | Enter / Esc |
| Switch page | LB / RB | Ctrl+Tab |
| Stream the last-used console | Menu | |
| **Open the stream menu in a game** | Hold **View + Menu** | Esc, or tap the screen |
| Stream menu tabs | LB / RB | Tab / Shift+Tab, or Q / E |
| Xbox button (guide) | Your pad's Xbox button, or stream menu → Xbox button | |
| Screenshot | Stream menu → Take screenshot | F12 |
| Save the last 30 seconds (instant replay on) | Stream menu → Save last 30 seconds | F10 |
| Type on the console | Stream menu → Type on the console (opens the touch keyboard) | Just start typing; Enter finishes, Esc closes |
| Full screen / stats readout | Stream menu → Picture | F11 / F3 |
| Mini player (double-click it to go back) | Stream menu → Mini player | F8 |
| Mute the mic (or hold it, with push to talk) | Microphone button (Settings) | F9 |
| Leave the launcher's full screen | | F11 |

While the stream menu is open, the console gets no controller input, so you can change settings mid-game safely.

Typing, Turn off, Restart and Jump back in use the console's remote features (the same ones the Xbox mobile app uses), so **Enable remote features** must be on. They work for your own console, not for cloud games.

### Shortcuts

Add Vexel as a game in Steam ("Add a non-Steam game"), Armoury Crate or Playnite, with launch options. If Vexel is already open, the shortcut hands the stream to it instead of opening a second copy.

| Launch options | What it does |
|---|---|
| `--stream` | Streams the last console you used |
| `--stream "Living Room"` | Streams that console (its name or id) |
| `--game 9NKX70BBCDRN --stream "Living Room"` | Starts that game (its Microsoft Store id) on the console, then streams it |
| `--cloud FORTNITE` | Plays that Xbox Cloud Gaming title |

**Settings → Launcher → Shortcuts** shows the app's path and copies the options for you. For a game, right-click it under **Your games** on the Devices page and choose **Copy shortcut options**.

Or let Vexel do it: **Settings → Launcher → Add to Steam** adds Vexel itself, and right-clicking a console or a game on the Devices page (or <kbd>X</kbd> in couch mode) gives **Add to Steam** for a tile that goes straight into it. Each gets its own artwork. Restart Steam to see them. Vexel keeps a copy of Steam's list as `shortcuts.vdf.bak` before changing it, and never adds the same shortcut twice.

### Tips for the smoothest stream

- **Profile:** use **Balanced** (the default). Switch to **Competitive** for the lowest latency on a good network, or **Smooth** to ride out busy Wi-Fi.
- **Freezes or blockiness:** lower **Maximum bitrate** in the stream menu.
- **Ally frame rate:** if the frame rate drops on an Ally, turn **Clarity boost** off.
- **Diagnostics:** **Settings → Export diagnostics** creates a zip of recent session logs and device information, never your sign-in details, to attach to a bug report.

## Privacy

- **Sign-in:** your sign-ins are stored only on your device, in the system's secret store: the Keychain on a Mac, files encrypted for your Windows account, or the keyring on Linux (a private file on a Steam Deck, or when the keyring is locked). Settings, session logs and cached game art are in `~/.xstream` (`%USERPROFILE%\.xstream` on Windows). **Disconnect** on the Accounts page deletes the sign-in and everything fetched with it. [Details](docs/ACCOUNTS.md#where-sign-ins-are-kept)
- **Services Vexel talks to:**
  - Microsoft's sign-in and Xbox services: the console list, streaming, your recently played games and what's playing now, and the console remote-control service when you type, turn the console off or start a game
  - public STUN servers (Google, Cloudflare), which only see your internet address. They tell Vexel that address so it can connect to the console from away from home. The game stream doesn't pass through them.
  - the Microsoft Store image service and the Game Pass catalogue, for game names and art (also before you sign in, for the games Home shows then; only your language and country are sent)
  - the update feed
  - the Discord app on your own device, if it's running and the Discord setting is on
  - **Play together:** while you share a stream, the picture, sound and your friend's controller go directly between your Vexel and theirs, encrypted with a key that's only in the invite. To let your friend reach you, Vexel asks your home router to open a port (UPnP or NAT-PMP) while you share, and closes it when you stop. The invite contains your internet and home-network addresses, so only send it to people you're playing with.
  - **Store:** IsThereAnyDeal, for prices: what you search for or open, your country, and Vexel's (or your own) API key. Buying happens on the shop's own site.
- **Vexel friends** (off until you turn it on):
  - The party server ([source](server/party)) **stores nothing**: no database, no files, no logs of who connects. There's no account, name, email or password on it.
  - You're a key made on your device, kept in its secret store; your friend code is made from it. Your friends and blocked lists stay on your device, in an encrypted file.
  - Invites and names are encrypted from device to device. The server can't read or change them.
  - While you're connected it has to know, in memory only, your internet address, your public key, the friend codes you allow, and who you're messaging and when. It forgets them when you disconnect.
  - Only people you've both added can see you're online or message you. **Appear offline** hides you; **Delete my data** removes your key and lists.
  - Connections to the server go through Cloudflare, which sees your internet address and handles the secure connection under [its own privacy policy](https://www.cloudflare.com/privacypolicy/). It can't read your invites either.
  - Joining a friend's stream connects you directly, so you and they see each other's internet addresses.
  - **Voice parties:** voices go directly between players' computers, encrypted with a key that's only in the invite, and never through the party server. One member (whoever started the party, or whoever it passed to) carries it: they receive everyone's voice and pass it on. That member and each person see each other's internet and home-network addresses. Someone who's been sent an invite to a friend's party may not be your friend too. Nothing is recorded. The microphone is open only while you're in a party and unmuted, and while you're in one Vexel may ask your router to open a port (UPnP or NAT-PMP), and closes it when you leave. STUN servers are used as above.
  - Notifications are kept only while Vexel is running.
- **No telemetry:** Vexel sends no analytics and no crash reports. Diagnostics only leave your device if you send the zip yourself.

## Building from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), plus SDL2 and FFmpeg. libopus is optional: game audio decodes faster with it, and falls back to a built-in decoder without it.

- **macOS:**
  ```
  brew install ffmpeg sdl2 opus
  ```
- **Linux (Debian/Ubuntu):**
  ```
  sudo apt install libsdl2-2.0-0 ffmpeg libopus0
  ```
- **Windows:** put `SDL2.dll` and the FFmpeg shared DLLs (`avcodec-*.dll`, `avutil-*.dll`, `swresample-*.dll`) next to the app, or set `XSTREAM_FFMPEG` to their folder. Optionally add `opus.dll` (`./scripts/build-opus-windows.sh` builds it).

```bash
./scripts/get-sipsorcery.sh            # once: patched WebRTC library (Windows: scripts/get-sipsorcery.ps1)
dotnet run --project src/XStream.App   # the launcher
dotnet run --project tests/XStream.Tests
```

**Mac release build:** `./scripts/publish-macos.sh` makes `dist/Vexel-mac.zip` with Vexel.app (self-contained, with SDL2 and libopus inside; video is decoded by macOS).

**Linux release build:** `./scripts/publish-linux.sh` makes `dist/Vexel-x86_64.AppImage` (self-contained, with SDL2, a minimal LGPL FFmpeg with VA-API hardware decoding and libopus inside). Run it on Ubuntu 22.04, the oldest system it should run on, for example in Docker from any machine: `docker run --rm -v "$PWD":/w -w /w ubuntu:22.04 scripts/publish-linux.sh --deps` (add `--platform linux/amd64` on an Apple Silicon Mac).

**Windows release build:** `./scripts/publish-windows.sh` makes `dist/Vexel.exe`, a single self-contained file. It runs on macOS, Linux or Git Bash. Run `./scripts/build-ffmpeg-windows.sh` first (it needs MinGW-w64 and nasm) for a minimal LGPL FFmpeg; that brings the exe down to about 30 MB. Run `./scripts/build-opus-windows.sh` too, for libopus. The full release process (GitHub build, code signing and signed update manifests) is in [docs/RELEASING.md](docs/RELEASING.md). The code-signing policy is in [docs/CODE_SIGNING.md](docs/CODE_SIGNING.md).

**PlayStation helper:** `./scripts/build-ps-helper.sh [mac|linux|win]` builds vexel-ps into `.cache/ps-helper/<rid>/`, where the three publish scripts pick it up (the release workflow builds it for all three). See [helpers/vexel-ps](helpers/vexel-ps/README.md).

**Command-line client:** useful for testing without the UI:

```bash
dotnet run --project src/XStream.Cli -- login            # sign in with a code
dotnet run --project src/XStream.Cli -- consoles         # list consoles and their IDs
dotnet run --project src/XStream.Cli -- play <serverId>  # stream with live stats
dotnet run --project src/XStream.Cli -- cloud            # Xbox Cloud Gaming access and games (read-only)
dotnet run --project src/XStream.Cli -- play cloud:<titleId> --headless   # a cloud session, no window
dotnet run --project src/XStream.Cli -- video-test       # decode + window test, no console needed
dotnet run --project src/XStream.Cli -- pad              # controller test, no console needed
```

**Play together without a console:** two copies on one machine (or two machines on a LAN). The host shares the built-in test pattern through the real Play together host and prints each guest's controller; the guest is the real guest player.

```bash
dotnet run --project src/XStream.Cli -- together-host --panel                   # prints the invite; the panel opens in its window
dotnet run --project src/XStream.Cli -- together-join VX1-...                   # in a second terminal: join it
dotnet run --project src/XStream.Cli -- together-host --loss 5 --invite-file /tmp/inv   # drop 5% of what's sent
dotnet run --project src/XStream.Cli -- together-join @/tmp/inv --fake-input            # stats every second: resends, keyframes, delay
dotnet run --project src/XStream.Cli -- together-host --voice-tone                       # voice chat: a tone as each side's voice
dotnet run --project src/XStream.Cli -- together-join @/tmp/inv --voice-tone             # (330 Hz host, 520 Hz guest; --voice-hz to change)
```

Other options: `--headless` (no window), `--no-upnp` and `--no-stun` (local addresses only), `--hide-addresses` on the host with `--reply-file <file>` on both, to test the reply-code fallback on one machine.

**Testing the Windows build on a Mac:** `tests/wine/run.sh` runs a Windows smoke test (test pattern → decoder → each renderer → screenshot, with a colour check) under Wine in Docker. AMD drivers and hardware decoding still need real Windows hardware.

<details>
<summary><b>How it works</b></summary>

### Project layout

The code still uses its original working name, XStream, for projects and namespaces. The app itself is Vexel.

```
src/XStream.Core     PlayStation Remote Play (PlayStation/: discovery, the vexel-ps helper client and protocol, a pretend helper),
                     Play together protocol (Together/: encrypted UDP, frame recovery, invites, NAT traversal),
                     Stability engine, Xbox sign-in and streaming API, video (FFmpeg decode, SDL2 window,
                     Direct3D 11 renderer), audio (Opus out, microphone in), controller input, update checks
src/XStream.WebRtc   WebRTC connection to the console (SIPSorcery), with the stability engine in the receive path
src/XStream.Player   One stream end to end: session, video, input, audio, the in-game menu, reconnects,
                     Play together (host panel and the guest player)
src/XStream.App      The launcher (Avalonia): sign-in, consoles, connecting screen, settings, controller navigation
src/XStream.Cli      Command-line client
src/XStream.Sim      Network simulator comparing Vexel's strategies against a standard receiver
tests/               Unit tests, WebRTC patch tests, the Windows smoke test and its Wine runner
scripts/, patches/   Release build, minimal FFmpeg build, and the SIPSorcery patch
```

The stream runs in its own process, a second copy of the app. That gives the video window its own main thread (macOS requires it), and a crash in native video code can't take the launcher down. A standby copy is kept warm, with libraries loaded and sign-in fresh, so pressing Stream starts quickly. The launcher watches the stream's heartbeat and closes a stream that stops responding.

### Stability engine

Vexel measures the incoming video every 100 ms and reacts before you see a problem:

| What it does | How |
|---|---|
| Lowers bitrate before a freeze | Watches queue build-up (delay trend), not just loss, and caps the console's bitrate with RTCP REMB |
| Keeps quality steady | After congestion it asks for a little under what got through, and holds a lower ceiling if the link keeps collapsing |
| Smooths uneven arrival | A playout buffer sized from jitter, with three profiles: Competitive, Balanced, Smooth |
| Recovers lost packets | RTCP NACK resend requests, with its own frame reassembly so a resend repairs the frame |
| Repairs a broken picture quickly | A keyframe request on the first decoder error. Damaged frames are held back, never shown smeared |
| Survives drops | Asks for a fresh session automatically when video stops, with up to 4 attempts, keeping the window, menu and controller |

### Latency

| Stage | Vexel |
|---|---|
| Reading and sending input | 1 kHz controller reads, sent on change, over an unordered, never-retransmit data channel (patched SIPSorcery) so a lost packet never holds up the next |
| Decode and display | Hardware decode on the renderer's own GPU device (zero-copy on Windows), newest frame only, no queued frames, flip-model swap chain |
| Network | Larger socket receive buffer so keyframe bursts aren't dropped; on Windows, Wi-Fi background scans off and game-class thread scheduling |
| Away from home | ICE with STUN (public address discovery) plus the console's Teredo-derived IPv4 candidates, for a direct peer-to-peer path; optional TURN relay for strict networks; the chosen route is logged |

The patch tests and the network simulator are in `tests/` and `src/XStream.Sim`.

</details>

## Status

Vexel streams real Xbox consoles today: sign-in, console list, 1440p60 video with audio and controller, the in-game menu, and connection messages. It's developed on macOS and Windows, and tested on the ROG Ally.

- **Unofficial protocol:** Vexel uses the same unofficial service as the Xbox web player. If Microsoft changes it, Vexel may need an update.
- **Party chat** is new and may not work with every console or party yet.

Bug reports and pull requests are welcome. Please attach the diagnostics zip (**Settings → Export diagnostics**) to bug reports.

## Credits

- Protocol details from [xbox-xcloud-player](https://github.com/unknownskl/xbox-xcloud-player) and [Greenlight](https://github.com/unknownskl/greenlight) by unknownskl (MIT).
- Built with:
  - [Avalonia](https://avaloniaui.net/) (MIT)
  - [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) (BSD-3-Clause)
  - [FFmpeg](https://ffmpeg.org/) (LGPL 2.1, dynamically linked; `scripts/build-ffmpeg-windows.sh` rebuilds the exact configuration shipped)
  - [SDL2](https://www.libsdl.org/) (zlib)
  - [SkiaSharp](https://github.com/mono/SkiaSharp) (MIT)
  - [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (MIT)
  - [libopus](https://opus-codec.org/) (BSD-3-Clause; `scripts/build-opus-windows.sh` builds the shipped DLL from the official release)
  - [Concentus](https://github.com/lostromb/concentus) (BSD-3-Clause)
  - [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) (MIT)
- PlayStation streaming uses **vexel-ps**, a separate AGPL-3.0 program based on [chiaki-ng](https://github.com/streetpea/chiaki-ng) (AGPL-3.0 with an OpenSSL exception). Source: [helpers/vexel-ps](helpers/vexel-ps/README.md) and chiaki-ng at the commit pinned there.
- Xbox is a trademark of Microsoft Corporation. ROG Ally is a trademark of ASUSTeK Computer Inc.
- **Built with AI.** Vexel is a personal project, built with the help of AI out of a desire to get as much performance out of remote play as possible.

## License

Vexel is released under the [MIT License](LICENSE). The libraries it uses keep their own licenses (see [Credits](#credits)). FFmpeg is LGPL 2.1, dynamically linked, and can be rebuilt from source with `scripts/build-ffmpeg-windows.sh`.

PlayStation streaming uses vexel-ps, a separate program that ships alongside Vexel under the [GNU AGPL 3.0 with the OpenSSL exception](helpers/vexel-ps/LICENSE), because it's based on chiaki-ng. Vexel only starts it and exchanges messages with it over a pipe ([docs/PS-HELPER-PROTOCOL.md](docs/PS-HELPER-PROTOCOL.md)); none of its code is in Vexel's. Its source is in [helpers/vexel-ps](helpers/vexel-ps/README.md), built with `scripts/build-ps-helper.sh` against chiaki-ng at the pinned commit.
