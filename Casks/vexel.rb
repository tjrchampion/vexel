cask "vexel" do
  version "0.15.0"
  sha256 "be7aa453048a89361154277570f8d0fd2289eeed176ab38d8fe0bf78ce8d8793"

  url "https://github.com/tjrchampion/vexel/releases/download/v#{version}/Vexel.dmg"
  name "Vexel"
  desc "Game launcher for installed, console, cloud and PC games"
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
