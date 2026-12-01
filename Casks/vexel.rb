cask "vexel" do
  version "0.9.0"
  sha256 "6017151f5300155f6c29a9cfed21b3a58bc955b7054c520d8e900ebdd426467b"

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
