using Ocean.Core;

namespace Ocean.App.Services;

/// <summary>
/// Where this Windows user stopped in each video from other PCs, so opening it again (from anywhere) goes on from
/// there, as video sites do. Kept in %LocalAppData%\Ocean\resume.json: the newest 500; a video watched to the end
/// (or stopped in its first seconds) is forgotten, it starts from the beginning next time.
/// </summary>
public static class ResumeStore
{
    public sealed class Entry
    {
        public double Position { get; set; }
        public double Duration { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private const int MaxEntries = 500;
    /// <summary>Less than this watched: nothing worth remembering.</summary>
    public const double MinPosition = 10;

    private static readonly string FilePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ocean", "resume.json");
    private static readonly object Lock = new();
    private static Dictionary<string, Entry>? _map;

    private static string Key(string peerId, string itemId) => peerId + "|" + itemId;

    private static Dictionary<string, Entry> Map()
    {
        if (_map is not null) return _map;
        try { _map = File.Exists(FilePath) ? Json.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath)) : null; }
        catch { _map = null; }
        return _map ??= new Dictionary<string, Entry>(StringComparer.Ordinal);
    }

    /// <summary>Where to go on from (seconds), or null: never watched, watched to the end, or only its first seconds.</summary>
    public static Entry? Get(string peerId, string itemId)
    {
        lock (Lock) return Map().TryGetValue(Key(peerId, itemId), out var e) ? e : null;
    }

    /// <summary>The player's place in a video; <paramref name="finished"/> (or the very start) forgets it.</summary>
    public static void Set(string peerId, string itemId, double position, double duration, bool finished, bool persist)
    {
        lock (Lock)
        {
            var map = Map();
            var key = Key(peerId, itemId);
            if (finished || position < MinPosition) map.Remove(key);
            else map[key] = new Entry { Position = position, Duration = duration, UpdatedAt = DateTimeOffset.UtcNow };
            if (map.Count > MaxEntries)
                foreach (var old in map.OrderBy(kv => kv.Value.UpdatedAt).Take(map.Count - MaxEntries).Select(kv => kv.Key).ToList()) map.Remove(old);
            if (persist) Save(map);
        }
    }

    private static void Save(Dictionary<string, Entry> map)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, Json.Serialize(map));
            File.Move(tmp, FilePath, true);
        }
        catch { /* best effort: losing a resume point is not worth an error */ }
    }
}
