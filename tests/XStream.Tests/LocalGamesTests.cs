using XStream.Core.Local;

/// <summary>
/// Installed games on Home: Steam's text VDF, libraries, manifests, playtime and art; Epic's manifests; Heroic's
/// library files; Linux desktop entries. Everything runs on folders made in the temp folder, never the computer's own.
/// </summary>
static class LocalGamesTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "vexel-local-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Manifest(string id, string name, int flags = 4, long lastPlayed = 0) => $$"""
        "AppState"
        {
        	"appid"		"{{id}}"
        	"name"		"{{name}}"
        	"StateFlags"		"{{flags}}"
        	"LastPlayed"		"{{lastPlayed}}"
        	"InstalledDepots"
        	{
        		"1" { "manifest" "2" }
        	}
        }
        """;

    private static LocalPaths Only(IReadOnlyList<string>? steam = null, IReadOnlyList<string>? epic = null, IReadOnlyList<string>? heroic = null,
        IReadOnlyList<string>? desktop = null) =>
        new(steam ?? [], epic ?? [], heroic ?? [], desktop ?? [], Gog: false, MacApps: false, Path.Combine(Path.GetTempPath(), "vexel-local-art"));

    public static IEnumerable<(string, Action)> All =>
    [
        ("Text VDF: nested blocks, escapes, comments, any-case keys, last value wins", () =>
        {
            var v = TextVdf.Parse("""
                // a comment
                "Root"
                {
                	"Path"		"D:\\Games\\Steam \"Library\""
                	"Key"	"first"
                	"KEY"	"second"
                	"child" { "n" "5" }
                	bare unquoted
                }
                """);
            var root = v.Child("root")!;
            Eq("D:\\Games\\Steam \"Library\"", root["path"]);
            Eq("second", root["key"]);
            Eq(5L, root.Path("child")!.Long("n"));
            Eq("unquoted", root["bare"]);
            Eq<string?>(null, TextVdf.Parse("\"a\" { \"b\" \"c\"").Child("a")!["missing"]); // cut off: what was read stays
        }),
        ("Steam: games in every library folder, tools and half-installed apps skipped, playtime from localconfig, art found", () =>
        {
            var root = TempDir();
            var other = TempDir();
            Write(Path.Combine(root, "steamapps", "libraryfolders.vdf"), $$"""
                "libraryfolders"
                {
                	"0" { "path" "{{root.Replace("\\", "\\\\")}}" }
                	"1" { "path" "{{other.Replace("\\", "\\\\")}}" }
                }
                """);
            Write(Path.Combine(root, "steamapps", "appmanifest_100.acf"), Manifest("100", "Feed the Deep", lastPlayed: 1_700_000_000));
            Write(Path.Combine(root, "steamapps", "appmanifest_228980.acf"), Manifest("228980", "Steamworks Common Redistributables"));
            Write(Path.Combine(root, "steamapps", "appmanifest_300.acf"), Manifest("300", "Proton 9.0"));
            Write(Path.Combine(root, "steamapps", "appmanifest_400.acf"), Manifest("400", "Still Downloading", flags: 1026));
            Write(Path.Combine(other, "steamapps", "appmanifest_200.acf"), Manifest("200", "Second Drive Game", flags: 6));
            Write(Path.Combine(root, "userdata", "123", "config", "localconfig.vdf"), """
                "UserLocalConfigStore" { "Software" { "Valve" { "Steam" { "apps" {
                	"100" { "LastPlayed" "1700000500" "Playtime" "125" }
                } } } } }
                """);
            Write(Path.Combine(root, "appcache", "librarycache", "100", "library_600x900.jpg"), "x");
            Write(Path.Combine(root, "appcache", "librarycache", "100", "abc", "library_hero.jpg"), "x");
            Write(Path.Combine(root, "appcache", "librarycache", "200_library_600x900.jpg"), "x");

            var games = InstalledGames.Scan(Only(steam: [root]));
            Eq(2, games.Count);
            var a = games.Single(g => g.Id == "steam:100");
            Eq("Feed the Deep", a.Title);
            Eq("steam://rungameid/100", a.Launch.Url);
            Eq(TimeSpan.FromMinutes(125), a.Playtime);
            Eq(DateTimeOffset.FromUnixTimeSeconds(1_700_000_500), a.LastPlayed);
            True(a.ArtPath!.EndsWith("library_600x900.jpg"), "portrait art");
            True(a.HeroPath!.EndsWith("library_hero.jpg"), "hero art a folder deeper");
            var b = games.Single(g => g.Id == "steam:200");
            True(b.ArtPath!.EndsWith("200_library_600x900.jpg"), "old flat art layout");
            Eq<TimeSpan?>(null, b.Playtime);
        }),
        ("Epic: games from manifests, add-ons and incomplete installs skipped, launched through the launcher", () =>
        {
            var dir = TempDir();
            Write(Path.Combine(dir, "a.item"), """{"AppName":"Fortnite","DisplayName":"Fortnite","CatalogNamespace":"fn","CatalogItemId":"4fe7","AppCategories":["public","games","applications"],"bIsIncompleteInstall":false}""");
            Write(Path.Combine(dir, "b.item"), """{"AppName":"DlcX","DisplayName":"Some DLC","MainGameAppName":"Fortnite","AppCategories":["addons"]}""");
            Write(Path.Combine(dir, "c.item"), """{"AppName":"Half","DisplayName":"Half Done","bIsIncompleteInstall":true}""");
            Write(Path.Combine(dir, "d.item"), "not json");
            var games = InstalledGames.Scan(Only(epic: [dir]));
            Eq(1, games.Count);
            Eq("epic:Fortnite", games[0].Id);
            Eq("com.epicgames.launcher://apps/fn%3A4fe7%3AFortnite?action=launch&silent=true", games[0].Launch.Url);
        }),
        ("Heroic: installed games from its library caches and Legendary's list, once each, DLC skipped", () =>
        {
            var dir = TempDir();
            Write(Path.Combine(dir, "store_cache", "gog_library.json"), """
                {"games":[{"app_name":"1456460669","title":"Baldur's Gate 3","is_installed":true,"runner":"gog"},
                          {"app_name":"999","title":"Not Installed","is_installed":false}]}
                """);
            Write(Path.Combine(dir, "store_cache", "legendary_library.json"), """
                {"library":[{"app_name":"Sugar","title":"Hades","is_installed":true},
                            {"app_name":"Dlc1","title":"Hades DLC","is_installed":true,"install":{"is_dlc":true}}]}
                """);
            Write(Path.Combine(dir, "legendaryConfig", "legendary", "installed.json"), """
                {"Sugar":{"title":"Hades","is_dlc":false},"Fresh":{"title":"Just Installed","is_dlc":false},"D":{"title":"A DLC","is_dlc":true}}
                """);
            var games = InstalledGames.Scan(Only(heroic: [dir]));
            Eq("Baldur's Gate 3,Hades,Just Installed", string.Join(",", games.Select(g => g.Title)));
            Eq("heroic://launch?appName=1456460669&runner=gog", games.Single(g => g.Title == "Baldur's Gate 3").Launch.Url);
            Eq("heroic://launch?appName=Sugar&runner=legendary", games.Single(g => g.Title == "Hades").Launch.Url);
        }),
        ("Linux desktop entries: Game category only, stores and their shortcuts skipped, field codes removed", () =>
        {
            var dir = TempDir();
            Write(Path.Combine(dir, "mines.desktop"), "[Desktop Entry]\nType=Application\nName=Mines\nName[fr]=Démineur\nExec=gnome-mines %U --x=100%%\nCategories=GNOME;Game;LogicGame;\n");
            Write(Path.Combine(dir, "editor.desktop"), "[Desktop Entry]\nType=Application\nName=Editor\nExec=edit %f\nCategories=Utility;\n");
            Write(Path.Combine(dir, "hidden.desktop"), "[Desktop Entry]\nType=Application\nName=Hidden\nExec=x\nCategories=Game;\nNoDisplay=true\n");
            Write(Path.Combine(dir, "steamgame.desktop"), "[Desktop Entry]\nType=Application\nName=Feed the Deep\nExec=steam steam://rungameid/100\nCategories=Game;\n");
            Write(Path.Combine(dir, "steam.desktop"), "[Desktop Entry]\nType=Application\nName=Steam\nExec=steam %U\nCategories=Network;Game;\n");
            Write(Path.Combine(dir, "net.lutris.celeste-3.desktop"), "[Desktop Entry]\nType=Application\nName=Celeste\nExec=env LUTRIS_SKIP_INIT=1 lutris lutris:rungameid/3\nCategories=Game\nIcon=lutris_celeste\n");
            var games = InstalledGames.Scan(Only(desktop: [dir]));
            Eq("Celeste,Mines", string.Join(",", games.Select(g => g.Title)));
            var mines = games.Single(g => g.Title == "Mines");
            Eq("/bin/sh", mines.Launch.File);
            Eq("gnome-mines --x=100%", mines.Launch.Args![1]);
        }),
        ("The same game from two stores is listed once, from the first store", () =>
        {
            var steam = new InstalledGame("steam:1", "Hades", LocalStore.Steam, LocalLaunch.Link("steam://rungameid/1"));
            var heroic = new InstalledGame("heroic:legendary:Sugar", "HADES", LocalStore.Heroic, LocalLaunch.Link("heroic://x"));
            var other = new InstalledGame("epic:x", "Hades II", LocalStore.Epic, LocalLaunch.Link("e://x"));
            var list = InstalledGames.Dedupe([steam, heroic, other, steam]);
            Eq("steam:1,epic:x", string.Join(",", list.Select(g => g.Id)));
        }),
        ("Home apps: added apps and hidden games are kept between launches; removing an added app forgets it, a found game hides", () =>
        {
            var file = Path.Combine(TempDir(), "home-apps.json");
            var apps = new HomeApps(file);
            var discord = new InstalledGame("added:/Applications/Discord.app", "Discord", LocalStore.App,
                new LocalLaunch(File: "/usr/bin/open", Args: ["/Applications/Discord.app"]), "/tmp/icon.png");
            apps.Add(discord);
            apps.Add(discord); // twice: once
            apps.Remove("steam:100");
            var again = new HomeApps(file);
            Eq(1, again.Added.Count);
            Eq("Discord", again.Added[0].Title);
            Eq("/Applications/Discord.app", again.Added[0].Launch.Args![0]);
            Eq("/tmp/icon.png", again.Added[0].ArtPath);
            True(again.Hidden.Contains("steam:100"), "found game hidden");
            again.Remove(discord.Id);
            again.Unhide("steam:100");
            var last = new HomeApps(file);
            Eq(0, last.Added.Count);
            Eq(0, last.Hidden.Count);
            File.WriteAllText(file, "{ broken");
            Eq(0, new HomeApps(file).Added.Count); // a damaged file starts again
        }),
        ("Add an app by hand: a program becomes an app that runs it; a Linux .desktop file of any kind is read", () =>
        {
            var dir = TempDir();
            var prog = Path.Combine(dir, "My Tool");
            File.WriteAllText(prog, "#!/bin/sh\n");
            var desk = Path.Combine(dir, "chat.desktop");
            File.WriteAllText(desk, "[Desktop Entry]\nType=Application\nName=Chat\nExec=chat-app %U\nCategories=Network;InstantMessaging;\n");
            Eq<InstalledGame?>(null, AppCatalog.FromPath(Path.Combine(dir, "missing")));
            if (OperatingSystem.IsWindows()) return; // there a program must be an .exe or shortcut
            var tool = AppCatalog.FromPath(prog)!;
            Eq("My Tool", tool.Title);
            Eq(prog, tool.Launch.File);
            Eq("added:" + prog, tool.Id);
            var chat = AppCatalog.FromPath(desk)!;
            Eq("Chat", chat.Title);
            Eq("chat-app", chat.Launch.Args![1]);
            Eq("added:" + desk, chat.Id);
            Eq<InstalledGame?>(null, LinuxDesktopEntries.Parse(desk, File.ReadAllText(desk))); // not a game
        }),
        ("GOG launch parameters split like a Windows command line", () =>
        {
            Eq("-a|b c|", string.Join("|", GogLibrary.SplitArgs("-a \"b c\" \"\"")));
        }),
    ];
}
