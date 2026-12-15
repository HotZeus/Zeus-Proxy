using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Zeus.Core;

/// <summary>A roulette result read from a server message.</summary>
/// <param name="Real">True when the server scheduled it with a delay (a genuine spin);
/// player-typed imitations arrive without one.</param>
public sealed record RouletteSpin(string Function, string Name, int Number, char Color, bool Real, int NetId, int Delay);

public static partial class GameFeatures
{
    // GameUpdatePacket fields, offset from the start of the ENet payload (4-byte message type first).
    private const int NetIdOffset = 8;
    // int_data: for call-function packets, the delay in ms before the client shows the message.
    private const int DelayOffset = 24;

    [GeneratedRegex(@"`.")] private static partial Regex ColorCodes();
    [GeneratedRegex(@"^\s*\[?\s*(?<name>.+?) spun the wheel and got (?:`(?<color>[0-9a-zA-Z]))?(?<number>\d{1,2})(?!\d)")]
    private static partial Regex SpinText();
    [GeneratedRegex(@"(?m)^mstate\|[^\n]*")] private static partial Regex ModState();
    [GeneratedRegex(@"(?m)^name\|[^\n]*")] private static partial Regex NameLine();

    /// <summary>Text without the game's colour codes, for the desktop console.</summary>
    public static string Plain(string text) => ColorCodes().Replace(text, "").Trim();

    [GeneratedRegex(@"^Collected (?<count>\d+) (?<item>[^.\n]+?)\s*\.")] private static partial Regex CollectedText();
    /// <summary>"Collected `w5 Dirt``." -> (5, "Dirt").</summary>
    public static (int Count, string Item)? ReadCollected(string message)
    {
        var match = CollectedText().Match(Plain(message));
        return match.Success && int.TryParse(match.Groups["count"].Value, out int count) ? (count, match.Groups["item"].Value.Trim()) : null;
    }

    [GeneratedRegex(@"^CP:[^\n]*?_CT:\[(?<channel>[^\]]*)\]_\s*(?<rest>.*)$", RegexOptions.Singleline)] private static partial Regex ChatText();
    [GeneratedRegex(@"^<(?<name>[^>]+)>\s*(?<message>.*)$", RegexOptions.Singleline)] private static partial Regex ChatSpeaker();
    /// <summary>
    /// A chat line from OnConsoleMessage, for the desktop console: "Ahmet: selam" for world chat,
    /// "[SB] Ahmet: ..." for other channels, the plain text for whispers. Null for anything else.
    /// </summary>
    public static string? ReadChat(string message)
    {
        var match = ChatText().Match(message.Trim());
        if (!match.Success) return null;
        string channel = match.Groups["channel"].Value, rest = Plain(match.Groups["rest"].Value);
        if (rest.Length == 0) return null;
        var speaker = ChatSpeaker().Match(rest);
        string line = speaker.Success ? $"{speaker.Groups["name"].Value.Trim()}: {speaker.Groups["message"].Value.Trim()}" : rest;
        return channel == "W" ? line : $"[{channel}] {line}";
    }

    public static int Delay(ReadOnlySpan<byte> packet) =>
        packet.Length >= 60 ? BinaryPrimitives.ReadInt32LittleEndian(packet[DelayOffset..]) : 0;
    public static int PacketNetId(ReadOnlySpan<byte> packet) =>
        packet.Length >= 60 ? BinaryPrimitives.ReadInt32LittleEndian(packet[NetIdOffset..]) : 0;

    public static byte[] WithoutDelay(byte[] packet)
    {
        if (packet.Length < 60 || Delay(packet) == 0) return packet;
        byte[] copy = (byte[])packet.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(DelayOffset), 0);
        return copy;
    }

    /// <summary>
    /// A small text line in a dialog (already game text). Plain add_smalltext and size:small come out as large
    /// as a checkbox label in game; size:tiny is the small explanation size other proxies show.
    /// </summary>
    public static string SmallText(string gameText) => $"add_custom_textbox|{gameText}|size:tiny|";

    /// <summary>The grey explanation line under a checkbox.</summary>
    public static string DialogHint(string gameText) => SmallText("`7" + gameText);

    /// <summary>
    /// The game font only has ASCII glyphs; Turkish letters render as stray icons
    /// (ı showed up as a cake slice). Everything shown in game goes through this.
    /// '|' and newlines are field separators in game text, so they are replaced too.
    /// </summary>
    public static string ToGameText(string text)
    {
        text = Translator.Apply(text);
        // German writes ä ö ü as ae oe ue when the dots are lost (Turkish ö ü just drop them).
        if (Translator.Language == "de")
            text = text.Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("Ä", "Ae").Replace("Ö", "Oe").Replace("Ü", "Ue");
        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            builder.Append(c switch
            {
                'ı' => "i", 'İ' => "I", 'ş' => "s", 'Ş' => "S", 'ğ' => "g", 'Ğ' => "G",
                'ü' => "u", 'Ü' => "U", 'ö' => "o", 'Ö' => "O", 'ç' => "c", 'Ç' => "C",
                'â' => "a", 'Â' => "A", 'î' => "i", 'û' => "u",
                '·' or '–' or '—' or '•' => "-", '’' or '‘' => "'", '“' or '”' => "\"", '…' => "...",
                '|' => "/", '\n' or '\r' => " ",
                _ when c < 128 => c.ToString(),
                'ß' => "ss", 'æ' => "ae", 'Æ' => "AE", 'ø' => "o", 'Ø' => "O", 'đ' => "d", 'Đ' => "D", 'ł' => "l", 'Ł' => "L",
                '¡' => "!", '¿' => "?", '«' or '»' => "\"",
                _ => Unaccented(c),
            });
        }
        return builder.ToString();
    }

    // "ã" -> "a": the letter without its accent, when there is one.
    private static string Unaccented(char c)
    {
        string bare = new string(c.ToString().Normalize(NormalizationForm.FormD).Where(x => x < 128).ToArray());
        return bare.Length > 0 ? bare : "?";
    }

    /// <summary>
    /// Commands are plain ASCII. The client sometimes appends a stray non-UTF-8 byte (decoded as
    /// U+FFFD), which made "/reme" fall through to the game as an unknown command.
    /// </summary>
    public static string CleanCommand(string text)
    {
        var builder = new StringBuilder(text.Length);
        // Turkish letters become their ASCII twins instead of disappearing: with Caps Lock on, a Turkish
        // keyboard types "/UİTEST", which used to arrive as "/UTEST".
        foreach (char raw in text)
        {
            char c = raw switch { 'İ' => 'I', 'ı' => 'i', 'Ş' => 'S', 'ş' => 's', 'Ğ' => 'G', 'ğ' => 'g', 'Ü' => 'U', 'ü' => 'u', 'Ö' => 'O', 'ö' => 'o', 'Ç' => 'C', 'ç' => 'c', _ => raw };
            if (c is >= ' ' and <= '~') builder.Append(c);
        }
        return builder.ToString().Trim();
    }

    public static string? FunctionName(byte[] packet) =>
        Protocol.ReadVariants(packet)?.FirstOrDefault(v => v.Index == 0)?.Text;

    /// <summary>Server packets that drive non-essential tutorial dialogs while preserving FTUE skip controls.</summary>
    public static bool IsTutorial(byte[] packet, string? function)
    {
        if (function == null) return false;
        // Keep FTUE functions (ShowStartFTUEPopup, OnFtueButtonDataSet) intact so new accounts can skip/complete the tutorial and exit the world.
        if (function.Contains("tutorial", StringComparison.OrdinalIgnoreCase)) return true;
        if (function != "OnDialogRequest") return false;
        string dialog = Protocol.ReadVariants(packet)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "";
        int end = dialog.LastIndexOf("end_dialog|", StringComparison.Ordinal);
        if (end < 0) return false;
        string name = dialog[(end + 11)..].Split('|', 2)[0];
        return name.Contains("tutorial", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Suppresses noisy level-gate break warnings ("You need to be Level 7 to break that!").</summary>
    public static bool IsLevelBreakWarning(byte[] packet, string? function)
    {
        if (function is not ("OnTalkBubble" or "OnTextOverlay")) return false;
        var values = Protocol.ReadVariants(packet);
        if (values == null) return false;
        string text = values.FirstOrDefault(v => v.Index == (function == "OnTalkBubble" ? (byte)2 : (byte)1))?.Text ?? "";
        string plain = Plain(text);
        return plain.Contains("You need to be Level", StringComparison.OrdinalIgnoreCase)
            && plain.Contains("to break that", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Digit sum, last digit (19 → 10 → 0).</summary>
    public const int WorldLock = 242, DiamondLock = 1796, BlueGemLock = 7188;

    /// <summary>SEND_INVENTORY_STATE (type 9): after the 56-byte header, u8 ?, u32 slots, u16 count,
    /// then count × (u16 item, u8 amount, u8 flags). Null when the packet does not fit that shape.</summary>
    public static Dictionary<int, int>? ReadInventory(byte[] packet)
    {
        const int body = 60;
        if (packet.Length < body + 7) return null;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(body + 5));
        if (body + 7 + count * 4 > packet.Length || count > 1000) return null;
        var items = new Dictionary<int, int>();
        for (int i = 0; i < count; i++)
        {
            int at = body + 7 + i * 4;
            int id = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(at));
            items[id] = items.GetValueOrDefault(id) + packet[at + 2];
        }
        return items;
    }

    /// <summary>
    /// The server's "How many to drop?" window: (item, amount owned). The count input is pre-filled
    /// with the amount the player has; the item comes from embed_data. Null for any other window.
    /// </summary>
    public static (int Item, int Owned)? ReadDropDialog(string dialog)
    {
        if (!dialog.Contains("end_dialog|drop_item|", StringComparison.Ordinal)) return null;
        int item = -1, owned = 0;
        foreach (string line in dialog.Split('\n'))
        {
            string[] parts = line.Split('|');
            if (parts.Length >= 3 && parts[0] == "embed_data" && parts[1] == "itemID") int.TryParse(parts[2].Trim(), out item);
            if (parts.Length >= 4 && parts[0] == "add_text_input" && parts[1] == "count") int.TryParse(parts[3].Trim(), out owned);
        }
        return item < 0 ? null : (item, owned);
    }

    /// <summary>The client's own request to drop an item (opens the server's count window).</summary>
    public static byte[] DropRequest(int item) => Protocol.TextPacket(2, $"action|drop\n|itemID|{item}");
    /// <summary>The answer to the count window: drop this many.</summary>
    public static byte[] DropAnswer(int item, int count) => Protocol.TextPacket(2, $"action|dialog_return\ndialog_name|drop_item\nitemID|{item}|\ncount|{count}\n");
    /// <summary>ITEM_ACTIVATE_REQUEST: a double click on the item in the backpack. A Diamond Lock
    /// breaks into 100 World Locks, a Blue Gem Lock into 100 Diamond Locks.</summary>
    public static byte[] ActivateItem(int item) => GameUpdate(10, intData: item);

    /// <summary>
    /// The game's /mods answer: "Mods online: @Name1, @Name2" -> [Name1, Name2]; "(All are hidden)" or
    /// none -> empty; null when the message is something else.
    /// </summary>
    public static List<string>? ReadModsOnline(string message)
    {
        string text = Plain(message);
        int at = text.IndexOf("Mods online:", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return text.Contains("no moderators", StringComparison.OrdinalIgnoreCase) ? [] : null;
        string list = text[(at + "Mods online:".Length)..].Trim().TrimEnd('.');
        if (list.Length == 0 || list.Contains("hidden", StringComparison.OrdinalIgnoreCase) || list.StartsWith('(')) return [];
        return [.. list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(n => n.TrimStart('@').Trim()).Where(n => n.Length > 0)];
    }

    /// <summary>A lock owner offering access: "... wants to add you to a World Lock ..." (the plain text), or null.</summary>
    public static string? ReadAccessOffer(string message)
    {
        string text = Plain(message);
        return text.Contains("wants to add you to a", StringComparison.OrdinalIgnoreCase) ? text.Trim('[', ']', ' ') : null;
    }

    public const int Telephone = 3898;
    /// <summary>A number embedded in dialog markup ("embed_data|tilex|12"), or null.</summary>
    public static int? DialogNumber(string markup, string name)
    {
        var match = Regex.Match(markup, $@"embed_data\|{Regex.Escape(name)}\|(-?\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out int value) ? value : null;
    }

    /// <summary>The login server's "full" messages: SERVER OVERLOADED / too many people logging in.</summary>
    public static bool IsServerOverloaded(string message)
    {
        string text = Plain(message);
        return text.Contains("SERVER OVERLOADED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("too many people logging in", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"[ ZEUSPROXY `$World Locked`` by HotZeus ]" on entering a world -> "HotZeus".</summary>
    public static string? ReadLockOwner(string message)
    {
        var match = System.Text.RegularExpressions.Regex.Match(Plain(message), @"World Locked by ([^\]\(]+?)\s*(\(|\]|$)");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    /// <summary>"50", "5dl", "2bgl", "1.5dl" -> amount in World Locks; null when not an amount.</summary>
    public static long? ParseLocks(string text)
    {
        text = text.Trim().ToLowerInvariant().Replace(',', '.');
        long unit = 1;
        if (text.EndsWith("bgl")) { unit = 10_000; text = text[..^3]; }
        else if (text.EndsWith("dl")) { unit = 100; text = text[..^2]; }
        else if (text.EndsWith("wl")) text = text[..^2];
        if (!decimal.TryParse(text.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal value) || value <= 0) return null;
        decimal total = value * unit;
        return total != decimal.Truncate(total) || total > 100_000_000 ? null : (long)total;
    }

    /// <summary>A World Lock amount as "2 BGL 3 DL 50 WL" (zero parts left out).</summary>
    public static string LocksText(long wl)
    {
        var parts = new List<string>();
        if (wl >= 10_000) { parts.Add($"{wl / 10_000} BGL"); wl %= 10_000; }
        if (wl >= 100) { parts.Add($"{wl / 100} DL"); wl %= 100; }
        if (wl > 0 || parts.Count == 0) parts.Add($"{wl} WL");
        return string.Join(" ", parts);
    }

    /// <summary>A small arithmetic expression (numbers, + - * / % and parentheses); null when invalid.</summary>
    public static double? Calculate(string expression)
    {
        string text = expression.Replace(',', '.').Replace('x', '*').Replace('X', '*').Replace(" ", "");
        if (text.Length == 0 || text.Length > 120 || text.Any(c => !(char.IsAsciiDigit(c) || "+-*/%().".Contains(c)))) return null;
        int position = 0;
        try
        {
            double value = Sum();
            return position == text.Length && double.IsFinite(value) ? value : null;
        }
        catch (FormatException) { return null; }

        double Sum()
        {
            double value = Product();
            while (position < text.Length && text[position] is '+' or '-')
                value = text[position++] == '+' ? value + Product() : value - Product();
            return value;
        }
        double Product()
        {
            double value = Unary();
            while (position < text.Length && text[position] is '*' or '/' or '%')
            {
                char op = text[position++]; double right = Unary();
                value = op == '*' ? value * right : op == '/' ? value / right : value % right;
            }
            return value;
        }
        double Unary()
        {
            if (position < text.Length && text[position] == '-') { position++; return -Unary(); }
            if (position < text.Length && text[position] == '+') { position++; return Unary(); }
            if (position < text.Length && text[position] == '(')
            {
                position++; double value = Sum();
                if (position >= text.Length || text[position++] != ')') throw new FormatException();
                return value;
            }
            int start = position;
            while (position < text.Length && (char.IsAsciiDigit(text[position]) || text[position] == '.')) position++;
            if (start == position || !double.TryParse(text[start..position], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double number))
                throw new FormatException();
            return number;
        }
    }

    public static string LockName(int item) => item switch { WorldLock => "World Lock", DiamondLock => "Diamond Lock", BlueGemLock => "Blue Gem Lock", _ => "#" + item };

    /// <summary>"`e2 Blue Gem Lock `o, `c1 Diamond Lock" — locks the player holds, zero counts left out.</summary>
    public static string Balance(IReadOnlyDictionary<int, int> inventory)
    {
        var parts = new List<string>();
        void Add(int id, string name, char colour)
        {
            int n = inventory.TryGetValue(id, out int c) ? c : 0;
            if (n > 0) parts.Add($"`{colour}{n} {name}");
        }
        Add(BlueGemLock, "Blue Gem Lock", 'e');
        Add(DiamondLock, "Diamond Lock", 'c');
        Add(WorldLock, "World Lock", '9');
        return string.Join("`o, ", parts);
    }

    public static int Reme(int number) => (number / 10 + number % 10) % 10;
    public static int Qq(int number) => number % 10;

    public static bool LooksLikeSpin(ReadOnlySpan<byte> packet) => packet.IndexOf("spun the wheel"u8) >= 0;

    public static bool TryRouletteSpin(byte[] packet, out RouletteSpin spin)
    {
        spin = null!;
        var values = Protocol.ReadVariants(packet);
        string? function = values?.FirstOrDefault(v => v.Index == 0)?.Text;
        if (function is not ("OnTalkBubble" or "OnConsoleMessage")) return false;
        string raw = values!.FirstOrDefault(v => v.Index == (function == "OnTalkBubble" ? 2 : 1))?.Text ?? "";
        int at = raw.IndexOf(" spun the wheel and got", StringComparison.Ordinal);
        if (at < 0) return false;
        // Colour codes inside the name are dropped; the one in front of the number is kept.
        var match = SpinText().Match(ColorCodes().Replace(raw[..at], "") + raw[at..]);
        if (!match.Success) return false;
        int number = int.Parse(match.Groups["number"].Value);
        if (number > 36) return false;
        int netId = function == "OnTalkBubble" ? (int)(values!.FirstOrDefault(v => v.Index == 1)?.Number ?? 0) : 0;
        char color = match.Groups["color"].Success ? match.Groups["color"].Value[0] : 'w';
        int delay = Delay(packet);
        spin = new(function, match.Groups["name"].Value.Trim(), number, color, delay > 0, netId, delay);
        return true;
    }

    /// <summary>Text appended to a genuine spin: " REME 5 QQ 3"; empty when both modes are off.
    /// The value is coloured by how good it is: green near a win, orange middle, red near a loss.</summary>
    public static string SpinSuffix(int number, bool reme, bool qq)
    {
        int r = Reme(number), q = Qq(number);
        // Labels in the colour the game gives players with world access (`^); the value keeps its scale colour.
        return (reme ? $" `^REME `{RemeColor(r)}{r}" : "") + (qq ? $" `^QQ `{QqColor(q)}{q}" : "");
    }

    public static char RemeColor(int value) => TierColors[value];
    public static char QqColor(int value) => TierColors[value];

    /// <summary>
    /// Five strength tiers, the same for reme and qq (0 is an automatic win in both):
    /// 1-2 red (most likely to lose), 3-4 orange, 5-6 yellow, 7-8 light green, 0 and 9 green (most likely to win).
    /// </summary>
    private static readonly char[] TierColors = ['2', '4', '4', '8', '8', '9', '9', '$', '$', '2'];

    /// <summary>
    /// A genuine spin rebuilt with fixed colours, so it always looks the same whatever colour codes
    /// the server used: "[REAL] [Name spun the wheel and got 4!] REME 4" (white text, coloured number).
    /// </summary>
    public static string FormatRealSpin(RouletteSpin spin, string suffix) =>
        $"`w[`2REAL`w] [{spin.Name} spun the wheel and got `{spin.Color}{spin.Number}`w!]{suffix}``";

    /// <summary>Replaces the spin's text in the server packet (talk bubble or console line); no extra message.</summary>
    public static byte[] ReplaceSpinText(byte[] packet, string function, Func<string, string> rewrite)
    {
        var values = Protocol.ReadVariants(packet);
        byte index = (byte)(function == "OnTalkBubble" ? 2 : 1);
        var text = values?.FirstOrDefault(v => v.Index == index);
        if (values == null || text?.Type != 2) return packet;
        values[values.IndexOf(text)] = Variant.String(index, rewrite(text.Text));
        return Protocol.FunctionPacket(values, packet);
    }

    /// <summary>Local "[Zeus Proxy]" tag in front of console lines (only this client sees it).</summary>
    public const string ConsoleTag = "`w[`9Zeus Proxy`w]`` ";
    /// <summary>Zeus' Lightning Bolt: the icon of the Zeus panels.</summary>
    public const int ZeusIcon = 1804;
    /// <summary>The "Yenilikler" list of the /news panel (newest first).</summary>
    public static readonly (string Command, string Text)[] NewsItems =
    [
        ("/host", "Host paneli: iki oyuncunun yeri, yerdeki bahisler, /topla ve /win1 /win2 ile vergili ödeme."),
        ("/logs", "Tüm oyuncuların drop/collect kayıtları ve son spinleri (/droplog, /spinlog)."),
        ("/hotkeys", "Klavyedeki her tuşa ve fare tuşlarına komut atanır."),
        ("/scan /fastdrop", "Yerdeki eşyalar listesi ve pencere açılmadan bırakma."),
        ("/pull /kick /ban", "İsmin bir kısmıyla oyuncu çekme, atma ve yasaklama."),
        ("/balance", "Anlık bakiye: World Lock, Diamond Lock, Blue Gem Lock ve toplam."),
        ("/find /players /world", "Eşya arama (nadirlikle), oyuncu listesi ve dünya bilgisi."),
        ("/game /calc /exit", "Casino ödeme hesabı, hesap makinesi ve dünyadan çıkış."),
        ("/wrench", "Sol ve sağ tık ile oyunculara anında Pull, Kick veya Ban uygulanır."),
        ("/news", "Zeus Proxy haberleri her açılışta bu panelde gösterilir."),
        ("Konsol", "Canlı olay akışı: sohbet, rulet sonuçları, giren ve çıkan oyuncular."),
        ("/daw /cd /dd", "World Lock, Diamond Lock ve Blue Gem Lock'lar anında bırakılır."),
        ("/gates", "Geçebildiğiniz kapılar yeşil, geçemedikleriniz kırmızı görünür."),
        ("/pathfinding", "Shift + Sol Tık ile seçilen karoya ışınlanma."),
    ];

    public static byte[] TagConsoleMessage(byte[] packet) =>
        ReplaceSpinText(packet, "OnConsoleMessage", text => text.StartsWith(ConsoleTag, StringComparison.Ordinal) ? text : ConsoleTag + text);

    /// <summary>Tags a server "action|log" text message the same way; other messages are returned unchanged.</summary>
    public static byte[] TagLogText(byte[] packet)
    {
        if (Protocol.Type(packet) != 3) return packet;
        string text = Protocol.Text(packet);
        if (Protocol.Field(text, "action") != "log" || text.Contains(ConsoleTag, StringComparison.Ordinal)) return packet;
        int at = text.IndexOf("msg|", StringComparison.Ordinal);
        if (at < 0) return packet;
        return Protocol.TextPacket(3, text[..(at + 4)] + ConsoleTag + text[(at + 4)..]);
    }

    public static byte[] TextOverlayPacket(string text) =>
        Protocol.FunctionPacket([Variant.String(0, "OnTextOverlay"), Variant.String(1, ToGameText(text))]);

    /// <summary>
    /// Rewrites the local player's OnSpawn. The client limits zoom by the mod state in it, so
    /// mstate is raised on the local copy only (unlimited zoom; the server keeps its own state).
    /// When <paramref name="displayName"/> is given the name tag is replaced as well.
    /// </summary>
    public static bool TryLocalSpawn(byte[] packet, Func<string, string>? displayName, out byte[] rewritten, out int localNetId, out string localName)
    {
        rewritten = packet; localNetId = 0; localName = "";
        var values = Protocol.ReadVariants(packet);
        if (values?.FirstOrDefault(v => v.Index == 0)?.Text != "OnSpawn") return false;
        var content = values.FirstOrDefault(v => v.Index == 1);
        if (content?.Type != 2 || Protocol.Field(content.Text, "type") != "local") return false;
        int.TryParse(Protocol.Field(content.Text, "netID"), out localNetId);
        localName = Protocol.Field(content.Text, "name");
        string text = content.Text;
        text = ModState().IsMatch(text) ? ModState().Replace(text, "mstate|1", 1) : text.TrimEnd('\n') + "\nmstate|1\n";
        if (displayName != null && NameLine().IsMatch(text))
        {
            string shown = displayName(localName);
            text = NameLine().Replace(text, _ => "name|" + shown, 1);
        }
        values[values.IndexOf(content)] = Variant.String(1, text);
        rewritten = Protocol.FunctionPacket(values, packet);
        return true;
    }

    public static bool TryNameChanged(byte[] packet, out int netId, out string name)
    {
        netId = 0; name = "";
        var values = Protocol.ReadVariants(packet);
        if (values?.FirstOrDefault(v => v.Index == 0)?.Text != "OnNameChanged") return false;
        var value = values.FirstOrDefault(v => v.Index == 1);
        if (value?.Type != 2) return false;
        netId = PacketNetId(packet); name = value.Text;
        return true;
    }

    /// <summary>OnNameChanged addressed to a player (the target is the packet's netID field).</summary>
    public static byte[] NameChangedPacket(int netId, string name, byte[]? original = null)
    {
        var values = original != null ? Protocol.ReadVariants(original) : null;
        byte[] packet;
        if (values != null)
        {
            var value = values.First(v => v.Index == 1);
            values[values.IndexOf(value)] = Variant.String(1, name);
            packet = Protocol.FunctionPacket(values, original);
        }
        else packet = Protocol.FunctionPacket([Variant.String(0, "OnNameChanged"), Variant.String(1, name)]);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(NetIdOffset), netId);
        return packet;
    }

    /// <summary>Green under 100 ms, yellow under 200, red under 400, black above.</summary>
    /// <summary>
    /// Ping colours on Growtopia's scale: its servers are far from most players, so 150-200 ms is an
    /// ordinary, smooth game. Green under 200, yellow under 300, orange under 400, red from 400.
    /// </summary>
    public static char PingColor(uint ms) => ms switch { < 200 => '2', < 300 => '9', < 400 => '8', _ => '4' };
    public static string PingTag(uint ms) => $"`{PingColor(ms)}[{ms}]`` ";

    /// <summary>The server's login acceptance (the function name carries a varying suffix).</summary>
    public static bool IsLogonAccepted(byte[] packet) =>
        packet.AsSpan().IndexOf("OnSuperMainStartAcceptLogon"u8) >= 0
        && Protocol.ReadVariants(packet)?.FirstOrDefault(v => v.Index == 0)?.Text.StartsWith("OnSuperMainStartAcceptLogon", StringComparison.Ordinal) == true;

    /// <summary>Dark navy background with warm gold border matching Zeus Desktop.</summary>
    public const string DialogTheme = "set_bg_color|14,20,34,235|\nset_border_color|244,199,79,255|\nset_default_color|`o";

    public static byte[] DialogPacket(string dialog) =>
        Protocol.FunctionPacket([Variant.String(0, "OnDialogRequest"), Variant.String(1, dialog)]);

    /// <summary>OnAddNotification banner + sound effect in the game client.</summary>
    public static byte[] NotificationPacket(string message, string image = "interface/atomic_button.rttex", string sound = "audio/hub_open.wav") =>
        Protocol.FunctionPacket([Variant.String(0, "OnAddNotification"), Variant.String(1, image), Variant.String(2, ToGameText(message)), Variant.String(3, sound), Variant.UInt(4, 0)]);

    /// <summary>Checks whether an OnSpawn packet belongs to a visible moderator (mstate/smstate or @ prefix).</summary>
    public static bool IsModSpawn(string spawnText)
    {
        if (spawnText.Contains("type|local", StringComparison.Ordinal)) return false;
        if (Protocol.Field(spawnText, "mstate") == "1" || Protocol.Field(spawnText, "smstate") == "1") return true;
        return IsModName(Protocol.Field(spawnText, "name"));
    }

    /// <summary>Checks whether a player name carries a moderator prefix (@).</summary>
    public static bool IsModName(string name) => Plain(name).StartsWith('@');

    /// <summary>
    /// Detects global system/broadcast messages mentioning a moderator or mod action (e.g. world entry,
    /// nuke, ban broadcast) while ignoring normal player chat lines.
    /// </summary>
    public static bool TryModBroadcast(string consoleMessage, out string overlayText)
    {
        overlayText = "";
        string plain = Plain(consoleMessage).Trim();
        if (plain.Length == 0 || plain.StartsWith('<') || plain.StartsWith('[')) return false;
        if (plain.Contains("Mods online:", StringComparison.OrdinalIgnoreCase)
            || plain.Contains("no moderators", StringComparison.OrdinalIgnoreCase)) return false;
        bool hasModMention = System.Text.RegularExpressions.Regex.IsMatch(plain, @"(?:^|\s)@[A-Za-z0-9_]{2,}");
        bool hasModAction = plain.Contains("Moderator", StringComparison.OrdinalIgnoreCase)
            || plain.Contains("was nuked", StringComparison.OrdinalIgnoreCase)
            || (plain.Contains("entered ", StringComparison.OrdinalIgnoreCase) && (hasModMention || consoleMessage.Contains("`@", StringComparison.Ordinal)));
        if (!hasModMention && !hasModAction) return false;
        overlayText = "`4[MOD] `w" + (plain.Length > 110 ? plain[..110] + "..." : plain);
        return true;
    }

    /// <summary>A plain 56-byte game update packet (message type 4 in front, no extended data).</summary>
    public static byte[] GameUpdate(byte type, int netId = 0, int flags = 0, int intData = 0,
        float x = 0, float y = 0, int tileX = 0, int tileY = 0)
    {
        var packet = new byte[60];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, 4);
        packet[4] = type;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), netId);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16), flags);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(24), intData);
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(28), x);
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(32), y);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(48), tileX);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(52), tileY);
        return packet;
    }

    /// <summary>Paint bits of a tile's flags: red, green and blue (mixed for the other colours).</summary>
    public const ushort PaintMask = 0xE000, PaintRed = 0x2000, PaintGreen = 0x4000;

    /// <summary>SEND_TILE_UPDATE_DATA (type 5) for one tile: the client redraws it as given.</summary>
    public static byte[] TileUpdatePacket(int x, int y, byte[] tile)
    {
        var header = GameUpdate(5, flags: 8, tileX: x, tileY: y);
        var packet = new byte[header.Length + tile.Length];
        header.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(56), (uint)tile.Length);
        tile.CopyTo(packet, header.Length);
        return packet;
    }

    // Anti gravity (as in Kulo): the client is told an Anti Gravity Generator stands in the
    // bottom-right corner of the world and is switched on. Only the local client sees it.
    public const int AntiGravityItem = 4992, AntiGravityX = 99, AntiGravityY = 59;
    /// <summary>Tile change: the generator appears at (99, 59).</summary>
    public static byte[] AntiGravityPlace() => GameUpdate(3, intData: AntiGravityItem, tileX: AntiGravityX, tileY: AntiGravityY);
    /// <summary>The local player activates the generator, followed by the punch state that switches it on.</summary>
    public static byte[][] AntiGravityActivate(int netId, float x, float y) =>
    [
        GameUpdate(8, netId, intData: 6, x: x, y: y, tileX: AntiGravityX, tileY: AntiGravityY),
        GameUpdate(0, flags: 2592, intData: 18, x: x, y: y, tileX: AntiGravityX, tileY: AntiGravityY),
    ];

    /// <summary>One movement step sent to the server, as Kulo's path does: standing on tile (x, y).</summary>
    public static byte[] PathStep(int x, int y) =>
        GameUpdate(0, flags: 32 | (1 << 10) | (1 << 11), intData: 2250, x: x * 32, y: y * 32, tileX: x, tileY: y);

    /// <summary>OnSetPos for the local player: moves the character on the client's screen.</summary>
    public static byte[] SetPositionPacket(int netId, float x, float y)
    {
        var position = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(position, x);
        BinaryPrimitives.WriteSingleLittleEndian(position.AsSpan(4), y);
        byte[] packet = Protocol.FunctionPacket([Variant.String(0, "OnSetPos"), new Variant(1, 3, position)]);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), netId);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(24), -1); // as Kulo sends it
        return packet;
    }

    /// <summary>Takes the client-only generator away (fist = broken) and puts back the real block, if any.</summary>
    public static byte[][] AntiGravityRemove(int originalForeground) =>
        originalForeground is 0 or AntiGravityItem
            ? [GameUpdate(3, intData: 18, tileX: AntiGravityX, tileY: AntiGravityY)]
            : [GameUpdate(3, intData: 18, tileX: AntiGravityX, tileY: AntiGravityY), GameUpdate(3, intData: originalForeground, tileX: AntiGravityX, tileY: AntiGravityY)];

    /// <summary>"posXY|x|y" from an OnSpawn text.</summary>
    public static bool TrySpawnPosition(string spawnText, out float x, out float y)
    {
        x = y = 0;
        var parts = Protocol.Field(spawnText, "posXY").Split('|');
        return parts.Length >= 2
            && float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)
            && float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out y);
    }
}
