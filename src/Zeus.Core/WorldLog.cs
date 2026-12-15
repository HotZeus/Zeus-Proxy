using System.Buffers.Binary;

namespace Zeus.Core;

/// <summary>A drop or a pickup seen in a world. <see cref="Player"/> is null when nobody stood near a new drop.</summary>
public sealed record DropLogEntry(string World, string? Player, bool Collected, int Item, int Count, DateTime At);

/// <summary>A genuine roulette spin seen in a world.</summary>
public sealed record SpinLogEntry(string World, string Player, int Number, char Color, DateTime At);

/// <summary>
/// The drop/collect and spin history of every player in every world visited this session (/logs).
/// The server's ITEM_CHANGE_OBJECT (game packet 14) carries:
/// net id -1: a new object (item at 24, count as float at 20, position at 28/32); its uid is the next number;
/// net id -3: an object's stack changed (someone took part of it);
/// a player's net id: that player picked up the object whose uid is at 24.
/// A new drop does not say who dropped it, so it goes to the player standing closest (within 3 tiles).
/// </summary>
public sealed class WorldLog
{
    public const int Keep = 200;
    private const int NearTiles = 3;
    private readonly List<DropLogEntry> drops = [];
    private readonly List<SpinLogEntry> spins = [];
    private readonly Dictionary<uint, WorldObject> objects = [];
    private readonly Dictionary<int, (float X, float Y)> positions = [];
    private readonly Dictionary<uint, string> droppedBy = [];
    private uint lastUid;
    private readonly object gate = new();

    /// <summary>Newest first.</summary>
    public IReadOnlyList<DropLogEntry> Drops { get { lock (gate) return drops.ToList(); } }
    /// <summary>Newest first.</summary>
    public IReadOnlyList<SpinLogEntry> Spins { get { lock (gate) return spins.ToList(); } }

    /// <summary>A new world map: its objects replace the old ones, positions start over.</summary>
    public void Enter(WorldMap map)
    {
        lock (gate)
        {
            objects.Clear(); positions.Clear(); droppedBy.Clear();
            foreach (var o in map.Objects) objects[o.Uid] = o;
            lastUid = map.LastObjectId;
        }
    }

    public void Moved(int netId, float x, float y)
    {
        if (netId == 0 || !float.IsFinite(x) || !float.IsFinite(y)) return;
        lock (gate) if (positions.Count < 1024 || positions.ContainsKey(netId)) positions[netId] = (x, y);
    }

    public void Left(int netId) { lock (gate) positions.Remove(netId); }

    public SpinLogEntry Spin(string world, string player, int number, char color)
    {
        var entry = new SpinLogEntry(world, player, number, color, DateTime.Now);
        lock (gate) Add(spins, entry);
        return entry;
    }

    /// <summary>Reads a server ITEM_CHANGE_OBJECT; returns the log entry it made, if any.</summary>
    public DropLogEntry? ObjectChanged(byte[] data, string world, Func<int, string?> nameOf)
    {
        if (data.Length < 60 || data[4] != 14) return null;
        int netId = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        float amount = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(20));
        int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24));
        float x = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(28)), y = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(32));
        int count = float.IsFinite(amount) ? (int)Math.Clamp(amount, 0, 255) : 0;
        lock (gate)
        {
            DropLogEntry? entry = null;
            if (netId == -1)
            {
                if (value is <= 0 or > 100_000 || !float.IsFinite(x) || !float.IsFinite(y)) return null;
                uint uid = ++lastUid;
                if (objects.Count < 100_000) objects[uid] = new WorldObject(uid, value, count, x, y);
                entry = new DropLogEntry(world, Nearest(x, y, nameOf), false, value, count, DateTime.Now);
                if (entry.Player != null && droppedBy.Count < 100_000) droppedBy[uid] = entry.Player;
            }
            else if (netId == -3)
            {
                var stack = objects.Values.FirstOrDefault(o => o.Item == value && Math.Abs(o.X - x) < 1 && Math.Abs(o.Y - y) < 1);
                if (stack == null) return null;
                objects[stack.Uid] = stack with { Count = count };
                if (count < stack.Count) entry = new DropLogEntry(world, Nearest(x, y, nameOf), true, value, stack.Count - count, DateTime.Now);
            }
            else if (netId > 0 && objects.Remove((uint)value, out var taken))
            {
                droppedBy.Remove((uint)value);
                entry = new DropLogEntry(world, nameOf(netId), true, taken.Item, taken.Count, DateTime.Now);
            }
            if (entry != null) Add(drops, entry);
            return entry;
        }
    }

    /// <summary>Everything lying in the world, counted per item, most first.</summary>
    public List<(int Item, int Count)> Floating()
    {
        lock (gate)
            return objects.Values.GroupBy(o => o.Item).Select(g => (g.Key, g.Sum(o => o.Count)))
                .OrderByDescending(g => g.Item2).ThenBy(g => g.Key).ToList();
    }

    /// <summary>Objects lying within <paramref name="radius"/> tiles of a tile, with who dropped each (if known).</summary>
    public List<(WorldObject Object, string? Player)> Near(int tx, int ty, int radius)
    {
        lock (gate)
            return objects.Values
                .Where(o => Math.Max(Math.Abs((int)Math.Floor(o.X / 32) - tx), Math.Abs((int)Math.Floor(o.Y / 32) - ty)) <= radius)
                .Select(o => (o, droppedBy.GetValueOrDefault(o.Uid))).ToList();
    }

    private string? Nearest(float x, float y, Func<int, string?> nameOf)
    {
        int tx = (int)Math.Floor(x / 32), ty = (int)Math.Floor(y / 32);
        string? best = null; int bestDistance = int.MaxValue;
        foreach (var (netId, (px, py)) in positions)
        {
            int distance = Math.Max(Math.Abs((int)Math.Floor(px / 32) - tx), Math.Abs((int)Math.Floor(py / 32) - ty));
            if (distance > NearTiles || distance >= bestDistance || nameOf(netId) is not { Length: > 0 } name) continue;
            best = name; bestDistance = distance;
        }
        return best;
    }

    private static void Add<T>(List<T> list, T entry)
    {
        list.Insert(0, entry);
        if (list.Count > Keep) list.RemoveRange(Keep, list.Count - Keep);
    }

    /// <summary>"12 sn", "4 dk", "2 sa" — how long ago.</summary>
    public static string Ago(DateTime at)
    {
        var span = DateTime.Now - at;
        if (span.TotalSeconds < 60) return $"{Math.Max(0, (int)span.TotalSeconds)} sn";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} dk";
        return $"{(int)span.TotalHours} sa";
    }
}
