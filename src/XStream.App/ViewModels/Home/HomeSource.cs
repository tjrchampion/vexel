namespace XStream.App.ViewModels.Home;

/// <summary>Where a game on the Home page plays from: installed on this computer, or streamed from a device or the cloud.</summary>
/// <remarks>Owned: yours in a store on this computer, but not installed (the Library and search only).</remarks>
public enum GameSourceKind { Local, Xbox, XboxCloud, Pc, PlayStation, Owned }

/// <summary>
/// One game on the Home page, whichever device it comes from. Home shows every source's games together,
/// artwork first: most recently played first, with a badge for the source and the device name.
/// </summary>
/// <param name="Key">Unique across all sources and stable between launches, e.g. "xbox:F4000…:9NBLGGH…", "cloud:fortnite",
/// "pc:&lt;host id&gt;:&lt;app id&gt;", "ps:&lt;console id&gt;", "local:steam:2332260".</param>
/// <param name="Title">The game's name ("Desktop" for a PC's desktop, "PS5 Home" for a console with no known game).</param>
/// <param name="DeviceName">The device it plays on ("Living Room", "Gaming PC", "PS5"; "Cloud" for cloud games).</param>
/// <param name="LastPlayed">When it was last played through any app, if known (sorts the "Jump back in" row).</param>
/// <param name="ArtPath">Local path to box art (portrait or square), already downloaded to a cache; null shows a placeholder.</param>
/// <param name="HeroPath">Local path to wide art for the big banner, if there is any (else the box art is used).</param>
/// <param name="Ready">It can start now: the device is paired or registered, and on or wakeable.</param>
/// <param name="Status">One short line under the title when not ready, e.g. "PC offline", "Pair this PC first".</param>
/// <param name="Play">Starts the stream (waking the device or launching the game as needed).</param>
/// <param name="Row">The row it goes in, if not its device's ("New in Xbox Cloud Gaming").</param>
/// <param name="Preview">A game from the public catalogue, shown before an Xbox account is connected: never in "Jump back
/// in", and playing it asks you to sign in.</param>
/// <param name="Detail">The line under the title when it's ready, in place of the device name ("Steam · 12 h played").</param>
/// <param name="FindArt">Fetches its art when its tile is first shown (the cloud catalogue: hundreds of games).</param>
/// <param name="App">An app rather than a game (Discord, Spotify): in its own row, never in "Jump back in" or the banner.</param>
public sealed record HomeGame(
    string Key,
    string Title,
    GameSourceKind Source,
    string DeviceName,
    DateTimeOffset? LastPlayed,
    string? ArtPath,
    string? HeroPath,
    bool Ready,
    string? Status,
    Func<Task> Play,
    string? Row = null,
    bool Preview = false,
    string? Detail = null,
    bool App = false,
    Func<Task<(string? Art, string? Hero)>>? FindArt = null);

/// <summary>A source of games for the Home page (this computer, Xbox consoles, Xbox Cloud, PCs, PlayStations).</summary>
public interface IHomeSource
{
    /// <summary>Which source this is.</summary>
    GameSourceKind Kind { get; }

    /// <summary>The games right now. Raised <see cref="Changed"/> on the UI thread when this list changes.</summary>
    IReadOnlyList<HomeGame> Games { get; }

    event Action? Changed;
}

/// <summary>A source whose games you can take off Home yourself (installed games and added apps).</summary>
public interface IRemovableHomeSource : IHomeSource
{
    bool CanRemove(HomeGame game);
    void Remove(HomeGame game);
}
