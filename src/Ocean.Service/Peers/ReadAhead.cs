using Ocean.Core.Protocol;
using Ocean.Service.Downloads;

namespace Ocean.Service.Peers;

/// <summary>
/// Buffers a little ahead of the player, as a browser does with a video on the web: while a video from another PC is
/// open, about 10 s from the playhead on are fetched into the stream cache (its bit rate decides the bytes; at most
/// 128 MB), topped up once less than 7 s are left (also while paused, up to that much). A seek starts again from there. The player then reads from the
/// disk; its own requests wait for blocks being fetched instead of fetching them twice. The app tells where the
/// playhead is about once a second (and gets back what is loaded, for the seek bar). When the player closes (or
/// opens another video, or stops telling for 15 s), reading ahead stops and the video leaves the cache at once: the
/// cache only holds what is being watched. Nothing is read ahead with the stream cache off.
/// </summary>
public sealed class ReadAhead : IDisposable
{
    // a fixed time ahead of the playhead, whatever the video: its bytes follow from its bit rate
    private const double AheadSeconds = 10;
    private const long MinAhead = 1L * 1024 * 1024, MaxAhead = 128L * 1024 * 1024, UnknownRate = 8L * 1024 * 1024;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(15);
    /// <summary>What stays behind the playhead (seeking back that far is instant; further back comes again).</summary>
    private const double BehindSeconds = 60;
    private const long MinBehind = 8L * 1024 * 1024, MaxBehind = 256L * 1024 * 1024;

    private sealed class Session
    {
        public required string PeerId;
        public required ItemDto Item;
        public long At;
        public DateTime Touched = DateTime.UtcNow;
        /// <summary>
        /// Where the player really reads in the file (the bytes it is sent): reading ahead goes from there. A video's
        /// bytes don't follow its time evenly (a recording of a still screen, then a busy one), so a guess from the
        /// average bit rate can be minutes off, and was: the player fetched alone while the guessed part was loaded.
        /// </summary>
        public long PlayerAt = -1;
        public DateTime PlayerAtTime;
        /// <summary>Its pace here: bytes per second of video, measured from what the player went through (0: not yet).</summary>
        public double Rate;
        public readonly Queue<(double Sec, long Byte)> Samples = new();
        /// <summary>The playhead as last told (and when): a jump is a seek, after which the player's old place counts no more.</summary>
        public double LastSeconds = -1;
        public DateTime LastTold, SeekedAt = DateTime.MinValue;
        public readonly StreamCache.AheadMark Mark = new();
        public readonly CancellationTokenSource Cts = new();
    }

    private readonly PeerService _peers;
    private readonly StreamCache _cache;
    private readonly DownloadManager _downloads;
    private readonly ILogger<ReadAhead> _log;
    private readonly object _lock = new();
    private Session? _s;

    public ReadAhead(PeerService peers, StreamCache cache, DownloadManager downloads, ILogger<ReadAhead> log)
    {
        _peers = peers; _cache = cache; _downloads = downloads; _log = log;
    }

    /// <summary>The player is at <paramref name="seconds"/> in this video: read ahead from there; what is loaded now.</summary>
    public BufferDto Touch(string peerId, string itemId, double seconds)
    {
        var item = _peers.FindItem(peerId, itemId);
        if (item is not { Size: > 0 } || item.Lock is not null && !item.Unlocked) return new BufferDto();
        // on this PC already (my own copy, a finished download): all of it
        if (_peers.OwnCopyPath(item) is not null || _downloads.CompletedCopy(peerId, item.Id, item.Size) is not null)
            return new BufferDto { Size = item.Size, Ranges = new() { new[] { 0L, item.Size - 1 } }, Local = true };
        var at = Position(item, seconds);
        var rate = AverageRate(item);
        long? reference = null;
        if (_cache.Enabled)
        {
            Session? old = null, s;
            lock (_lock)
            {
                if (_s is { } cur && cur.PeerId == peerId && cur.Item.Id == item.Id && cur.Item.Size == item.Size && !cur.Cts.IsCancellationRequested) s = cur;
                else { old = _s; _s = s = new Session { PeerId = peerId, Item = item }; }
                var now = DateTime.UtcNow;
                s.Touched = now;
                // a seek: the time jumped, more than a few seconds away from both playing on and standing still
                // (paused, the time stays where it was: that is no seek, the player's place still counts)
                if (s.LastSeconds >= 0)
                {
                    var played = (now - s.LastTold).TotalSeconds;
                    var offPlaying = Math.Abs(seconds - (s.LastSeconds + played));
                    var offPaused = Math.Abs(seconds - s.LastSeconds);
                    if (Math.Min(offPlaying, offPaused) > 4) { s.SeekedAt = now; s.Samples.Clear(); }
                }
                s.LastSeconds = seconds; s.LastTold = now;
                if (s.PlayerAt >= 0 && now - s.PlayerAtTime < TimeSpan.FromSeconds(30) && s.PlayerAtTime > s.SeekedAt)
                {
                    // the player's own place in the file; and its pace here, from how far it went in the last seconds
                    at = Math.Min(s.PlayerAt, item.Size - 1); // (read to its end: its last byte)
                    if (s.Samples.Count > 0 && (seconds < s.Samples.Last().Sec || at < s.Samples.Last().Byte)) s.Samples.Clear(); // (a seek back)
                    s.Samples.Enqueue((seconds, at));
                    while (s.Samples.Count > 20) s.Samples.Dequeue();
                    // a line through the last seconds of (time, byte read): its slope is the video's pace here, and it
                    // says where the player is on average (it reads in bursts; the line doesn't jump with them)
                    if (Fit(s.Samples) is { } line) { s.Rate = line.Slope; reference = Math.Clamp((long)(line.At0 + line.Slope * seconds), 0, item.Size - 1); }
                }
                s.At = at;
                if (s.Rate > 0) rate = s.Rate;
            }
            if (old is not null) Stop(old);
            Start(s); // (once per session)
            _cache.Keep(peerId, item); // (while it is open, a long pause doesn't let it expire)
        }
        var ranges = _cache.Cached(peerId, item).Select(r => new[] { r.From, r.To }).ToList();
        // how far it is loaded beyond the player (on average: see the line above), in seconds of the video here
        var from = reference is { } r0 && r0 <= at ? r0 : at;
        var run = ranges.FirstOrDefault(r => r[0] <= from && r[1] >= from) ?? ranges.FirstOrDefault(r => r[0] <= at && r[1] >= at);
        var ahead = run is null ? 0 : run[1] - from + 1;
        // loaded to its very end: all the rest of it is here
        var seconds_ = run is not null && run[1] >= item.Size - 1 && item.DurationMs is > 0 ? Math.Max(0, item.DurationMs.Value / 1000.0 - seconds)
                     : rate > 0 ? ahead / rate : 0;
        return new BufferDto { Size = item.Size, Ranges = ranges, AheadSeconds = seconds_ };
    }

    /// <summary>The player was sent bytes of this video up to <paramref name="position"/>: reading ahead follows it.</summary>
    public void PlayerRead(string peerId, string itemId, long position)
    {
        lock (_lock)
        {
            if (_s is not { } s || s.PeerId != peerId || s.Item.Id != itemId) return;
            s.PlayerAt = position; s.PlayerAtTime = DateTime.UtcNow;
            Interlocked.Exchange(ref s.At, position);
        }
    }

    /// <summary>The straight line through (time, byte) points (least squares): null with too few or too short.</summary>
    private static (double At0, double Slope)? Fit(IEnumerable<(double Sec, long Byte)> points)
    {
        var p = points.ToList();
        if (p.Count < 4 || p[^1].Sec - p[0].Sec < 4) return null;
        double n = p.Count, sx = p.Sum(x => x.Sec), sy = p.Sum(x => (double)x.Byte), sxx = p.Sum(x => x.Sec * x.Sec), sxy = p.Sum(x => x.Sec * x.Byte);
        var d = n * sxx - sx * sx;
        if (d <= 0) return null;
        var slope = (n * sxy - sx * sy) / d;
        return slope > 0 ? ((sy - slope * sx) / n, slope) : null;
    }

    private static double AverageRate(ItemDto item) => item.DurationMs is > 0 ? item.Size * 1000.0 / item.DurationMs.Value : 0;

    /// <summary>The byte at a time in the video (its average bit rate: near enough for reading ahead).</summary>
    private static long Position(ItemDto item, double seconds)
        => item.DurationMs is > 0 ? Math.Clamp((long)(item.Size * (seconds * 1000 / item.DurationMs.Value)), 0, item.Size - 1) : 0;

    /// <summary>10 s of the video in bytes: at its pace where it plays (measured), else its average.</summary>
    private long Window(ItemDto item, double measured = 0)
    {
        var rate = measured > 0 ? measured : AverageRate(item);
        var want = rate > 0 ? (long)(rate * AheadSeconds) : UnknownRate; // (its length unknown: no bit rate to go by)
        // (never more than a tenth of the cache: what was watched before stays)
        return Math.Clamp(want, MinAhead, Math.Max(MinAhead, Math.Min(MaxAhead, _cache.Capacity / 10)));
    }

    private readonly HashSet<Session> _running = new();

    /// <summary>The player closed this video (or opened another): reading ahead stops and the video leaves the cache now.</summary>
    public void Close(string peerId, string itemId)
    {
        Session? s;
        lock (_lock) { s = _s is { } cur && cur.PeerId == peerId && cur.Item.Id == itemId ? cur : null; if (s is not null) _s = null; }
        if (s is not null) Stop(s);
        else if (_peers.FindItem(peerId, itemId) is { } item) Forget(peerId, item);
    }

    private void Forget(string peerId, ItemDto item)
    {
        var bytes = _cache.Cached(peerId, item).Sum(r => r.To - r.From + 1);
        _cache.Forget(peerId, item.Id); // (still read by something, a download or a bridge: when that ends)
        if (bytes > 0) _log.LogInformation("{Name} left the cache ({MB:0} MB)", item.Name, bytes / (1024.0 * 1024));
    }

    private void Start(Session s)
    {
        lock (_lock) { if (!_running.Add(s)) return; }
        _cache.SetAhead(s.PeerId, s.Item, s.Mark);
        _ = Task.Run(() => RunAsync(s));
    }

    private void Stop(Session s)
    {
        try { s.Cts.Cancel(); } catch { }
    }

    private async Task RunAsync(Session s)
    {
        var ct = s.Cts.Token;
        var item = s.Item;
        var window = Window(item);
        var fetched = 0L;
        // what stays of it while it plays: a minute behind the playhead and what is read ahead, never more than the
        // cache's size (the video being watched is in use: the cache's own clean-up can't touch it)
        var rate = item.DurationMs is > 0 ? item.Size * 1000.0 / item.DurationMs.Value : 0;
        var behind = Math.Clamp(rate > 0 ? (long)(rate * BehindSeconds) : 32L * 1024 * 1024, MinBehind, MaxBehind);
        behind = Math.Max(StreamCache.BlockSize, Math.Min(behind, _cache.Capacity - window * 2));
        var trimmedAt = DateTime.MinValue; var trimmed = 0L;
        // every few seconds: what is far behind the player (or far ahead, after a seek back) goes
        void TrimNow(long at)
        {
            if (DateTime.UtcNow - trimmedAt < TimeSpan.FromSeconds(5)) return;
            trimmedAt = DateTime.UtcNow;
            trimmed += _cache.Trim(s.PeerId, item, at - behind, at + Window(item, s.Rate) * 2 + StreamCache.BlockSize);
        }
        _log.LogInformation("reading ahead of the player: {Name} from {Peer} (about {MB} MB ahead)", item.Name, _peers.NameOf(s.PeerId), window / (1024 * 1024));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow - s.Touched > Idle) break;   // the player stopped telling: closed
                var at = Interlocked.Read(ref s.At);
                // (the video's pace where it plays now, once known)
                window = Window(item, s.Rate);
                TrimNow(at);
                // the first part not here within 10 s of where the player is: from there one request follows the player
                var next = _cache.FirstMissing(s.PeerId, item, at, at + window - 1);
                if (next is not { } from || !_peers.IsOnline(s.PeerId))
                {
                    try { await Task.Delay(300, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }
                try
                {
                    // read only as far as 10 s beyond the player, as it moves; a jump of the player elsewhere ends it
                    var startAt = at;
                    var reached = await _cache.FollowAsync(s.PeerId, item, from, p =>
                    {
                        var now = Interlocked.Read(ref s.At);
                        TrimNow(now); // (while it follows: the following can last the whole video)
                        if (now < startAt - StreamCache.BlockSize || now > p + Window(item, s.Rate)) return -1;
                        return now + Window(item, s.Rate) - 1;
                    }, s.Mark, ct);
                    fetched += Math.Max(0, reached - from);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (PeerStatusException ex) when (ex.Status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Gone)
                {
                    _log.LogInformation("reading ahead of {Name} stopped: {Why}", item.Name, ex.Message);
                    break;
                }
                catch (Exception ex)
                {
                    _log.LogDebug("reading ahead of {Name}: {Msg}", item.Name, ex.Message);
                    try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
                }
            }
        }
        finally
        {
            _cache.SetAhead(s.PeerId, item, null);
            lock (_lock) { _running.Remove(s); if (ReferenceEquals(_s, s)) _s = null; }
            s.Cts.Cancel();
            _log.LogInformation("reading ahead of {Name} ended ({MB:0} MB read ahead, {Trimmed:0} MB let go while playing)", item.Name, fetched / (1024.0 * 1024), trimmed / (1024.0 * 1024));
            // watched: the video leaves the cache (nothing of it is kept on this PC)
            Forget(s.PeerId, item);
        }
    }

    public void Dispose() { lock (_lock) if (_s is { } s) Stop(s); }
}
