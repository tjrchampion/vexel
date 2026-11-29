# Accounts

Vexel opens straight to Home. No account is needed for gaming PCs (Sunshine) or PlayStations: each one is paired once
with a PIN in **Devices**. The **Accounts** page (the card at the bottom of the sidebar) connects the rest:

| Service | What for | Sign-in |
|---|---|---|
| Microsoft / Xbox | Xbox consoles, Xbox Cloud Gaming, friends, messages, achievements | Device code (microsoft.com/link), built in |
| Twitch | Go live: the stream key is fetched for you | Device code, needs a Twitch client ID |
| YouTube | Go live: the stream key is fetched for you | Google's limited-input device flow, needs a Google client ID and secret |
| Discord | "Playing … via Vexel" | None (local app socket); status only |

Every sign-in is "sign in with your phone": a QR code and a short code, so it works from the couch with a controller.
When a service stops accepting the saved sign-in, only that service says **Expired · Reconnect**. Nothing else signs out.

## Registering Twitch

1. Go to <https://dev.twitch.tv/console/apps> and choose **Register Your Application**.
2. Name it (for example "Vexel"). OAuth Redirect URL: `http://localhost` (it isn't used by the device flow, but the form wants one).
3. Category: **Application Integration**. Client Type: **Public**. Public clients can use the device flow without a secret.
4. Copy the **Client ID**.

Vexel asks for one scope only: `channel:read:stream_key`. It reads the key through Helix `GET /helix/streams/key`.

## Registering Google (YouTube)

1. In <https://console.cloud.google.com/>, create a project and enable the **YouTube Data API v3**.
2. Under **OAuth consent screen**, set up an External app and add the scope `https://www.googleapis.com/auth/youtube.readonly`.
   While the app is in Testing, add your Google accounts as test users. Publishing it means going through Google's verification.
3. Under **Credentials › Create credentials › OAuth client ID**, choose the application type **TVs and Limited Input devices**.
4. Copy the **Client ID** and **Client secret**. For this client type Google doesn't treat the secret as confidential,
   but it's still needed on the token request.

Vexel reads the key of the channel's default stream: the stream bound to the persistent broadcast
(`liveBroadcasts?broadcastType=persistent`), or else the first of `liveStreams?mine=true`. The channel has to be enabled
for live streaming in YouTube Studio first, and that can take a day.

## Giving Vexel the IDs

Vexel takes the first one it finds, in this order:

1. Environment: `XSTREAM_TWITCH_CLIENT_ID`, `XSTREAM_GOOGLE_CLIENT_ID`, `XSTREAM_GOOGLE_CLIENT_SECRET`.
2. `~/.xstream/settings.json`: `"TwitchClientId"`, `"GoogleClientId"`, `"GoogleClientSecret"`.
3. Built into a release build: the constants in `src/XStream.Core/Accounts/LiveAccounts.cs` (`AccountClients`), empty in the source.

If none is set, the service shows **Not set up in this build**.

## Where sign-ins are kept

Everything secret goes through one store (`src/XStream.Core/Security`):

- **macOS**: the login Keychain, as generic passwords with the service "Vexel sign-ins" (Security.framework). The
  Keychain lets the app that saved an item read it without asking, and "the app" is its code signature, so builds are
  signed with Vexel's own certificate (docs/RELEASING.md) and every update can read what the last one saved.
- **Windows**: files in `~/.xstream/secrets`, encrypted with DPAPI for your Windows account (tied to the account, not
  the app, so updates read them too).
- **Linux**: the keyring through `secret-tool` (libsecret) when it's installed, running and unlocked; else owner-only
  files in `~/.xstream/secrets`.
- **Steam Deck (SteamOS)**: the owner-only files first. You might sign in in Desktop Mode, where KDE's wallet is open,
  and play in Game Mode, where it usually isn't running, so a sign-in kept in the wallet would disappear there. A
  sign-in an older version saved in the wallet is still read while the wallet is open, and moves to the file the next
  time it's saved.

**No prompts, on any system.** Vexel never makes the system ask for a password to reach its own sign-in:

- macOS: Keychain prompts are switched off; an item another build saved reads as missing (sign in again) and saving
  it goes to the private file, since macOS won't let us replace it.
- Windows: DPAPI is called with its "no UI" flag.
- Linux: a locked keyring, or a KDE wallet nobody has set up, would open an unlock or setup dialog (unseen in the
  Steam Deck's Game Mode), so the keyring is used only when D-Bus says it's already unlocked (checked without
  starting it); otherwise the private file.

A data folder other than `~/.xstream` (`XSTREAM_HOME`) gets its own Keychain/keyring name, so a test folder never
touches your real sign-in. `XSTREAM_SECRETS=file` forces the private-file store.

On the first start of this version, the old plain files move in: `tokens.json` (Microsoft), `live-key` (pasted Go
live key) and `pc/client.key` (this device's GameStream key). Each file gets a `.bak` copy. The file and its copy are
deleted only after the store returns the same text. If that fails, the file stays and the move is tried again on
the next start. Older Vexel versions won't find a sign-in once it has moved, so you'd sign in again after a downgrade.

PlayStation registrations are still in `playstation.json`. They're kept under `SecretStore.PlayStation(hostId)` once
that code adopts the store.

## Testing without a network

`XSTREAM_DEMO_ACCOUNTS=1|expired|firstrun|signedout|signin` shows sample states:

- `1`: Accounts with Xbox and Twitch connected.
- `expired`: the Xbox sign-in has expired.
- `firstrun`: the "Connect your stuff" step.
- `signedout`: Home with no Microsoft account.
- `signin`: the phone sign-in dialog.

Add `XSTREAM_DEMO_SHOT=file.png` to save a screenshot.
