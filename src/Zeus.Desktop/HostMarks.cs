using Zeus.Core;

namespace Zeus.Desktop;

/// <summary>
/// The host's spot markers: a green corner-bracket frame with "P1" / "P2" in the middle, one 32x32 tile cell
/// each, drawn into game/zeus_marks.rttex; the marker items in the cached items.dat point at it
/// (<see cref="ItemsPatch"/>). Only this computer has them; other players never see the markers.
/// </summary>
internal static class HostMarks
{
    private const int Cell = 32;

    public static void Install()
    {
        try
        {
            string cache = Path.GetDirectoryName(ItemDatabase.DefaultPath)!;
            string game = Path.GetDirectoryName(cache)!;
            if (!File.Exists(Path.Combine(game, "Growtopia.exe"))) return;
            string target = Path.Combine(game, "game", ItemsPatch.Texture);
            using var sheet = Draw();
            byte[] texture = GameBanner.Encode(sheet);
            if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(texture))
            {
                File.WriteAllBytes(target + ".tmp", texture);
                File.Move(target + ".tmp", target, true);
            }
            RelayEngine.ItemsMarkers = ItemsPatch.Install(ItemDatabase.DefaultPath);
            if (RelayEngine.ItemsMarkers is { } m)
                Note($"Host işaretleri hazır: eşya {m.Markers[0]} ve {m.Markers[1]} (items.dat {m.OriginalHash:X8} -> {m.PatchedHash:X8}).");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            RelayEngine.ItemsMarkers = null;
            Note("Host işaretleri hazırlanamadı: " + error.Message);
        }
    }

    private static void Note(string message)
    {
        try { if (Telemetry.LogFilePath is { } log) File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [TANI] {message}{Environment.NewLine}"); } catch (IOException) { }
    }

    // The marker as pixel art (design worked out with ChatGPT): rounded corner brackets with a light inner
    // edge, a see-through green wash fading downwards, and hand-drawn 9 px letters with a 1 px outline.
    // No shadows, no antialiasing; the game shows it about three times larger, pixel by pixel.
    private static readonly Dictionary<char, Color> Palette = new()
    {
        ['.'] = Color.FromArgb(0, 0, 0, 0),
        ['G'] = Color.FromArgb(240, 73, 232, 140),   // bracket
        ['H'] = Color.FromArgb(210, 181, 255, 209),  // bracket inner edge
        ['A'] = Color.FromArgb(95, 130, 245, 174),   // wash, top
        ['B'] = Color.FromArgb(75, 130, 245, 174),   // wash, middle
        ['C'] = Color.FromArgb(58, 130, 245, 174),   // wash, bottom
        ['T'] = Color.FromArgb(255, 234, 255, 239),  // letters
        ['O'] = Color.FromArgb(235, 23, 94, 58),     // letter outline
    };

    private static readonly string[] P1 =
    [
        "................................",
        "...GGGGGGG............GGGGGGG...",
        "..GHHHHHAAAAAAAAAAAAAAAAHHHHHG..",
        ".GHHAAAAAAAAAAAAAAAAAAAAAAAAHHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GAAAAAAAAAAAAAAAAAAAAAAAAAAAAG.",
        ".GAAAAAAAAAAAAAAAAAAAAAAAAAAAAG.",
        "..BBBBBBBBOOOOBBBBBOBBBBBBBBBB..",
        "..BBBBBBBOTTTTOBBBOTOBBBBBBBBB..",
        "..BBBBBBBOTTOOTOBOTTOBBBBBBBBB..",
        "..BBBBBBBOTTOOTOBBOTOBBBBBBBBB..",
        "..BBBBBBBOTTTTOBBBOTOBBBBBBBBB..",
        "..BBBBBBBOTTOOBBBBOTOBBBBBBBBB..",
        "..BBBBBBBOTTOBBBBBOTOBBBBBBBBB..",
        "..BBBBBBBOTTOBBBBBOTOBBBBBBBBB..",
        "..BBBBBBBOTTOBBBBOOTOOBBBBBBBB..",
        "..BBBBBBBOTTOBBBOTTTTTOBBBBBBB..",
        "..BBBBBBBBOOBBBBBOOOOOBBBBBBBB..",
        "..BBBBBBBBBBBBBBBBBBBBBBBBBBBB..",
        ".GCCCCCCCCCCCCCCCCCCCCCCCCCCCCG.",
        ".GCCCCCCCCCCCCCCCCCCCCCCCCCCCCG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHHCCCCCCCCCCCCCCCCCCCCCCCCHHG.",
        "..GHHHHHCCCCCCCCCCCCCCCCHHHHHG..",
        "...GGGGGGG............GGGGGGG...",
        "................................",
    ];

    private static readonly string[] P2 =
    [
        "................................",
        "...GGGGGGG............GGGGGGG...",
        "..GHHHHHAAAAAAAAAAAAAAAAHHHHHG..",
        ".GHHAAAAAAAAAAAAAAAAAAAAAAAAHHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GHAAAAAAAAAAAAAAAAAAAAAAAAAAHG.",
        ".GAAAAAAAAAAAAAAAAAAAAAAAAAAAAG.",
        ".GAAAAAAAAAAAAAAAAAAAAAAAAAAAAG.",
        "..BBBBBBBBOOOOBBBBOOOBBBBBBBBB..",
        "..BBBBBBBOTTTTOBBOTTTOBBBBBBBB..",
        "..BBBBBBBOTTOOTOOTTOOTOBBBBBBB..",
        "..BBBBBBBOTTOOTOBOOBOTOBBBBBBB..",
        "..BBBBBBBOTTTTOBBBBBOTOBBBBBBB..",
        "..BBBBBBBOTTOOBBBBBOTOBBBBBBBB..",
        "..BBBBBBBOTTOBBBBBOTOBBBBBBBBB..",
        "..BBBBBBBOTTOBBBBOTOBBBBBBBBBB..",
        "..BBBBBBBOTTOBBBOTOOOOBBBBBBBB..",
        "..BBBBBBBOTTOBBBOTTTTTOBBBBBBB..",
        "..BBBBBBBBOOBBBBBOOOOOBBBBBBBB..",
        "..BBBBBBBBBBBBBBBBBBBBBBBBBBBB..",
        ".GCCCCCCCCCCCCCCCCCCCCCCCCCCCCG.",
        ".GCCCCCCCCCCCCCCCCCCCCCCCCCCCCG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHCCCCCCCCCCCCCCCCCCCCCCCCCCHG.",
        ".GHHCCCCCCCCCCCCCCCCCCCCCCCCHHG.",
        "..GHHHHHCCCCCCCCCCCCCCCCHHHHHG..",
        "...GGGGGGG............GGGGGGG...",
        "................................",
    ];

    internal static Bitmap Draw()
    {
        var sheet = new Bitmap(Cell * 2, Cell, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        string[][] maps = [P1, P2];
        for (int k = 0; k < maps.Length; k++)
            for (int y = 0; y < Cell; y++)
                for (int x = 0; x < Cell; x++)
                    sheet.SetPixel(k * Cell + x, y, Palette[maps[k][y][x]]);
        return sheet;
    }
}
