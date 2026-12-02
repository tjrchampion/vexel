cask "vexel" do
  version "0.12.0"
  sha256 "edec3b5a42c133c5da7fa6b4433a50c39844b3a7a204000caa53e28f46d91e68"

  url "https://github.com/tjrchampion/vexel/releases/download/v#{version}/Vexel.dmg"
  name "Vexel"
  desc "Stream your Xbox, Xbox Cloud Gaming, gaming PC and PlayStation"
  homepage "https://github.com/tjrchampion/vexel"

  livecheck do
    url :url
    strategy :github_latest
  end

  auto_updates true
  depends_on arch: :arm64
  depends_on macos: :ventura

  app "Vexel.app"

  zap trash: [
    "~/.xstream",
    "~/Library/Application Support/XStream",
    "~/Library/Saved Application State/app.vexel.player.savedState",
  ]

  caveats <<~EOS
    Vexel isn't notarized by Apple, so macOS blocks it the first time.
    Open System Settings > Privacy & Security and choose "Open Anyway" for Vexel,
    or run: xattr -dr com.apple.quarantine /Applications/Vexel.app
  EOS
end
