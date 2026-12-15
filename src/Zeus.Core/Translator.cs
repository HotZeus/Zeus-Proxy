using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Zeus.Core;

/// <summary>
/// Zeus's texts in the chosen language. Every text Zeus shows is written in Turkish in the code; on its way
/// out (in-game through <see cref="GameFeatures.ToGameText"/>, the desktop console directly) it is looked
/// up in the language's table. Lang/tr.txt holds the Turkish templates, Lang/{code}.txt the translations
/// with the same numbers: "12|text". {0}, {1}... stand for the parts that change (names, amounts) and
/// keep their place in the translation; colour codes (`w, `o...) are part of the text.
/// A text that is not in the table stays in Turkish.
/// </summary>
public static class Translator
{
    public static readonly (string Code, string Name)[] Languages =
    [
        ("tr", "Türkçe"), ("en", "English"), ("id", "Bahasa Indonesia"), ("ms", "Bahasa Melayu"), ("tl", "Filipino"),
        ("es", "Español"), ("pt", "Português"), ("de", "Deutsch"), ("fi", "Suomi"),
    ];

    private static volatile string language = "tr";
    private static readonly ConcurrentDictionary<string, Table?> tables = new();

    /// <summary>The language code in use; an unknown code means Turkish.</summary>
    public static string Language
    {
        get => language;
        set => language = Languages.Any(l => l.Code == value) ? value : "tr";
    }

    public static string NameOf(string code) => Languages.FirstOrDefault(l => l.Code == code).Name ?? code;

    public static string Apply(string text)
    {
        string code = language;
        if (code == "tr" || text.Length == 0) return text;
        return tables.GetOrAdd(code, Load) is { } table ? table.Apply(text) : text;
    }

    /// <summary>True when the language has a table with at least one translation.</summary>
    public static bool Available(string code) => code == "tr" || tables.GetOrAdd(code, Load) != null;

    private static Table? Load(string code)
    {
        var source = Read("tr");
        var target = Read(code);
        if (source == null || target == null) return null;
        var pairs = new List<(string From, string To)>();
        foreach (var (number, from) in source)
            if (target.TryGetValue(number, out string? to) && to.Length > 0 && to != from) pairs.Add((from, to));
        return pairs.Count == 0 ? null : new Table(pairs);
    }

    private static Dictionary<int, string>? Read(string code)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Zeus.Core.Lang.{code}.txt");
        if (stream == null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new Dictionary<int, string>();
        while (reader.ReadLine() is { } line)
        {
            int bar = line.IndexOf('|');
            if (bar > 0 && int.TryParse(line.AsSpan(0, bar), out int number)) lines[number] = line[(bar + 1)..];
        }
        return lines;
    }

    private sealed class Table
    {
        // Whole texts (panel labels, short words): only when the text is exactly this.
        private readonly Dictionary<string, string> exact = new(StringComparer.Ordinal);
        // Longer texts and templates: replaced wherever they appear, longest first, so a sentence built from
        // several pieces is translated piece by piece.
        private readonly List<(string Key, Regex Pattern, string Replacement)> fragments = [];
        private readonly ConcurrentDictionary<string, string> cache = new(StringComparer.Ordinal);
        private static readonly Regex Hole = new(@"\{(\d+)\}");

        public Table(List<(string From, string To)> pairs)
        {
            foreach (var (from, to) in pairs)
            {
                if (!Hole.IsMatch(from)) exact[from] = to;
                if (from.Trim().Length < 10 && !from.Contains('`')) continue;
                fragments.Add((Key(from), Pattern(from), Replacement(to)));
            }
            fragments.Sort((a, b) => b.Pattern.ToString().Length.CompareTo(a.Pattern.ToString().Length));
        }

        // The longest literal piece: a cheap check before the pattern is tried.
        private static string Key(string template) => Hole.Split(template).Where((_, i) => i % 2 == 0).OrderByDescending(p => p.Length).First();

        private static Regex Pattern(string template)
        {
            var builder = new StringBuilder();
            int last = 0;
            var holes = Hole.Matches(template);
            for (int i = 0; i < holes.Count; i++)
            {
                var hole = holes[i];
                builder.Append(Regex.Escape(template[last..hole.Index]));
                bool atEnd = hole.Index + hole.Length == template.Length;
                // A hole at the end takes everything up to the next colour code; others are lazy.
                builder.Append($"(?<p{hole.Groups[1].Value}>{(atEnd ? "[^`]*" : ".*?")})");
                last = hole.Index + hole.Length;
            }
            builder.Append(Regex.Escape(template[last..]));
            return new Regex(builder.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
        }

        private static string Replacement(string translation) => Hole.Replace(translation.Replace("$", "$$"), m => "${p" + m.Groups[1].Value + "}");

        public string Apply(string text)
        {
            if (cache.TryGetValue(text, out string? done)) return done;
            string result;
            if (exact.TryGetValue(text, out string? whole)) result = whole;
            else
            {
                result = text;
                foreach (var (key, pattern, replacement) in fragments)
                    if (key.Length == 0 || result.Contains(key, StringComparison.Ordinal)) result = pattern.Replace(result, replacement);
            }
            if (cache.Count < 8192) cache[text] = result;
            return result;
        }
    }
}
