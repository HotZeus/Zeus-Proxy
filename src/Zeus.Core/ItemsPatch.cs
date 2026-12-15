using System.Buffers.Binary;
using System.Text;

namespace Zeus.Core;

/// <summary>
/// Adds Zeus's own marker items to the game's cached items.dat: two new item ids (plus their seed ids, as
/// the game keeps items in pairs) that exist only on this computer and draw from Zeus's own texture
/// (game/zeus_marks.rttex). No existing item is changed. The host's saved spots are drawn with them.
///
/// The game checks its items.dat against a hash the server sends at login (OnSuperMainStartAcceptLogon,
/// second value); <see cref="Hash"/> is that hash. When the server's hash is the one of the original file,
/// the relay hands the game the patched file's hash instead, so the game keeps the patched file. When the
/// server has a newer items.dat the hashes differ, nothing is swapped and the game downloads it as usual
/// (Zeus adds the markers again at its next start).
/// </summary>
public static class ItemsPatch
{
    public const string Texture = "zeus_marks.rttex";
    private const string NameKey = "PBG892FXX982ABC*";
    private const int Template = 1422; // Display Box: walk-through decoration with no extra data
    public static readonly string[] Names = ["Zeus Marker P1", "Zeus Marker P2"];

    /// <summary>The item ids of the markers in the patched file (P1, P2), and the two hashes.</summary>
    public sealed record Result(int[] Markers, uint OriginalHash, uint PatchedHash);

    /// <summary>The hash the game and server use for items.dat.</summary>
    public static uint Hash(ReadOnlySpan<byte> data)
    {
        uint hash = 0x55555555;
        foreach (byte b in data) hash = (hash >> 27) + (hash << 5) + b;
        return hash;
    }

    /// <summary>Byte ranges of every item record in an items.dat (start, end).</summary>
    private static (int Version, (int Start, int End)[] Records) Map(byte[] data)
    {
        int p = 0;
        int version = BinaryPrimitives.ReadUInt16LittleEndian(data);
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2));
        p = 6;
        var records = new (int, int)[count];
        ushort U16() { ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p)); p += 2; return v; }
        void Str() { int length = U16(); p += length; } // not "p += U16()": that reads p before U16 moves it
        void Skip(int n) { p += n; if (p > data.Length) throw new InvalidDataException("items.dat beklenenden kısa."); }
        for (int i = 0; i < count; i++)
        {
            int start = p;
            Skip(4 + 2 + 1 + 1); Str(); Str();
            Skip(4 + 1 + 4 + 1 + 1 + 1 + 1 + 1 + 1 + 4 + 1 + 2 + 1);
            Str(); Skip(8); Str(); Str(); Str(); Str();
            Skip(4 + 8 + 4 + 4); Skip(4); Str(); Str(); Str(); Skip(8); Skip(64); Skip(8); Str();
            if (version >= 12) Skip(13);
            if (version >= 13) Skip(4);
            if (version >= 14) Skip(4);
            if (version >= 15) { Skip(25); Str(); }
            if (version >= 16) Str();
            if (version >= 17) Skip(4);
            if (version >= 18) Skip(4);
            if (version >= 19) Skip(9);
            if (version >= 21) Skip(2);
            if (version >= 22) Str();
            if (version >= 23) Skip(4);
            if (version >= 24) Skip(1);
            if (version >= 25) { Str(); Skip(4); }
            if (version >= 26) Skip(1);
            if (version >= 27) Str();
            records[i] = (start, p);
        }
        if (p != data.Length) throw new InvalidDataException("items.dat sonunda okunmamış veri kaldı.");
        return (version, records);
    }

    /// <summary>True when the file already carries Zeus's markers (its last items).</summary>
    public static bool IsPatched(byte[] data)
    {
        var db = ItemDatabase.Parse(data);
        return db.Items.Count >= 4 && db.Items[^4].Name == Names[0] && db.Items[^2].Name == Names[1];
    }

    /// <summary>The original file with the four marker records appended.</summary>
    public static byte[] Apply(byte[] original, out int[] markers)
    {
        var (_, records) = Map(original);
        int count = records.Length;
        if (count % 2 != 0) throw new InvalidDataException("items.dat eşya sayısı tek.");
        var output = new MemoryStream(original.Length + 4096);
        output.Write(original, 0, original.Length);
        markers = [count, count + 2];
        for (int k = 0; k < 2; k++)
        {
            output.Write(Record(original, records[Template], count + k * 2, Names[k], Texture, (byte)k, 0));
            output.Write(Record(original, records[Template + 1], count + k * 2 + 1, Names[k] + " Seed", Texture, (byte)k, 0));
        }
        byte[] result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(2), (uint)(count + 4));
        return result;
    }

    // One record copied from the template with a new id, name, texture and texture cell.
    private static byte[] Record(byte[] data, (int Start, int End) template, int id, string name, string texture, byte cellX, byte cellY)
    {
        var src = data.AsSpan(template.Start, template.End - template.Start);
        int p = 4 + 2 + 1 + 1;
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(src[p..]);
        int afterName = p + 2 + nameLength;
        int textureLength = BinaryPrimitives.ReadUInt16LittleEndian(src[afterName..]);
        int afterTexture = afterName + 2 + textureLength;
        var record = new MemoryStream();
        var head = src[..p].ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(head, (uint)id);
        record.Write(head);
        byte[] encrypted = new byte[name.Length];
        for (int j = 0; j < name.Length; j++) encrypted[j] = (byte)(name[j] ^ NameKey[(j + id) % NameKey.Length]);
        WriteString(record, encrypted);
        WriteString(record, Encoding.UTF8.GetBytes(texture));
        var rest = src[afterTexture..].ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(rest, 0); // texture hash: our own file, nothing to compare
        rest[4 + 1 + 4] = cellX;                           // after hash, visual type, cook time
        rest[4 + 1 + 4 + 1] = cellY;
        record.Write(rest);
        return record.ToArray();
    }

    private static void WriteString(Stream s, byte[] bytes)
    {
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(length, (ushort)bytes.Length);
        s.Write(length); s.Write(bytes);
    }

    /// <summary>
    /// Patches the cached items.dat in place (the original kept beside it as items.dat.zeus-orig) and returns
    /// the marker ids and hashes, or null when the file is missing or not readable.
    /// </summary>
    public static Result? Install(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] current = File.ReadAllBytes(path);
        string backup = path + ".zeus-orig";
        byte[] original;
        if (IsPatched(current))
        {
            if (!File.Exists(backup)) return null;
            original = File.ReadAllBytes(backup);
        }
        else
        {
            original = current;
            File.WriteAllBytes(backup + ".tmp", original); File.Move(backup + ".tmp", backup, true);
        }
        byte[] patched = Apply(original, out int[] markers);
        if (!current.AsSpan().SequenceEqual(patched))
        {
            File.WriteAllBytes(path + ".zeus-tmp", patched);
            File.Move(path + ".zeus-tmp", path, true);
        }
        return new Result(markers, Hash(original), Hash(patched));
    }
}
