using System.Text.Json.Nodes;
using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.Xbox;
using XStream.Player;

/// <summary>The stream menu's Achievements panel: the reply parsed, the order, secrets, progress sums, and moving round it.</summary>
static class AchievementPanelTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }
    private static void False(bool c, string what) { if (c) throw new Exception("expected false: " + what); }

    // Written by hand in the shape of an achievements.xboxlive.com contract 2 reply (fields trimmed to the ones read,
    // plus a few the parser must ignore): two in progress (one not started, so no current at all), a plain locked one,
    // a locked secret, two unlocked (one secret), and one with two requirements (no single target to show).
    private const string Sample = """
        {"achievements":[
          {"id":"1","serviceConfigId":"00000000-0000-0000-0000-00007a1b2c3d","name":"Road Trip","titleAssociations":[{"name":"Forza Horizon 5","id":2030093255}],
           "progressState":"InProgress","progression":{"requirements":[{"id":"r1","current":"34","target":"50","operationType":"Sum","valueType":"Integer","ruleParticipationType":"Individual"}],"timeUnlocked":"0001-01-01T00:00:00.0000000Z"},
           "mediaAssets":[{"name":"road.png","type":"Icon","url":"http://images-eds.xboxlive.com/image?url=road"}],"platforms":["Durango","Scarlett"],
           "isSecret":false,"description":"You drove 50 roads.","lockedDescription":"Drive 50 different roads.","productId":"x","achievementType":"Persistent",
           "participationType":"Individual","timeWindow":null,"rewards":[{"name":null,"description":null,"value":"20","type":"Gamerscore","mediaAsset":null,"valueType":"Int"}],
           "estimatedTime":"00:00:00","deeplink":null,"isRevoked":false,"rarity":{"currentCategory":"Common","currentPercentage":41.2}},
          {"id":"2","name":"Speed Demon","titleAssociations":[{"name":"Forza Horizon 5","id":2030093255}],
           "progressState":"InProgress","progression":{"requirements":[{"id":"r2","current":"9","target":"10"}],"timeUnlocked":"0001-01-01T00:00:00.0000000Z"},
           "mediaAssets":[{"type":"Icon","url":"https://images-eds-ssl.xboxlive.com/image?url=speed"}],"isSecret":false,
           "description":"Won 10 races.","lockedDescription":"Win 10 races.","rewards":[{"value":"30","type":"Gamerscore","valueType":"Int"}]},
          {"id":"3","name":"Collector","titleAssociations":[{"name":"Forza Horizon 5","id":2030093255}],
           "progressState":"NotStarted","progression":{"requirements":[{"id":"r3","current":null,"target":"100"}],"timeUnlocked":"0001-01-01T00:00:00.0000000Z"},
           "mediaAssets":[],"isSecret":false,"description":"Owned 100 cars.","lockedDescription":"Own 100 cars.","rewards":[{"value":"50","type":"Gamerscore","valueType":"Int"}]},
          {"id":"4","name":"Photo Finish","progressState":"NotStarted","progression":{"requirements":[],"timeUnlocked":"0001-01-01T00:00:00.0000000Z"},
           "mediaAssets":[],"isSecret":false,"description":"Won by a nose.","lockedDescription":"Win a race by less than 0.1 seconds.","rewards":[{"value":"10","type":"Gamerscore","valueType":"Int"}]},
          {"id":"5","name":"The Big Reveal","progressState":"NotStarted","progression":{"requirements":[],"timeUnlocked":"0001-01-01T00:00:00.0000000Z"},
           "mediaAssets":[],"isSecret":true,"description":"Found the hidden barn.","lockedDescription":"","rewards":[{"value":"40","type":"Gamerscore","valueType":"Int"}]},
          {"id":"6","name":"Welcome to Mexico","progressState":"Achieved","progression":{"requirements":[],"timeUnlocked":"2026-11-20T18:02:11.1230000Z"},
           "mediaAssets":[],"isSecret":false,"description":"Finished the opening drive.","lockedDescription":"Finish the opening drive.","rewards":[{"value":"10","type":"Gamerscore","valueType":"Int"}]},
          {"id":"7","name":"Night Owl","progressState":"Achieved","progression":{"requirements":[],"timeUnlocked":"2026-11-27T23:40:00.0000000Z"},
           "mediaAssets":[],"isSecret":true,"description":"Raced at midnight.","lockedDescription":"","rewards":[{"value":"15","type":"Gamerscore","valueType":"Int"},{"value":"x","type":"Art"}]},
          {"id":"8","name":"All Rounder","progressState":"InProgress","progression":{"requirements":[{"current":"3","target":"5"},{"current":"1","target":"5"}],"timeUnlocked":"0001-01-01T00:00:00.0000000Z"},
           "mediaAssets":[],"isSecret":false,"description":"Did it all.","lockedDescription":"Win in every class.","rewards":[{"value":"25","type":"Gamerscore","valueType":"Int"}]}
        ],"pagingInfo":{"continuationToken":null,"totalRecords":8}}
        """;

    private static IReadOnlyList<Achievement> Parsed() => XboxSocial.ParseAchievements(JsonNode.Parse(Sample)!);

    private static GamepadState[] Pad(GamepadButtons b) => [new GamepadState(0, b, 0, 0, 0, 0, 0, 0)];

    private static StreamOverlay Menu()
    {
        var ov = new StreamOverlay("Xbox", new AppSettings(), false, consoleControl: true, together: TogetherMode.Host, achievements: true);
        ov.SetAchievements(new AchievementsPanel(AchievementsState.Ready, "2030093255", "Forza Horizon 5", Parsed()));
        return ov;
    }

    public static IEnumerable<(string, Action)> All =>
    [
        ("Achievements panel: the reply parsed, with progress, secrets and the game's name", () =>
        {
            var j = JsonNode.Parse(Sample)!;
            Eq("Forza Horizon 5", XboxSocial.ParseTitleName(j));
            var all = Parsed().ToDictionary(a => a.Id);
            Eq(8, all.Count);
            Eq((int?)34, all["1"].ProgressCurrent); Eq((int?)50, all["1"].ProgressTarget);
            Eq((int?)0, all["3"].ProgressCurrent); Eq((int?)100, all["3"].ProgressTarget); // not started: no current sent
            Eq((int?)null, all["8"].ProgressTarget); // two requirements: no single target
            Eq((int?)null, all["4"].ProgressTarget);
            Eq(20, all["1"].Gamerscore); Eq(15, all["7"].Gamerscore); // only gamerscore rewards count
            Eq("https://images-eds.xboxlive.com/image?url=road", all["1"].IconUrl); // http made https
            True(all["5"].IsSecret && !all["5"].Unlocked, "locked secret");
            Eq(new DateTimeOffset(2026, 11, 27, 23, 40, 0, TimeSpan.Zero), all["7"].UnlockedAt!.Value);
            Eq((string?)null, XboxSocial.ParseTitleName(JsonNode.Parse("""{"achievements":[]}""")!));
        }),
        ("Achievements panel: closest to unlocking first, then locked, then unlocked newest first", () =>
        {
            var sorted = AchievementList.Sort(Parsed()).Select(a => a.Id).ToArray();
            // 9/10 (90%) then 34/50 (68%); locked by smallest gamerscore: 10, 25, 40, 50 (0/100 isn't in progress);
            // unlocked: 27 Nov then 20 Nov.
            Eq("2,1,4,8,5,3,7,6", string.Join(",", sorted));
            Eq("2", AchievementList.NextUp(Parsed())!.Id);
            Eq("Next: Speed Demon · 9/10", AchievementList.NextText(AchievementList.NextUp(Parsed())!));
            Eq((Achievement?)null, AchievementList.NextUp(Parsed().Where(a => a.Id is "3" or "4" or "6")));
            var longName = new Achievement("9", new string('x', 40), "", "", 5, false, null, null, false, 1, 2);
            Eq("Next: " + new string('x', 31) + "… · 1/2", AchievementList.NextText(longName));
        }),
        ("Achievements panel: secret descriptions hidden until unlocked", () =>
        {
            var all = Parsed().ToDictionary(a => a.Id);
            Eq("Secret achievement", AchievementList.Description(all["5"]));
            Eq("Raced at midnight.", AchievementList.Description(all["7"])); // unlocked: shown
            Eq("Drive 50 different roads.", AchievementList.Description(all["1"])); // locked: what to do
            Eq("Finished the opening drive.", AchievementList.Description(all["6"])); // unlocked: what was done
        }),
        ("Achievements panel: gamerscore, percent complete and progress", () =>
        {
            var list = Parsed();
            var s = AchievementList.Summary(list);
            Eq(25, s.Earned); Eq(200, s.Total); Eq(2, s.Unlocked); Eq(8, s.Count); Eq(25, s.Percent);
            // Rounded down: 2 of 3 is 66%, and only every one unlocked is 100%.
            var three = list.Where(a => a.Id is "6" or "7" or "4").ToList();
            Eq(66, AchievementList.Summary(three).Percent);
            Eq(0, AchievementList.Summary([]).Percent);
            var all = list.ToDictionary(a => a.Id);
            Eq(0.68, AchievementList.Fraction(all["1"]));
            Eq(1.0, AchievementList.Fraction(all["6"]));
            Eq(0.0, AchievementList.Fraction(all["4"]));
            True(AchievementList.InProgress(all["1"]), "34/50 in progress");
            False(AchievementList.InProgress(all["3"]), "0/100 not started");
            Eq("34 / 50", AchievementList.Status(all["1"], new DateTime(2026, 11, 28)));
            Eq("0 / 100", AchievementList.Status(all["3"], new DateTime(2026, 11, 28)));
            Eq("Locked", AchievementList.Status(all["4"], new DateTime(2026, 11, 28)));
            var at = all["6"].UnlockedAt!.Value.ToLocalTime().Date;
            Eq("Unlocked today", AchievementList.Status(all["6"], at.AddHours(12)));
            Eq("Unlocked yesterday", AchievementList.Status(all["6"], at.AddDays(1)));
            Eq("Unlocked " + at.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture), AchievementList.Status(all["6"], at.AddDays(30)));
        }),
        ("Achievements panel: opened from the Game tab, D-pad scrolls, A hides unlocked, B goes back", () =>
        {
            var ov = Menu();
            int opened = 0; ov.AchievementsOpened += () => opened++;
            void Press(GamepadButtons b) { ov.OnPad(Pad(b)); ov.OnPad(Pad(GamepadButtons.None)); }
            ov.OnKey(27);
            Press(GamepadButtons.DPadDown); Press(GamepadButtons.DPadDown); Press(GamepadButtons.DPadDown);
            Eq("Achievements", ov.MenuSelection); // Resume, Xbox button, Play together, Achievements
            Eq("Next: Speed Demon · 9/10", ov.NextAchievement);
            Press(GamepadButtons.A);
            True(ov.AchievementsOpen, "open"); Eq(1, opened);
            Eq("Speed Demon", ov.AchievementSelection); // starts on the first row
            Press(GamepadButtons.DPadUp); Eq("Hide unlocked", ov.AchievementSelection); // up from the top: the switch
            Press(GamepadButtons.DPadUp); Eq("Hide unlocked", ov.AchievementSelection); // stops there
            for (int i = 0; i < 7; i++) Press(GamepadButtons.DPadDown);
            Eq("Night Owl", ov.AchievementSelection); Eq(1, ov.AchievementScroll); // 7th row: scrolled one along (6 shown)
            for (int i = 0; i < 5; i++) Press(GamepadButtons.DPadDown);
            Eq("Welcome to Mexico", ov.AchievementSelection); Eq(2, ov.AchievementScroll); // stops at the last
            Press(GamepadButtons.LeftShoulder); Eq("Road Trip", ov.AchievementSelection); Eq(0, ov.AchievementScroll); // a page up
            Eq("Game", ov.MenuTab); // LB pages the list, not the menu's tabs
            Press(GamepadButtons.RightShoulder); Eq("Welcome to Mexico", ov.AchievementSelection);
            Press(GamepadButtons.DPadLeft); Press(GamepadButtons.A); Eq(8, ov.AchievementRows.Count); // A on a row does nothing
            // The switch: hide the unlocked ones.
            for (int i = 0; i < 10; i++) Press(GamepadButtons.DPadUp);
            Press(GamepadButtons.A);
            Eq(6, ov.AchievementRows.Count); Eq("Show unlocked", ov.AchievementSelection);
            False(ov.AchievementRows.Contains("Night Owl"), "unlocked hidden");
            Press(GamepadButtons.A); Eq(8, ov.AchievementRows.Count);
            // B: back to the menu, still on Achievements; B again: back to the game.
            Press(GamepadButtons.B);
            False(ov.AchievementsOpen, "closed"); True(ov.MenuOpen, "menu still open"); Eq("Achievements", ov.MenuSelection);
            Press(GamepadButtons.B); False(ov.MenuOpen, "B again closes the menu");
        }),
        ("Achievements panel: keys, loading, and a new list while it's open", () =>
        {
            var ov = new StreamOverlay("Xbox", new AppSettings(), false, achievements: true);
            ov.OnKey(27); ov.OnKey(0x40000051); ov.OnKey(0x40000051);
            Eq("Achievements", ov.MenuSelection); // cloud: Resume, Xbox button, Achievements
            Eq((string?)null, ov.NextAchievement);
            ov.OnKey(13);
            True(ov.AchievementsOpen, "Enter opens it");
            Eq(AchievementsState.Loading, ov.Achievements!.State); // nothing loaded yet
            Eq("Hide unlocked", ov.AchievementSelection); // no rows: the switch
            ov.SetAchievements(new AchievementsPanel(AchievementsState.Ready, "2030093255", "Forza Horizon 5", Parsed()));
            Eq(8, ov.AchievementRows.Count);
            Eq("Speed Demon", ov.AchievementSelection); // a list for a new game: its first row
            ov.OnKey(0x40000051); ov.OnKey(0x40000051); Eq("Photo Finish", ov.AchievementSelection);
            // A refresh of the same game keeps the place.
            ov.SetAchievements(new AchievementsPanel(AchievementsState.Ready, "2030093255", "Forza Horizon 5", Parsed()));
            Eq("Photo Finish", ov.AchievementSelection);
            // Another game starts back at the top.
            ov.SetAchievements(new AchievementsPanel(AchievementsState.Ready, "1", "Other", Parsed().Where(a => a.Id is "6" or "7").ToList()));
            Eq("Night Owl", ov.AchievementSelection);
            ov.OnKey('e'); Eq("Game", ov.MenuTab); // E pages, the tab stays
            ov.OnKey(27); False(ov.MenuOpen, "Esc closes the whole menu");
            // Without a source the Game tab has no Achievements row.
            var plain = new StreamOverlay("Xbox", new AppSettings(), false);
            plain.OnKey(27); plain.OnKey(0x40000051); plain.OnKey(0x40000051);
            True(plain.MenuSelection != "Achievements", "no row without achievements");
        }),
    ];
}
