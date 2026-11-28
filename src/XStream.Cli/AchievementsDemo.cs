using SkiaSharp;
using XStream.Core.Xbox;
using XStream.Player;

/// <summary>
/// Made-up achievements for the overlay demo (`video-test --overlay achievements`): a game part way through, with
/// progress, a secret or two, and icons drawn here instead of fetched.
/// </summary>
static class AchievementsDemo
{
    public static AchievementsPanel Panel()
    {
        var now = DateTimeOffset.UtcNow;
        Achievement A(string id, string name, string done, string todo, int g, DateTimeOffset? at = null, int? cur = null, int? target = null, bool secret = false) =>
            new(id, name, done, todo, g, at is not null, at, "demo:" + id, secret, at is null ? cur : null, at is null ? target : null);
        IReadOnlyList<Achievement> list =
        [
            A("1", "Road Trip", "You drove 50 different roads.", "Drive 50 different roads.", 20, cur: 34, target: 50),
            A("2", "Speed Demon", "Won 10 road races.", "Win 10 road races.", 30, cur: 9, target: 10),
            A("3", "Collector", "Owned 100 cars.", "Own 100 cars.", 50, cur: 41, target: 100),
            A("4", "Photo Finish", "Won by a nose.", "Win a race by less than 0.1 seconds.", 10),
            A("5", "The Big Reveal", "Found the hidden barn.", "", 40, secret: true),
            A("6", "Sightseer", "Found every landmark.", "Discover all 30 landmarks.", 25, cur: 0, target: 30),
            A("7", "Night Owl", "Raced at midnight.", "", 15, at: now.AddMinutes(-12), secret: true),
            A("8", "Welcome to Mexico", "Finished the opening drive.", "Finish the opening drive.", 10, at: now.AddDays(-8)),
            A("9", "First Win", "Won your first race.", "Win a race.", 10, at: now.AddDays(-8).AddMinutes(30)),
            A("10", "Paint Job", "Made your own livery.", "Make a livery.", 15, at: now.AddDays(-5)),
            A("11", "Skill Chain", "Chained 10 skills.", "Chain 10 skills.", 20, at: now.AddDays(-2)),
            A("12", "Convoy", "Drove with friends.", "Drive in a convoy.", 10, at: now.AddDays(-1)),
        ];
        return new AchievementsPanel(AchievementsState.Ready, "2030093255", "Forza Horizon 5", list);
    }

    private static readonly SKColor[] Tones =
    [
        new(0xE0, 0x5A, 0x3B), new(0x3B, 0x8E, 0xE0), new(0x9B, 0x59, 0xD0), new(0x2E, 0xB8, 0x7A), new(0xE0, 0xA8, 0x2E), new(0x3B, 0xC4, 0xC9),
    ];

    /// <summary>A stand-in icon: a gradient square with a ring, in a colour picked from the id.</summary>
    public static Task<byte[]?> Icon(string url)
    {
        int n = int.TryParse(url.Split(':').Last(), out var i) ? i : 0;
        var tone = Tones[n % Tones.Length];
        using var surface = SKSurface.Create(new SKImageInfo(64, 64));
        var c = surface.Canvas;
        using (var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(64, 64),
                   [tone, new SKColor((byte)(tone.Red / 3), (byte)(tone.Green / 3), (byte)(tone.Blue / 3))], SKShaderTileMode.Clamp))
        using (var bg = new SKPaint { Shader = shader })
            c.DrawRect(0, 0, 64, 64, bg);
        using (var ring = new SKPaint { Color = SKColors.White.WithAlpha(0xD0), IsStroke = true, StrokeWidth = 4, IsAntialias = true })
        {
            c.DrawCircle(32, 27, 13, ring);
            c.DrawLine(32, 40, 32, 48, ring);
            c.DrawLine(23, 50, 41, 50, ring);
        }
        using var img = surface.Snapshot();
        using var png = img.Encode(SKEncodedImageFormat.Png, 100);
        return Task.FromResult<byte[]?>(png.ToArray());
    }
}
