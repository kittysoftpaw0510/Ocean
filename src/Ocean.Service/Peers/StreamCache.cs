using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Ocean.Core;
using Ocean.Core.Protocol;
using Ocean.Service.State;

namespace Ocean.Service.Peers;

/// <summary>The other PC answered a stream request with an error (locked, gone, busy...).</summary>
public sealed class PeerStatusException : Exception
{
    public PeerStatusException(HttpStatusCode status, string? error, string? message, TimeSpan? retryAfter)
        : base(message ?? $"The other PC answered {(int)status}")
    {
        Status = status; Error = error; RetryAfter = retryAfter;
    }

    public HttpStatusCode Status { get; }
    /// <summary>ErrorDto.Error, e.g. "busy".</summary>
    public string? Error { get; }
    public TimeSpan? RetryAfter { get; }

    public static async Task<PeerStatusException> FromAsync(HttpResponseMessage resp)
    {
        ErrorDto? err = null;
        try { err = await resp.Content.ReadFromJsonAsync<ErrorDto>(Json.Options); } catch { }
        var retry = resp.Headers.RetryAfter?.Delta;
        return new PeerStatusException(resp.StatusCode, err?.Error, err?.Message, retry);
    }
}

/// <summary>
/// Disk cache of the video bytes being watched from other PCs (or passed on as a bridge, or received by multicast),
/// so seeking back and reading ahead don't fetch the same bytes over the network twice. It holds a video only while
/// it is in use: the player's closing lets it go at once (see <see cref="ReadAhead"/>), and anything nobody read for
/// 10 minutes goes too (so also what an older Ocean, or a crash, left behind).
/// <para>
/// Each video is a sparse file filled in 1 MB blocks as they arrive, plus a small map of which blocks are present.
/// A request is answered from cached blocks where possible; missing runs are fetched from the owner (and stored
/// when <c>fill</c> is set). Entries are keyed by node, item, size and modification time, so a changed file never
/// serves stale bytes. The least recently used videos are evicted beyond the size set in Settings.
/// </para>
/// </summary>
public sealed class StreamCache
{
    public const int BlockSize = 1 << 20;
    private const int PersistEvery = 32; // blocks

    // A transfer from the owner that breaks (a network hiccup, a reverse link reconnecting, another bridge, the
    // owner's Ocean restarting) is picked up again from the byte where it stopped, so the player only sees a pause.
    // Before, the player's connection was cut and it showed "this video can't be played".
    private static readonly int[] ResumeWaitsMs = { 500, 1500, 3000, 6000 };
    /// <summary>No byte from the owner for this long: the transfer is taken as broken (a PC that went to sleep never says so).</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);
    /// <summary>Going on is given up this long after the first interruption (the owner really left).</summary>
    private static readonly TimeSpan ResumeBudget = TimeSpan.FromSeconds(25);

    private readonly PeerService _peers;
    private readonly ConfigStore _config;
    private readonly ILogger<StreamCache> _log;
    private readonly string _dir;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(); // everything on disk (open or not)
    private readonly Timer _expire;

    public StreamCache(PeerService peers, ConfigStore config, ILogger<StreamCache> log)
    {
        _peers = peers; _config = config; _log = log;
        _dir = Path.Combine(OceanDefaults.DataDir, "cache", "streams");
        Directory.CreateDirectory(_dir);
        LoadIndex();
        _config.Changed += _ => { if (UsedBytes > Capacity) Evict(); };
        // at the start nothing is in use (everything left goes); then every minute what nobody read for 10 minutes
        try { Expire(all: true); } catch { }
        _expire = new Timer(_ => { try { Expire(all: false); } catch { } }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public long Capacity => Math.Max(0, _config.Current.StreamCacheGB) * 1024L * 1024 * 1024;
    public bool Enabled => Capacity > 0;

    public long UsedBytes { get { lock (_lock) return _entries.Values.Sum(e => e.Bytes); } }

    /// <summary>A video is being streamed through the cache right now (watched here, or passed on as a bridge).</summary>
    public bool InUse { get { lock (_lock) return _entries.Values.Any(e => e.Refs > 0); } }

    // ------------------------------------------------------------------ reading ahead (playback)

    /// <summary>
    /// A video being read ahead of the player (see <see cref="ReadAhead"/>): the blocks it is fetching right now. The
    /// player's own requests wait a moment for those instead of fetching them a second time, and otherwise fetch one
    /// block at a time (the read-ahead brings the rest).
    /// </summary>
    public sealed class AheadMark
    {
        public long FetchingFrom = -1, FetchingTo = -1;
        public bool Fetching(long block) => block * BlockSize >= Interlocked.Read(ref FetchingFrom) && block * BlockSize <= Interlocked.Read(ref FetchingTo);
    }

    private readonly Dictionary<string, AheadMark> _aheads = new();

    public void SetAhead(string peerId, ItemDto item, AheadMark? mark)
    {
        lock (_lock) { if (mark is null) _aheads.Remove(Key(peerId, item)); else _aheads[Key(peerId, item)] = mark; }
    }

    /// <summary>The parts of a video in the cache: byte runs (from, to, inclusive), in order.</summary>
    public List<(long From, long To)> Cached(string peerId, ItemDto item)
    {
        var runs = new List<(long, long)>();
        Entry? e;
        lock (_lock) _entries.TryGetValue(Key(peerId, item), out e);
        if (e is null) return runs;
        var blocks = (int)((item.Size + BlockSize - 1) / BlockSize);
        for (var b = 0; b < blocks; b++)
        {
            if (!e.Has(b)) continue;
            var start = b;
            while (b + 1 < blocks && e.Has(b + 1)) b++;
            runs.Add(((long)start * BlockSize, e.BlockEnd(b)));
        }
        return runs;
    }

    /// <summary>A video nobody read for this long leaves the cache (the player closed long ago, a bridge's viewers left...).</summary>
    public static readonly TimeSpan KeepUnused = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Keeps only [<paramref name="keepFrom"/>, <paramref name="keepTo"/>] of a video in the cache: the blocks outside
    /// leave its map and their disk space is given back (the sparse file's range zeroed, which frees it). The bytes it
    /// let go of.
    /// </summary>
    public long Trim(string peerId, ItemDto item, long keepFrom, long keepTo)
    {
        Entry? e;
        lock (_lock) _entries.TryGetValue(Key(peerId, item), out e);
        if (e is null) return 0;
        var blocks = (int)((item.Size + BlockSize - 1) / BlockSize);
        int first = (int)(Math.Max(0, keepFrom) / BlockSize), last = (int)(Math.Max(0, keepTo) / BlockSize);
        var gone = Enumerable.Range(0, blocks).Where(b => (b < first || b > last) && e.Unmark(b)).ToList();
        if (gone.Count == 0) return 0;
        try
        {
            using var fs = new FileStream(e.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            for (var i = 0; i < gone.Count; )
            {
                var j = i;
                while (j + 1 < gone.Count && gone[j + 1] == gone[j] + 1) j++;
                ZeroRange(fs.SafeFileHandle, (long)gone[i] * BlockSize, e.BlockEnd(gone[j]) + 1);
                i = j + 1;
            }
        }
        catch (Exception ex) { _log.LogDebug("stream cache: trimming {Key}: {Msg}", e.Key, ex.Message); }
        Save(e);
        return gone.Sum(b => e.BlockEnd(b) - (long)b * BlockSize + 1);
    }

    /// <summary>A video is still open in the player (a long pause): it doesn't count as unused.</summary>
    public void Keep(string peerId, ItemDto item)
    {
        lock (_lock) if (_entries.TryGetValue(Key(peerId, item), out var e)) e.LastAccess = DateTime.UtcNow;
    }

    private void Expire(bool all)
    {
        List<Entry> old;
        lock (_lock) old = _entries.Values.Where(e => e.Refs == 0 && (all || DateTime.UtcNow - e.LastAccess > KeepUnused)).ToList();
        foreach (var e in old) Delete(e);
        if (old.Count > 0) _log.LogInformation("stream cache: {Count} video(s) no longer in use removed ({MB:0} MB)", old.Count, old.Sum(e => e.Bytes) / (1024.0 * 1024));
    }

    /// <summary>The first byte from <paramref name="from"/> to <paramref name="to"/> that isn't in the cache (block start), or null.</summary>
    public long? FirstMissing(string peerId, ItemDto item, long from, long to)
    {
        Entry? e;
        lock (_lock) _entries.TryGetValue(Key(peerId, item), out e);
        to = Math.Min(to, item.Size - 1);
        for (var b = (int)(from / BlockSize); (long)b * BlockSize <= to; b++)
            if (e is null || !e.Has(b)) return (long)b * BlockSize;
        return null;
    }

    // ------------------------------------------------------------------ external feeds (multicast)

    private readonly Dictionary<string, ExternalFeed> _feeds = new();

    /// <summary>Lets a multicast receiver write a video's bytes straight into its cache entry (see <see cref="ExternalFeed"/>).</summary>
    public ExternalFeed? OpenFeed(string peerId, ItemDto item)
    {
        if (!Enabled) return null;
        var entry = Open(Key(peerId, item), item.Size, create: true);
        if (entry is null) return null;
        try
        {
            var feed = new ExternalFeed(this, entry);
            lock (_lock) _feeds[entry.Key] = feed;
            return feed;
        }
        catch (Exception ex) { Close(entry); _log.LogDebug(ex, "stream cache: feed"); return null; }
    }

    /// <summary>
    /// Bytes arriving out of band (a multicast) for one video. Writes land in the sparse file; a block counts as cached
    /// once every byte of it arrived. <see cref="HighWater"/> is the furthest byte written, which tells a reader
    /// whether a missing block is still on its way or was lost.
    /// </summary>
    public sealed class ExternalFeed : IDisposable
    {
        private readonly StreamCache _owner;
        private readonly Entry _entry;
        private readonly SafeFileHandle _file;
        private readonly Dictionary<int, List<(long Start, long End)>> _partial = new();
        private readonly object _lock = new();
        private int _closed;

        internal ExternalFeed(StreamCache owner, Entry entry)
        {
            _owner = owner; _entry = entry;
            _file = File.OpenHandle(entry.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        }

        public long HighWater { get; private set; }
        public bool Closed => Volatile.Read(ref _closed) == 1;

        /// <summary>
        /// Due from the feed within seconds (just ahead of what has arrived, and not passed by more than a block), so a
        /// reader should wait for it rather than fetch it; blocks far ahead or already passed are fetched directly.
        /// </summary>
        public bool ExpectedSoon(int block) => !Closed && _entry.BlockEnd(block) >= HighWater - BlockSize && (long)block * BlockSize <= HighWater + 3 * BlockSize;

        public void Write(long offset, ReadOnlySpan<byte> data)
        {
            if (Closed || data.Length == 0 || offset < 0 || offset + data.Length > _entry.Size) return;
            lock (_lock)
            {
                if (Closed) return;
                RandomAccess.Write(_file, data, offset);
                if (offset + data.Length > HighWater) HighWater = offset + data.Length;
                var pos = offset; var end = offset + data.Length - 1;
                while (pos <= end) // a packet may straddle two blocks
                {
                    var b = (int)(pos / BlockSize);
                    var blockEnd = _entry.BlockEnd(b);
                    var pieceEnd = Math.Min(end, blockEnd);
                    if (!_entry.Has(b)) Cover(b, pos, pieceEnd, blockEnd);
                    pos = pieceEnd + 1;
                }
            }
        }

        private void Cover(int b, long start, long end, long blockEnd)
        {
            if (!_partial.TryGetValue(b, out var ranges)) _partial[b] = ranges = new List<(long, long)>();
            ranges.Add((start, end));
            ranges.Sort((x, y) => x.Start.CompareTo(y.Start));
            var merged = new List<(long Start, long End)>();
            foreach (var r in ranges)
            {
                if (merged.Count > 0 && r.Start <= merged[^1].End + 1) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, r.End));
                else merged.Add(r);
            }
            _partial[b] = merged;
            if (merged.Count == 1 && merged[0].Start <= (long)b * BlockSize && merged[0].End >= blockEnd)
            {
                _partial.Remove(b);
                if (_entry.Mark(b) % PersistEvery == 0) _owner.Save(_entry);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 1) return;
            lock (_lock) _file.Dispose();
            lock (_owner._lock) _owner._feeds.Remove(_entry.Key);
            _owner.Close(_entry); // saves the block map
        }
    }

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// Writes bytes <paramref name="from"/>..<paramref name="to"/> (inclusive) of a video to <paramref name="dest"/>:
    /// cached blocks from disk, the rest from the owner. With <paramref name="fill"/> the fetched blocks are kept.
    /// Throws <see cref="PeerStatusException"/> when the owner refuses (nothing written to dest in that case if the
    /// very first bytes had to come from it).
    /// </summary>
    /// <param name="ahead">The read-ahead itself (it doesn't wait for its own blocks).</param>
    /// <summary>
    /// Reads a video ahead of its player the way a browser does: one request from <paramref name="from"/> on, read
    /// only as far as <paramref name="limit"/> allows (it is asked before every piece, with how far it got), so the
    /// bytes come at the video's own pace; at the limit it simply stops reading (the connection waits, the sender
    /// with it) and goes on as the limit moves. It ends at the next part already here, at the end of the file,
    /// when <paramref name="limit"/> says -1 (a seek: start again elsewhere), or after 20 s at the limit (a pause:
    /// the connection is let go, the next read opens another). Returns how far it got. The blocks it is about to
    /// read are marked, so the player's own requests wait for them instead of fetching them a second time.
    /// </summary>
    public async Task<long> FollowAsync(string peerId, ItemDto item, long from, Func<long, long> limit, AheadMark mark, CancellationToken ct)
    {
        var size = item.Size;
        if (!Enabled || from >= size) return from;
        var entry = Open(Key(peerId, item), size, create: true);
        if (entry is null) return from;
        var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var p = from / BlockSize * BlockSize; // (whole blocks, so they can be marked complete)
        try
        {
            using var file = File.OpenHandle(entry.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
            var blocks = (int)((size + BlockSize - 1) / BlockSize);
            var b0 = (int)(p / BlockSize);
            var k = b0;
            while (k < blocks && !entry.Has(k)) k++;
            var end = Math.Min(size - 1, (long)k * BlockSize - 1);
            if (end < p) return p;
            using var resp = await _peers.OpenStreamAsync(peerId, item.Id, $"bytes={p}-{end}", ct);
            if (resp.StatusCode != HttpStatusCode.PartialContent || resp.Content.Headers.ContentRange is not { From: { } start } || start != p)
            {
                if (resp.IsSuccessStatusCode) throw new IOException("The other PC ignored the requested range");
                throw await PeerStatusException.FromAsync(resp);
            }
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            var nextMark = b0;
            var waitingSince = DateTime.MinValue;
            while (p <= end)
            {
                var allowed = limit(p);
                if (allowed < 0) break;                                   // a seek: elsewhere now
                Interlocked.Exchange(ref mark.FetchingFrom, p);
                Interlocked.Exchange(ref mark.FetchingTo, Math.Min(end, Math.Max(p, allowed)));
                if (p > allowed)
                {
                    // far enough ahead: don't read (the sender waits), a moment at a time; a long pause lets it go
                    if (waitingSince == DateTime.MinValue) waitingSince = DateTime.UtcNow;
                    else if (DateTime.UtcNow - waitingSince > TimeSpan.FromSeconds(20)) break;
                    await Task.Delay(100, ct);
                    continue;
                }
                waitingSince = DateTime.MinValue;
                var want = (int)Math.Min(buf.Length, end - p + 1);
                int r;
                using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    stall.CancelAfter(StallTimeout);
                    try { r = await src.ReadAsync(buf.AsMemory(0, want), stall.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException($"Nothing from the other PC for {StallTimeout.TotalSeconds:0} s"); }
                }
                if (r <= 0) throw new IOException("The other PC stopped sending");
                await RandomAccess.WriteAsync(file, buf.AsMemory(0, r), p, ct);
                while (nextMark < k && entry.BlockEnd(nextMark) <= p + r - 1)
                {
                    if (entry.Mark(nextMark) % PersistEvery == 0) Save(entry);
                    nextMark++;
                }
                p += r;
            }
            return Math.Min(p, (long)nextMark * BlockSize); // (what is marked complete)
        }
        finally
        {
            Interlocked.Exchange(ref mark.FetchingFrom, -1); Interlocked.Exchange(ref mark.FetchingTo, -1);
            ArrayPool<byte>.Shared.Return(buf);
            Close(entry);
        }
    }

    public async Task CopyAsync(string peerId, ItemDto item, long from, long to, Stream dest, bool fill, bool download, CancellationToken ct, bool ahead = false)
    {
        var size = item.Size;
        if (size <= 0 || from > to || to >= size) throw new ArgumentOutOfRangeException(nameof(from));
        fill &= Enabled;
        var entry = Open(Key(peerId, item), size, create: fill);
        var buf = ArrayPool<byte>.Shared.Rent(256 * 1024);
        SafeFileHandle? file = null;
        try
        {
            if (entry is not null)
                file = File.OpenHandle(entry.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
            var pos = from;
            while (pos <= to)
            {
                var b = (int)(pos / BlockSize);
                if (entry is not null && entry.Has(b))
                {
                    // cached: straight from disk
                    var blockEnd = Math.Min(entry.BlockEnd(b), to);
                    while (pos <= blockEnd)
                    {
                        var n = (int)Math.Min(buf.Length, blockEnd - pos + 1);
                        var r = await RandomAccess.ReadAsync(file!, buf.AsMemory(0, n), pos, ct);
                        if (r <= 0) throw new IOException("Cache file is shorter than expected");
                        await dest.WriteAsync(buf.AsMemory(0, r), ct);
                        pos += r;
                    }
                    continue;
                }

                // missing run: up to the next cached block (or the end of the request)
                var last = (int)(to / BlockSize);
                var k = b;
                while (k <= last && !(entry?.Has(k) ?? false)) k++;
                // a multicast feed is filling this video: wait a moment for a block the sender is about to send, and
                // otherwise fetch just one block (the rest keeps arriving on its own)
                ExternalFeed? feed = null;
                if (entry is not null) lock (_lock) _feeds.TryGetValue(entry.Key, out feed);
                if (feed is not null && entry is not null)
                {
                    if (feed.ExpectedSoon(b))
                    {
                        for (var waited = 0; waited < 15 && !entry.Has(b) && !feed.Closed; waited++) await Task.Delay(100, ct); // 1.5 s at most
                        if (entry.Has(b)) continue;
                    }
                    k = Math.Min(k, b + 1);
                }
                // being read ahead: a block it is fetching now comes in a moment (wait for it, 3 s at most); otherwise
                // fetch this one block only, the read-ahead brings what follows
                AheadMark? mark = null;
                if (!ahead && entry is not null) lock (_lock) _aheads.TryGetValue(entry.Key, out mark);
                if (mark is not null && entry is not null)
                {
                    if (mark.Fetching(b))
                    {
                        for (var waited = 0; waited < 60 && !entry.Has(b) && mark.Fetching(b); waited++) await Task.Delay(50, ct);
                        if (entry.Has(b)) continue;
                    }
                    k = Math.Min(k, b + 1);
                }
                var runEnd = Math.Min(to, (long)k * BlockSize - 1);
                // when storing, fetch whole blocks so they can be marked complete
                var keep = fill && entry is not null;
                var fetchStart = keep ? (long)b * BlockSize : pos;
                var fetchEnd = keep ? Math.Min(size - 1, (long)k * BlockSize - 1) : runEnd;

                var p = fetchStart;
                var nextMark = b;
                DateTime? firstFailure = null;
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        using var resp = await _peers.OpenStreamAsync(peerId, item.Id, $"bytes={p}-{fetchEnd}", ct, download);
                        if (resp.StatusCode != HttpStatusCode.PartialContent
                            || resp.Content.Headers.ContentRange is not { From: { } start } || start != p)
                        {
                            if (resp.IsSuccessStatusCode) throw new IOException("The other PC ignored the requested range");
                            throw await PeerStatusException.FromAsync(resp);
                        }
                        await using var src = await resp.Content.ReadAsStreamAsync(ct);
                        if (attempt > 0) _log.LogInformation("stream of {Item}: going on from byte {Pos} (try {Try})", item.Name, p, attempt + 1);
                        while (p <= fetchEnd)
                        {
                            var want = (int)Math.Min(buf.Length, fetchEnd - p + 1);
                            int r;
                            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
                            {
                                stall.CancelAfter(StallTimeout);
                                try { r = await src.ReadAsync(buf.AsMemory(0, want), stall.Token); }
                                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                                {
                                    throw new IOException($"Nothing from the other PC for {StallTimeout.TotalSeconds:0} s");
                                }
                            }
                            if (r <= 0) throw new IOException("The other PC stopped sending");
                            if (keep)
                            {
                                await RandomAccess.WriteAsync(file!, buf.AsMemory(0, r), p, ct);
                                while (nextMark < k && entry!.BlockEnd(nextMark) <= p + r - 1)
                                {
                                    if (entry.Mark(nextMark) % PersistEvery == 0) Save(entry);
                                    nextMark++;
                                }
                            }
                            // the part of this chunk the caller asked for
                            var s = Math.Max(p, pos);
                            var e = Math.Min(p + r - 1, runEnd);
                            if (s <= e)
                            {
                                await dest.WriteAsync(buf.AsMemory((int)(s - p), (int)(e - s + 1)), ct);
                                pos = e + 1;
                            }
                            p += r;
                        }
                        break; // this run is complete
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && attempt < ResumeWaitsMs.Length && Resumable(ex))
                    {
                        firstFailure ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - firstFailure > ResumeBudget) throw;
                        _log.LogInformation("stream of {Item} from {Peer} interrupted at byte {Pos} ({Why}): going on in {Wait} s",
                            item.Name, _peers.NameOf(peerId), p, ex.Message, ResumeWaitsMs[attempt] / 1000.0);
                        await Task.Delay(ResumeWaitsMs[attempt], ct);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
            file?.Dispose();
            if (entry is not null) Close(entry);
        }
    }

    /// <summary>Worth trying again: the connection broke or the owner was briefly unreachable or busy (not "locked", "gone").</summary>
    private static bool Resumable(Exception ex) => ex switch
    {
        PeerStatusException ps => ps.Status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        PeerUnavailableException or HttpRequestException or IOException => true,
        _ => false,
    };

    // ------------------------------------------------------------------ housekeeping

    /// <summary>Drops a video's cached bytes (e.g. it was downloaded: the copy on disk replaces them).</summary>
    public void Forget(string peerId, string itemId)
    {
        var prefix = KeyPrefix(peerId, itemId);
        List<Entry> victims;
        lock (_lock) victims = _entries.Values.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var e in victims) Delete(e);
    }

    /// <summary>Empties the cache (videos being played right now are removed when they are closed).</summary>
    public void Clear()
    {
        List<Entry> all;
        lock (_lock) all = _entries.Values.ToList();
        foreach (var e in all) Delete(e);
    }

    private void Evict()
    {
        var cap = Capacity;
        while (true)
        {
            Entry? victim;
            lock (_lock)
            {
                if (_entries.Values.Sum(e => e.Bytes) <= cap) return;
                victim = _entries.Values.Where(e => e.Refs == 0).OrderBy(e => e.LastAccess).FirstOrDefault();
            }
            if (victim is null) return; // everything left is in use
            Delete(victim);
        }
    }

    private void Delete(Entry e)
    {
        lock (_lock)
        {
            if (e.Refs > 0) { e.DeleteWhenClosed = true; return; }
            _entries.Remove(e.Key);
        }
        try { File.Delete(e.DataPath); } catch { }
        try { File.Delete(e.MapPath); } catch { }
    }

    private Entry? Open(string key, long size, bool create)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var e))
            {
                if (e.DeleteWhenClosed) return null; // being removed while still playing: don't reuse or recreate it now
                e.Refs++; e.LastAccess = DateTime.UtcNow;
                return e;
            }
            if (!create) return null;
            e = new Entry(key, Path.Combine(_dir, key + ".bin"), Path.Combine(_dir, key + ".map"), size) { Refs = 1, LastAccess = DateTime.UtcNow };
            try { CreateSparse(e.DataPath, size); }
            catch (Exception ex) { _log.LogDebug(ex, "stream cache: could not create {Key}", key); return null; }
            _entries[key] = e;
            return e;
        }
    }

    private void Close(Entry e)
    {
        bool delete;
        lock (_lock)
        {
            e.Refs--;
            e.LastAccess = DateTime.UtcNow;
            delete = e.Refs == 0 && e.DeleteWhenClosed;
        }
        if (delete) { Delete(e); return; }
        Save(e);
        Evict();
    }

    private void Save(Entry e)
    {
        try
        {
            var map = new MapFile { Size = e.Size, Have = e.Bits(), LastAccess = e.LastAccess };
            AtomicFile.Write(e.MapPath, Json.Serialize(map));
        }
        catch (Exception ex) { _log.LogDebug(ex, "stream cache: map save failed"); }
    }

    private void LoadIndex()
    {
        try
        {
            foreach (var map in Directory.EnumerateFiles(_dir, "*.map"))
            {
                var key = Path.GetFileNameWithoutExtension(map);
                var data = Path.Combine(_dir, key + ".bin");
                try
                {
                    var m = Json.Deserialize<MapFile>(File.ReadAllText(map));
                    if (m is null || !File.Exists(data) || new FileInfo(data).Length != m.Size) throw new InvalidDataException();
                    var e = new Entry(key, data, map, m.Size) { LastAccess = m.LastAccess };
                    e.Load(m.Have);
                    _entries[key] = e;
                }
                catch
                {
                    try { File.Delete(map); } catch { }
                    try { File.Delete(data); } catch { }
                }
            }
            // data without a map can't be trusted
            foreach (var data in Directory.EnumerateFiles(_dir, "*.bin"))
                if (!_entries.ContainsKey(Path.GetFileNameWithoutExtension(data))) try { File.Delete(data); } catch { }
            foreach (var tmp in Directory.EnumerateFiles(_dir, "*.tmp")) try { File.Delete(tmp); } catch { }
        }
        catch (Exception ex) { _log.LogWarning(ex, "stream cache: index load failed"); }
    }

    private static string KeyPrefix(string peerId, string itemId) => Safe(peerId[..Math.Min(16, peerId.Length)]) + "_" + Safe(itemId) + "_";
    private static string Key(string peerId, ItemDto item) => KeyPrefix(peerId, item.Id) + item.Size + "_" + item.ModifiedAt.UtcTicks;
    private static string Safe(string s) => new(s.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());

    // ---- sparse files: only the blocks actually written take disk space (NTFS)

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint returned, IntPtr overlapped);
    private const uint FsctlSetSparse = 0x000900C4;
    private const uint FsctlSetZeroData = 0x000980C8;

    /// <summary>Zeroes [from, to) of a sparse file: NTFS frees the space.</summary>
    private static void ZeroRange(SafeFileHandle file, long from, long to)
    {
        var buf = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.WriteInt64(buf, 0, from);
            Marshal.WriteInt64(buf, 8, to);
            DeviceIoControl(file, FsctlSetZeroData, buf, 16, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
    private static void CreateSparse(string path, long size)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        DeviceIoControl(fs.SafeFileHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        fs.SetLength(size);
    }

    private sealed class MapFile
    {
        public long Size { get; set; }
        public string Have { get; set; } = "";
        public DateTime LastAccess { get; set; }
    }

    internal sealed class Entry
    {
        private readonly bool[] _have;
        private int _count;

        public Entry(string key, string dataPath, string mapPath, long size)
        {
            Key = key; DataPath = dataPath; MapPath = mapPath; Size = size;
            _have = new bool[(int)((size + BlockSize - 1) / BlockSize)];
        }

        public string Key { get; }
        public string DataPath { get; }
        public string MapPath { get; }
        public long Size { get; }
        public int Refs { get; set; }
        public bool DeleteWhenClosed { get; set; }
        public DateTime LastAccess { get; set; }

        public long Bytes { get { lock (_have) return Math.Min(Size, (long)_count * BlockSize); } }
        public long BlockEnd(int b) => Math.Min(Size, (long)(b + 1) * BlockSize) - 1;
        public bool Has(int b) { lock (_have) return b >= 0 && b < _have.Length && _have[b]; }

        /// <summary>Marks a block present; returns how many are present now.</summary>
        /// <summary>Takes a block off the map; true when it was there.</summary>
        public bool Unmark(int b)
        {
            lock (_have)
            {
                if (b < 0 || b >= _have.Length || !_have[b]) return false;
                _have[b] = false; _count--;
                return true;
            }
        }

        public int Mark(int b)
        {
            lock (_have)
            {
                if (b >= 0 && b < _have.Length && !_have[b]) { _have[b] = true; _count++; }
                return _count;
            }
        }

        public string Bits()
        {
            lock (_have)
            {
                var bytes = new byte[(_have.Length + 7) / 8];
                for (var i = 0; i < _have.Length; i++) if (_have[i]) bytes[i >> 3] |= (byte)(1 << (i & 7));
                return Convert.ToBase64String(bytes);
            }
        }

        public void Load(string bits)
        {
            var bytes = Convert.FromBase64String(bits);
            lock (_have)
                for (var i = 0; i < _have.Length && (i >> 3) < bytes.Length; i++)
                    if ((bytes[i >> 3] & (1 << (i & 7))) != 0) { _have[i] = true; _count++; }
        }
    }
}
