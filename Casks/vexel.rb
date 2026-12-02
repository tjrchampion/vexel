cask "vexel" do
  version "0.10.0"
  sha256 "6cc0bcd53395f4225dd5d1e5ae1ff7423ed518570611dcfbb9eddbf2d6aa035b"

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
