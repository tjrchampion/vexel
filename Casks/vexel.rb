cask "vexel" do
  version "0.8.0"
  sha256 "22c5f0a28e17cde68af0d41bdca90f770a7b16d8cfb9d08ce364ebfb984de064"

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
