using System.Diagnostics;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ocean.Core.Protocol;

namespace Ocean.App.ViewModels;

/// <summary>State of the in-app player overlay. Playback itself is driven by the PlayerView (MediaElement).</summary>
public partial class PlayerViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private ItemVm? _item;
    [ObservableProperty] private PeerVm? _peer;

    // ---- votes: thumbs up/down in the top bar; "watched to the end" reported once per video ----
    private bool _finishedReported;
    partial void OnItemChanged(ItemVm? oldValue, ItemVm? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= ItemChanged;
        if (newValue is not null) newValue.PropertyChanged += ItemChanged;
        RefreshVote();
    }
    private void ItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshVote();
    private void RefreshVote()
    {
        OnPropertyChanged(nameof(CanVote)); OnPropertyChanged(nameof(IsUp)); OnPropertyChanged(nameof(IsDown));
        OnPropertyChanged(nameof(LikeTip)); OnPropertyChanged(nameof(DislikeTip));
    }
    public bool CanVote => Item is { CanVote: true } && Peer is not null;
    public bool IsUp => Item?.IsUp == true;
    public bool IsDown => Item?.IsDown == true;
    public string LikeTip => (IsUp ? "Take back my like" : "Like") + (Item is { Up: > 0 } ? $"  ({Item.Up})" : "");
    public string DislikeTip => (IsDown ? "Take back my dislike" : "Dislike") + (Item is { Down: > 0 } ? $"  ({Item.Down})" : "");

    [RelayCommand] private Task VoteUp() => VoteAsync(1);
    [RelayCommand] private Task VoteDown() => VoteAsync(-1);
    private Task VoteAsync(int vote)
    {
        if (Item is null || Peer is null || !CanVote) return Task.CompletedTask;
        return _main.RateAsync(Peer, Item, Item.MyVote == vote ? 0 : vote, finished: false);
    }
    /// <summary>Downloading applies to another node's video, not to one of my own.</summary>
    public bool CanDownload => Peer is not null;
    partial void OnPeerChanged(PeerVm? value) => OnPropertyChanged(nameof(CanDownload));
    [ObservableProperty] private string? _url;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _subtitle = "";
    /// <summary>A song, not a video: the player shows its cover (or a note) where the picture would be.</summary>
    [ObservableProperty] private bool _isAudio;
    /// <summary>A song's cover (its preview), when it has one.</summary>
    [ObservableProperty] private System.Windows.Media.Imaging.BitmapImage? _cover;
    public bool HasCover => Cover is not null;
    partial void OnCoverChanged(System.Windows.Media.Imaging.BitmapImage? value) => OnPropertyChanged(nameof(HasCover));
    private System.ComponentModel.PropertyChangedEventHandler? _coverWatch;
    private object? _coverFrom;

    /// <summary>A song's cover: its preview now, or when it comes.</summary>
    private void TakeCover(System.ComponentModel.INotifyPropertyChanged? from, Func<System.Windows.Media.Imaging.BitmapImage?> get)
    {
        if (_coverFrom is System.ComponentModel.INotifyPropertyChanged old && _coverWatch is not null) old.PropertyChanged -= _coverWatch;
        _coverFrom = from; _coverWatch = null;
        Cover = IsAudio ? get() : null;
        if (!IsAudio || from is null) return;
        _coverWatch = (_, e) => { if (e.PropertyName is "Thumb" or "HasThumb" or "" && ReferenceEquals(_coverFrom, from)) Cover = get(); };
        from.PropertyChanged += _coverWatch;
    }
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private double _volume = 0.8;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isFullscreen;

    // ---- notes of the video playing, in a panel beside it (N)
    [ObservableProperty] private NotesViewModel? _notes;
    [ObservableProperty] private bool _notesOpen;
    public int NoteCount => Notes?.Count ?? 0;
    public string NotesButtonText => NoteCount > 0 ? NoteCount.ToString() : "";
    public string NotesTip => NoteCount == 0 ? "Notes: leave one, at this moment of the video (N)" : $"{NoteCount} note{(NoteCount == 1 ? "" : "s")} (N)";
    [RelayCommand] private void ToggleNotes() { if (Notes is not null) NotesOpen = !NotesOpen; }
    partial void OnNotesChanged(NotesViewModel? oldValue, NotesViewModel? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnNotesCount;
        if (newValue is not null) newValue.PropertyChanged += OnNotesCount;
        OnNotesCount(null, new System.ComponentModel.PropertyChangedEventArgs(nameof(NotesViewModel.Count)));
    }
    private void OnNotesCount(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NotesViewModel.Count)) return;
        OnPropertyChanged(nameof(NoteCount)); OnPropertyChanged(nameof(NotesButtonText)); OnPropertyChanged(nameof(NotesTip));
    }

    // ---- picture in picture: the video in a small window of its own, Ocean stays usable behind it
    /// <summary>The video plays in the small window (PipWindow) instead of over the main window.</summary>
    [ObservableProperty] private bool _isPip;
    /// <summary>The small window stays on top of all others, and on every virtual desktop.</summary>
    [ObservableProperty] private bool _pipPinned = true;
    /// <summary>The player covers the main window (open and not in its small window).</summary>
    public bool ShowInWindow => IsOpen && !IsPip;
    partial void OnIsOpenChanged(bool value)
    {
        if (!value) { IsPip = false; _bufferTick?.Stop(); Buffered = Array.Empty<(double, double)>(); BufferText = ""; LetGo(); }
        OnPropertyChanged(nameof(ShowInWindow));
    }
    partial void OnIsPipChanged(bool value) { if (value) IsFullscreen = false; OnPropertyChanged(nameof(ShowInWindow)); }
    [RelayCommand] private void TogglePip() { if (IsOpen) IsPip = !IsPip; }
    [RelayCommand] private void TogglePin() => PipPinned = !PipPinned;
    [ObservableProperty] private string? _error;
    /// <summary>
    /// The error came in the middle of a video that was playing (and opening it again where it was didn't help): the
    /// stream stopped, the video itself is fine. The page says so and offers to try again from <see cref="RetryAt"/>,
    /// instead of blaming the codecs.
    /// </summary>
    [ObservableProperty] private bool _streamLost;
    public double RetryAt { get; set; }
    public string ErrorTitle => StreamLost ? "Playback stopped" : "This video can't be played in the built-in player";
    public string ErrorDetail => !StreamLost ? Error ?? ""
        : Peer is { } p
            ? p.Online ? $"The video stopped coming from {p.Label}. Ocean tried to continue a few times. It may be busy or its network may have dropped for a moment."
                       : $"{p.Label} went offline. Try again when it's back."
            : "The video stopped playing. Ocean tried to continue a few times.";
    partial void OnErrorChanged(string? value) { if (value is null) StreamLost = false; OnPropertyChanged(nameof(ErrorDetail)); }
    partial void OnStreamLostChanged(bool value) { OnPropertyChanged(nameof(ErrorTitle)); OnPropertyChanged(nameof(ErrorDetail)); }

    /// <summary>"Try again" after the stream stopped: open the same video again where it stopped.</summary>
    [RelayCommand]
    private void Retry()
    {
        if (Url is null) return;
        StartAt = RetryAt; QuietStart = true;
        Error = null;
        Generation++;
    }
    [ObservableProperty] private int _generation;
    /// <summary>The next (re)open keeps quiet about resuming (switching between the original and the lighter copy).</summary>
    public bool QuietStart { get; set; }

    // ---- multicast ---------------------------------------------------------------------------
    // Host: this player drives everyone who joined (its position goes to the service every second and at once on
    // play/pause/seek). Follower: the view keeps the player in step with the host, a little behind; controls are locked.

    public enum CastRoles { None, Host, Follower }
    [ObservableProperty] private CastRoles _castRole;
    [ObservableProperty] private string _castBanner = "";
    /// <summary>The longer explanation behind the banner (tooltip).</summary>
    [ObservableProperty] private string _castBannerTip = "";
    [ObservableProperty] private bool _castBannerVisible;
    [ObservableProperty] private bool _controlsLocked;
    [ObservableProperty] private int _castViewers;
    public bool IsCastHost => CastRole == CastRoles.Host;
    public bool IsCastFollower => CastRole == CastRoles.Follower;
    /// <summary>
    /// Speed and A-B repeat belong to one player alone: in a multicast everyone watches the same moment at normal speed
    /// (the multicast carries the host's position, not a speed), so neither the host nor a viewer can change them.
    /// </summary>
    public bool CanChangePace => CastRole == CastRoles.None;
    public const string PaceLockedNote = "Normal speed, no repeat during a multicast";
    partial void OnCastRoleChanged(CastRoles value)
    {
        if (value != CastRoles.None) { Speed = 1.0; ClearLoop(); }
        OnPropertyChanged(nameof(IsCastHost)); OnPropertyChanged(nameof(IsCastFollower)); OnPropertyChanged(nameof(CanChangePace));
        UpdateCastBanner();
    }
    private int _castMulticast;
    private bool _multicastWorking = true;
    private string _hostName = "";
    private long _lastReportMs;

    /// <summary>Follower: where the host was at <see cref="FollowReceivedMs"/> (this PC's clock).</summary>
    public bool FollowValid { get; private set; }
    public double FollowPosition { get; private set; }
    public bool FollowPlaying { get; private set; }
    public long FollowReceivedMs { get; private set; }
    /// <summary>Where this player should be now: the host's position carried forward, 1.5 s behind so the data is here.</summary>
    public double FollowTarget() => FollowPlaying ? FollowPosition + (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - FollowReceivedMs) / 1000.0 - 1.5 : FollowPosition;

    public void BeginHost(MyCastDto st) { CastRole = CastRoles.Host; ControlsLocked = false; _lastReportMs = 0; HostUpdate(st); }

    public void HostUpdate(MyCastDto st)
    {
        if (CastRole != CastRoles.Host) return;
        CastViewers = st.Viewers; _castMulticast = st.ViewersMulticast;
        UpdateCastBanner();
    }

    /// <summary>The multicast being followed: to join it again when this PC's service came back (an update, a restart).</summary>
    public string? FollowPeerId { get; private set; }
    public string? FollowSessionId { get; private set; }

    public void BeginFollow(CastViewDto v)
    {
        FollowPeerId = v.PeerId; FollowSessionId = v.SessionId;
        CastRole = CastRoles.Follower; ControlsLocked = true; _hostName = v.HostName;
        FollowUpdate(v);
    }

    public void FollowUpdate(CastViewDto v)
    {
        if (CastRole != CastRoles.Follower) return;
        // News about another session is not about this one: "left the previous multicast" can arrive just after
        // joining this one, and would otherwise end it at once ("... ended the multicast").
        if (!string.Equals(v.SessionId, FollowSessionId, StringComparison.Ordinal)) return;
        if (v.Ended || !v.Active)
        {
            EndCast();
            Notice = $"{(string.IsNullOrEmpty(v.HostName) ? _hostName : v.HostName)} ended the multicast";
            return;
        }
        FollowPosition = v.Position; FollowPlaying = v.Playing; FollowReceivedMs = v.ReceivedAtMs; FollowValid = true;
        CastViewers = v.Viewers; _multicastWorking = v.MulticastWorking; _hostName = v.HostName;
        UpdateCastBanner();
    }

    public void EndCast() { CastRole = CastRoles.None; ControlsLocked = false; FollowValid = false; }
    public void EndCastIf(CastRoles role) { if (CastRole == role) { EndCast(); Notice = "Multicast ended"; } }

    /// <summary>Host: the view reports where it is (every second, and at once on play/pause/seek).</summary>
    public void ReportHost(double position, bool playing, bool force)
    {
        if (CastRole != CastRoles.Host) return;
        var now = Environment.TickCount64;
        if (!force && now - _lastReportMs < 1000) return;
        _lastReportMs = now;
        _ = _main.Api.PostAsync("/api/cast/state", new CastHostStateDto { Position = position, Playing = playing });
    }

    private void UpdateCastBanner()
    {
        var direct = CastViewers - _castMulticast;
        var text = CastRole switch
        {
            CastRoles.Host => CastViewers == 0 ? "Multicasting · waiting for viewers"
                : $"Multicasting · {CastViewers} watching" + (direct > 0 ? $" ({direct} direct)" : ""),
            CastRoles.Follower => $"Watching with {_hostName} · {CastViewers} watching" + (_multicastWorking ? "" : " · direct"),
            _ => "",
        };
        CastBannerTip = CastRole switch
        {
            CastRoles.Host => "Everyone who joined follows your play, pause and seek. Closing the player asks whether to keep it running without you."
                + (direct > 0 ? $" {direct} of them get the video by a direct stream from you, because the multicast doesn't reach their PC (often Wi-Fi or another network segment)." : ""),
            CastRoles.Follower => "The host controls play, pause and seek."
                + (_multicastWorking ? "" : " The multicast doesn't reach this PC (often Wi-Fi, another network segment or a VPN), so the video comes by a direct stream from the host: you still watch in step, without the bandwidth saving."),
            _ => "",
        };
        CastBanner = text;
        CastBannerVisible = text.Length > 0;
    }

    [RelayCommand] private Task StopCast() => _main.StopCastAsync();
    [RelayCommand] private Task LeaveCast() => _main.LeaveCastAsync("Leave");

    /// <summary>
    /// Opening another video while in a multicast leaves it: a follower leaves, a host lets it run on without the
    /// player (it ends when the video does; My shares can stop it or bring the player back).
    /// </summary>
    private void LeaveCastForNewVideo(bool keepHost = false, string why = "another video was opened")
    {
        if (CastRole == CastRoles.Host) { if (keepHost) return; _ = _main.DetachCastAsync(notify: true); }
        else if (CastRole == CastRoles.Follower) _ = _main.LeaveCastAsync(why);
        EndCast();
    }

    /// <summary>
    /// Closing the player while hosting: everyone can keep watching without it. Returns false when the user cancels.
    /// </summary>
    private async Task<bool> SettleCastForCloseAsync()
    {
        if (CastRole != CastRoles.Host) return true;
        var who = CastViewers == 0 ? "No one has joined yet." : $"{CastViewers} PC{(CastViewers == 1 ? " is" : "s are")} watching.";
        var choice = await _main.Dialogs.ChooseAsync("Keep multicasting?",
            $"“{Title}” is being multicast. {who} It can go on without your player: everyone keeps watching until the video ends, "
            + "and you can take it back or stop it from My shares.",
            "Keep it running", "Stop for everyone", altDanger: true);
        if (choice == 0) return false;
        if (choice == 2) await _main.StopCastAsync(); else await _main.DetachCastAsync(notify: false);
        EndCast();
        return true;
    }

    /// <summary>The window goes to the tray: close the player without questions (a hosted multicast runs on).</summary>
    public void CloseForHide()
    {
        if (!IsOpen || IsPip) return; // the small window plays on while Ocean is in the tray
        LeaveCastForNewVideo(why: "the window was closed to the tray");
        EndLight();
        IsOpen = false; IsFullscreen = false; IsPlaying = false;
        Url = null; Item = null;
    }

    public PlayerViewModel(MainViewModel main)
    {
        _main = main;
        _bufferTick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _bufferTick.Tick += async (_, _) => await TellBufferAsync();
    }

    // ---- what is loaded ahead (as a browser shows on the seek bar): the service reads ahead from the playhead
    private readonly System.Windows.Threading.DispatcherTimer _bufferTick;
    private bool _bufferBusy;
    /// <summary>The parts of the video loaded here, as fractions of it (start, end), for the seek bar.</summary>
    [ObservableProperty] private IReadOnlyList<(double From, double To)> _buffered = Array.Empty<(double, double)>();
    /// <summary>"Loaded 1:52 ahead" (empty when nothing is read ahead).</summary>
    [ObservableProperty] private string _bufferText = "";

    /// <summary>The item id of the stream playing (another PC's video through this PC's service), or null.</summary>
    private string? StreamItemId()
    {
        if (Peer is null || Url is not { } url || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        var i = url.IndexOf("/stream/", StringComparison.Ordinal);
        if (i < 0) return null;
        var rest = url[(i + 8)..];
        var end = rest.IndexOf('/');
        return Uri.UnescapeDataString(end < 0 ? rest : rest[..end]);
    }

    // the band shown: how far ahead (eased), and where and when it was last drawn
    private double _shownAhead, _shownAt = -1;
    private DateTime _shownWhen;

    // the video last told to the service (peer, item): when the player leaves it, it is let go of there
    private (string Peer, string Item)? _told;

    /// <summary>The player left the video it was showing (closed, or another one opened): the service lets its bytes go.</summary>
    private void LetGo()
    {
        if (_told is not { } t) return;
        _told = null;
        _ = _main.Api.PostAsync($"/api/peers/{t.Peer}/buffer/close", new BufferAskDto { ItemId = t.Item }).ContinueWith(_ => { });
    }

    private async Task TellBufferAsync()
    {
        if (_bufferBusy) return;
        if (!IsOpen || Peer is not { } peer || StreamItemId() is not { } id || CastRole != CastRoles.None) { Buffered = Array.Empty<(double, double)>(); BufferText = ""; return; }
        _bufferBusy = true;
        try
        {
            if (_told is { } t && (t.Peer != peer.Id || t.Item != id)) LetGo();
            _told = (peer.Id, id);
            var b = await _main.Api.PostAsync<BufferDto>($"/api/peers/{peer.Id}/buffer", new BufferAskDto { ItemId = id, At = PositionSeconds });
            if (b is null || b.Size <= 0 || !ReferenceEquals(Peer, peer)) return;
            // from the playhead as far as it is loaded ahead (a video's bytes don't follow its time evenly: drawing
            // byte ranges on a time bar put them in the wrong places)
            var d = DurationSeconds;
            // the player reads in bursts, so what is loaded beyond its reading jumps: the band eases towards it
            // (a few seconds) instead of jumping, and starts afresh after a jump in the video
            var pos = PositionSeconds;
            var jumped = _shownAt < 0 || Math.Abs(pos - _shownAt) > 3 + (DateTime.UtcNow - _shownWhen).TotalSeconds * Math.Max(1, Speed);
            _shownAhead = jumped ? b.AheadSeconds : _shownAhead + (b.AheadSeconds - _shownAhead) * 0.35;
            _shownAt = pos; _shownWhen = DateTime.UtcNow;
            var ahead = _shownAhead;
            Buffered = b.Local ? new List<(double, double)> { (0, 1) }
                : d > 0 && ahead >= 0.5 ? new List<(double, double)> { (pos / d, Math.Min(1, (pos + ahead) / d)) }
                : Array.Empty<(double, double)>();
            BufferText = b.Local ? "On this PC" : ahead >= 1 ? $"Loaded {Core.Format.Duration(TimeSpan.FromSeconds(ahead))} ahead" : "";
        }
        catch { }
        finally { _bufferBusy = false; }
    }

    // ---- lighter copy ----------------------------------------------------------------------
    // After half a minute of watching the original, the owner is asked for a lighter copy; the banner follows it
    // ("Preparing… 35%"), and once it is ready the viewer can switch (or is switched when playback keeps stalling).

    /// <summary>none | queued | preparing | ready | off</summary>
    [ObservableProperty] private string _lightState = "none";
    [ObservableProperty] private int _lightPercent;
    [ObservableProperty] private int _lightQueue;
    [ObservableProperty] private bool _usingLight;
    [ObservableProperty] private string _lightBanner = "";
    [ObservableProperty] private bool _lightBannerVisible;
    /// <summary>A short message the view shows on screen.</summary>
    [ObservableProperty] private string? _notice;
    private string? _originalUrl, _lightUrl;
    private int _watchedTicks, _stalls;
    private bool _lightRequested, _lightDismissed;
    private CancellationTokenSource? _lightCts;
    /// <summary>Remembered for the session: the user chose the original over the lighter copy.</summary>
    private static bool _preferOriginal;
    private const int TicksBeforeRequest = 120; // ticks come every 250 ms while playing: 30 s of watching

    public bool CanSwitchToLight => LightState == LightVariant.Ready && !UsingLight && Peer is not null && _lightUrl is not null;
    public bool CanToggleVariant => LightState == LightVariant.Ready && Peer is not null && _lightUrl is not null;
    public string VariantButtonText => UsingLight ? "Watch original" : "Watch lighter version";
    partial void OnLightStateChanged(string value) => LightChanged();
    partial void OnUsingLightChanged(bool value) => LightChanged();
    partial void OnLightPercentChanged(int value) => UpdateBanner();
    partial void OnLightQueueChanged(int value) => UpdateBanner();

    private void LightChanged()
    {
        OnPropertyChanged(nameof(CanSwitchToLight)); OnPropertyChanged(nameof(CanToggleVariant)); OnPropertyChanged(nameof(VariantButtonText));
        UpdateBanner();
    }

    private void UpdateBanner()
    {
        var text = _lightDismissed ? "" : LightState switch
        {
            "queued" => $"Waiting to prepare a lighter version ({Place(LightQueue)} in line)… You're watching the original meanwhile.",
            LightVariant.Preparing => $"Preparing a lighter version… {LightPercent}%. You're watching the original meanwhile.",
            LightVariant.Ready when !UsingLight => "A lighter version is ready.",
            _ => "",
        };
        LightBanner = text;
        LightBannerVisible = text.Length > 0;
    }

    private static string Place(int n) => n switch { <= 1 => "next", 2 => "2nd", 3 => "3rd", _ => n + "th" };

    private void BeginLight(ItemVm item, PeerVm peer, string originalUrl)
    {
        StopLight();
        _originalUrl = originalUrl;
        _lightUrl = _main.Api.StreamUrl(peer.Id, item.Id + LightVariant.Suffix, Path.ChangeExtension(item.Name, ".mp4"));
        _watchedTicks = 0; _stalls = 0; _lightRequested = false; _lightDismissed = false;
        var ready = item.Dto.Light == LightVariant.Ready && item.Dto.LightSize > 0;
        UsingLight = ready && !_preferOriginal;
        LightPercent = 0; LightQueue = 0;
        LightState = ready ? LightVariant.Ready : item.Dto.Light == LightVariant.Preparing ? LightVariant.Preparing : "none";
        if (LightState == LightVariant.Preparing) StartLightPolling(); // someone else asked already: follow it
    }

    private void EndLight()
    {
        StopLight();
        _originalUrl = _lightUrl = null;
        UsingLight = false; LightState = "none"; LightPercent = 0; LightQueue = 0;
    }

    private void StopLight() { _lightCts?.Cancel(); _lightCts = null; }

    /// <summary>Every 250 ms while playing: after 30 s on the original, ask the owner for a lighter copy.</summary>
    private void TickLight()
    {
        if (UsingLight || _lightRequested || Peer is null || Item is null || CastRole != CastRoles.None) return;
        if (LightState is LightVariant.Ready or "off") return;
        if (++_watchedTicks < TicksBeforeRequest) return;
        _lightRequested = true;
        StartLightPolling(request: true);
    }

    private void StartLightPolling(bool request = false)
    {
        StopLight();
        var peer = Peer; var item = Item;
        if (peer is null || item is null) return;
        var cts = _lightCts = new CancellationTokenSource();
        var path = $"/api/peers/{peer.Id}/light/{Uri.EscapeDataString(item.Id)}";
        _ = Task.Run(async () =>
        {
            var ask = request;
            while (!cts.IsCancellationRequested)
            {
                LightStatusDto? st = null;
                try { st = ask ? await _main.Api.PostAsync<LightStatusDto>(path, null, cts.Token) : await _main.Api.GetAsync<LightStatusDto>(path, cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Services.AppLog.Warn("Player", "lighter copy: status", ex); }
                ask = false;
                if (cts.IsCancellationRequested) return;
                var state = st?.State ?? "none";
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (cts.IsCancellationRequested) return;
                    LightPercent = st?.Percent ?? 0; LightQueue = st?.Queue ?? 0;
                    LightState = state;
                    if (state == LightVariant.Ready) Services.AppLog.Info("Player", $"lighter copy ready: {item.Name} from {peer.Label}");
                });
                if (state is not ("queued" or LightVariant.Preparing)) return;
                try { await Task.Delay(3000, cts.Token); } catch (OperationCanceledException) { return; }
            }
        });
    }

    [RelayCommand]
    private void SwitchToLight()
    {
        if (!CanSwitchToLight) return;
        _preferOriginal = false;
        Switch(_lightUrl!, light: true);
        Notice = "Switched to the lighter version";
    }

    [RelayCommand]
    private void ToggleVariant()
    {
        if (!CanToggleVariant) return;
        if (!UsingLight) { SwitchToLight(); return; }
        _preferOriginal = true; _lightDismissed = true;
        Switch(_originalUrl!, light: false);
        Notice = "Original quality";
    }

    [RelayCommand]
    private void DismissLightBanner() { _lightDismissed = true; UpdateBanner(); }

    private void Switch(string url, bool light)
    {
        StartAt = PositionSeconds;
        QuietStart = true;
        UsingLight = light;
        Url = url;
        Generation++; // the view reopens the video and resumes at StartAt
    }

    /// <summary>The view saw playback stall mid-video; after a couple of stalls the lighter copy takes over.</summary>
    public void NoteStall(double positionSeconds)
    {
        if (positionSeconds < 10 || UsingLight || _lightDismissed) return;
        if (++_stalls >= 2 && CanSwitchToLight) SwitchToLight();
    }

    // ---- A-B repeat --------------------------------------------------------------------------
    // Click once: A = here. Again: B = here, the segment A-B loops. Again: off.

    public const double MinLoop = 0.5;

    [ObservableProperty] private double? _loopA;
    [ObservableProperty] private double? _loopB;

    public bool LoopActive => LoopA is not null && LoopB is not null;
    public bool LoopArmed => LoopA is not null && LoopB is null;
    public string LoopText => LoopA is not { } a ? "A-B" : LoopB is not { } b ? $"A {T(a)}  ·  set B" : $"{T(a)} to {T(b)}";

    partial void OnLoopAChanged(double? value) => NotifyLoop();
    partial void OnLoopBChanged(double? value) => NotifyLoop();
    private void NotifyLoop()
    {
        OnPropertyChanged(nameof(LoopActive)); OnPropertyChanged(nameof(LoopArmed)); OnPropertyChanged(nameof(LoopText));
    }

    private static string T(double s) => Core.Format.Duration(TimeSpan.FromSeconds(s));

    /// <summary>Returns a short message describing the new state (shown over the video).</summary>
    public string CycleLoop(double position)
    {
        if (!CanChangePace) return PaceLockedNote;
        if (LoopA is null) return SetLoopA(position);
        if (LoopB is null) return SetLoopB(position);
        ClearLoop();
        return "Repeat off";
    }

    public string SetLoopA(double position)
    {
        if (!CanChangePace) return PaceLockedNote;
        LoopA = Math.Max(0, position);
        if (LoopB is { } b && b - LoopA < MinLoop) LoopB = null;
        return LoopB is null ? $"A  {T(LoopA.Value)}" : $"Repeat {T(LoopA.Value)} to {T(LoopB!.Value)}";
    }

    public string SetLoopB(double position)
    {
        if (!CanChangePace) return PaceLockedNote;
        var a = LoopA ?? 0;
        var b = position;
        if (b < a) (a, b) = (b, a);                       // pressed B before A: swap
        // A loop shorter than half a second is never what the user wants (e.g. pressed twice while paused):
        // keep A and ask them to move on first.
        if (b - a < MinLoop) return LoopA is null ? "Set A first" : $"A  {T(LoopA.Value)}  ·  play on, then set B";
        LoopA = a; LoopB = b;
        return $"Repeat {T(a)} to {T(b)}";
    }

    /// <summary>The user jumped somewhere: leaving the A-B range ends the repeat (instead of snapping back).</summary>
    public bool EndLoopIfOutside(double position)
    {
        if (LoopA is not { } a || LoopB is not { } b) return false;
        if (position >= a - 0.25 && position < b) return false;
        ClearLoop();
        return true;
    }

    public void ClearLoop() { LoopA = null; LoopB = null; }

    // ---- playback speed --------------------------------------------------------------------
    public static readonly double[] Speeds = { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 };

    /// <summary>Kept across videos for the rest of the session.</summary>
    [ObservableProperty] private double _speed = 1.0;

    public string SpeedText => FormatSpeed(Speed);
    partial void OnSpeedChanged(double value) => OnPropertyChanged(nameof(SpeedText));

    public static string FormatSpeed(double s) => s.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "×";

    [RelayCommand]
    private void SetSpeed(string value)
    {
        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s))
            Speed = Math.Clamp(s, Speeds[0], Speeds[^1]);
    }

    /// <summary>False (nothing changes) during a multicast.</summary>
    public bool StepSpeed(int direction)
    {
        if (!CanChangePace) return false;
        var i = Array.FindIndex(Speeds, s => Math.Abs(s - Speed) < 0.001);
        if (i < 0) i = Array.IndexOf(Speeds, 1.0);
        Speed = Speeds[Math.Clamp(i + direction, 0, Speeds.Length - 1)];
        return true;
    }

    public string TimeText => $"{Core.Format.Duration(TimeSpan.FromSeconds(PositionSeconds))} / {Core.Format.Duration(TimeSpan.FromSeconds(DurationSeconds))}";
    partial void OnPositionSecondsChanged(double value) => OnPropertyChanged(nameof(TimeText));
    partial void OnDurationSecondsChanged(double value) => OnPropertyChanged(nameof(TimeText));

    /// <summary>Where the next video starts (seconds), applied once it has opened; 0 = from the beginning.</summary>
    public double StartAt { get; set; }

    // The video being watched, kept for the resume point even while Item is being cleared on close.
    private ItemVm? _playing;
    private PeerVm? _playingPeer;
    private DateTime _lastSaved;

    /// <summary>
    /// Records the resume point for the home page. <paramref name="force"/> writes it to disk now (stop, close,
    /// end); otherwise at most every few seconds.
    /// </summary>
    public void Remember(double position, bool finished = false, bool force = false)
    {
        TickLight();
        if (_playing is null || _playingPeer is null) return;
        if (finished && !_finishedReported && _playing.CanVote)
        {
            _finishedReported = true; // counts a little towards "Top on the network", once per play
            _ = _main.RateAsync(_playingPeer, _playing, vote: null, finished: true);
        }
        var persist = force || DateTime.UtcNow - _lastSaved > TimeSpan.FromSeconds(5);
        if (persist) _lastSaved = DateTime.UtcNow;
        _main.RememberPlayback(_playing, _playingPeer, position, DurationSeconds, finished, persist);
    }

    public void Open(ItemVm item, string url, PeerVm peer, double startAt = 0, bool exactUrl = false)
    {
        LeaveCastForNewVideo();
        Item = item; Peer = peer; Error = null;
        if (exactUrl) { EndLight(); Url = url; } // a multicast: the host decides which copy is sent
        else { BeginLight(item, peer, url); Url = UsingLight ? _lightUrl : url; }
        _playing = item; _playingPeer = peer; StartAt = Math.Max(0, startAt); _finishedReported = false;
        Notes = new NotesViewModel(_main, peer.Id, item.Id, item.Name, peer.Label, item.NoteCount) { CountChanged = item.SetNoteCount };
        Services.AppLog.Info("Player", $"play {item.Name} from {peer.Label}" + (StartAt > 0 ? $" at {StartAt:0} s" : ""));
        Title = item.Name;
        Subtitle = $"{peer.Label}  ·  {item.ShareName}{(item.Folder.Length > 0 ? "  ›  " + item.Folder : "")}{(item.ResolutionText.Length > 0 ? "  ·  " + item.ResolutionText : "")}";
        IsAudio = item.IsAudio;
        TakeCover(item, () => item.Thumb);
        PositionSeconds = 0;
        DurationSeconds = item.DurationMs / 1000.0;
        ClearLoop(); // A-B points belong to one video
        Buffered = Array.Empty<(double, double)>(); BufferText = ""; _shownAt = -1;
        IsOpen = true;
        Generation++;
        _bufferTick.Start();
        _ = TellBufferAsync();
    }

    /// <summary>
    /// Plays one of my own shared videos straight from disk. The video I'm multicasting is special: opening it means
    /// taking the multicast back (the player drives it from where it is), never starting it over for everyone.
    /// </summary>
    public void OpenLocal(LocalItemVm item, string shareName, double startAt = 0, bool host = false)
    {
        if (!host && _main.MyCast is { Active: true } cast && cast.ItemId == item.Id)
        {
            if (CastRole == CastRoles.Host && IsOpen) return; // already driving it
            _ = _main.ReopenCastAsync(item, shareName);
            return;
        }
        LeaveCastForNewVideo(keepHost: host);
        EndLight();
        Item = null; Peer = null; Url = item.Dto.FullPath; Error = null;
        Notes = new NotesViewModel(_main, "me", item.Id, item.Name, "You", item.NoteCount) { CountChanged = item.SetNoteCount };
        _playing = null; _playingPeer = null; StartAt = Math.Max(0, startAt); // no resume point: it is not another node's video
        Services.AppLog.Info("Player", $"play my own {item.Name}");
        Title = item.Name;
        Subtitle = $"My shares  ·  {shareName}{(item.Folder.Length > 0 ? "  ›  " + item.Folder : "")}";
        IsAudio = !item.IsVideo;
        TakeCover(item, () => item.Thumb);
        PositionSeconds = 0;
        DurationSeconds = (item.Dto.DurationMs ?? 0) / 1000.0;
        ClearLoop();
        IsOpen = true;
        Generation++;
    }

    [RelayCommand]
    private async Task Close()
    {
        if (!await SettleCastForCloseAsync()) return;
        LeaveCastForNewVideo(why: "the player was closed");
        EndLight();
        IsOpen = false; IsFullscreen = false; IsPlaying = false;
        Url = null; Item = null;
    }

    [RelayCommand] private void ToggleFullscreen() => IsFullscreen = !IsFullscreen;
    [RelayCommand] private void ToggleMute() => IsMuted = !IsMuted;

    [RelayCommand]
    private async Task OpenExternal()
    {
        if (Url is null) return;
        OpenExternally(Url, _main);
        await Close();
    }

    [RelayCommand]
    private async Task Download()
    {
        if (Item is null || Peer is null) return;
        try
        {
            await _main.Api.PostAsync("/api/downloads", new Core.Protocol.DownloadRequestDto { PeerId = Peer.Id, ItemIds = new List<string> { Item.Id } });
            _main.Toast("Download started", Item.Name, "success", () => _main.ShowDownloadsCommand.Execute(null));
        }
        catch (Exception ex) { _main.Error("Download failed to start", ex); }
    }

    /// <summary>
    /// Opens a video in a player outside Ocean. A file on this PC goes to its default app. A stream (an http address)
    /// can't: Windows picks the program for an address by its scheme, i.e. the browser, and Store apps such as
    /// Windows 11's Media Player only accept files. So a stream goes to the first of: the default player for the
    /// video's type when that is a desktop program, VLC / MPC-HC / PotPlayer / mpv, the classic Windows Media Player
    /// (part of Windows), and only then the browser.
    /// </summary>
    public static void OpenExternally(string url, MainViewModel main)
    {
        try
        {
            if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); // my own file: its default app
                return;
            }
            var player = DefaultDesktopPlayer(ExtensionOf(url)) ?? KnownPlayer() ?? ClassicMediaPlayer();
            if (player is not null)
            {
                Services.AppLog.Info("Player", $"external player: {player}");
                Process.Start(new ProcessStartInfo(player, $"\"{url}\"") { UseShellExecute = false });
                return;
            }
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            main.Toast("Opened in your browser", "No video player on this PC can play a network stream. VLC (free) plays almost anything.", "info");
        }
        catch (Exception ex) { main.Toast("Could not open player", ex.Message, "error"); }
    }

    private static string ExtensionOf(string url)
    {
        try { var ext = Path.GetExtension(Uri.UnescapeDataString(new Uri(url).AbsolutePath)); return ext.Length > 1 ? ext : ".mp4"; }
        catch { return ".mp4"; }
    }

    /// <summary>The default program for the video's type, when it is a desktop program (not a Store app, not a browser).</summary>
    private static string? DefaultDesktopPlayer(string extension)
    {
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            uint len = (uint)sb.Capacity;
            if (AssocQueryString(0, 2 /* ASSOCSTR_EXECUTABLE */, extension, null, sb, ref len) != 0) return null; // e.g. a Store app
            var exe = sb.ToString();
            if (!File.Exists(exe)) return null;
            var name = Path.GetFileName(exe).ToLowerInvariant();
            string[] notPlayers = { "rundll32.exe", "explorer.exe", "openwith.exe", "applicationframehost.exe", "msedge.exe", "chrome.exe", "firefox.exe", "opera.exe", "brave.exe", "iexplore.exe" };
            return notPlayers.Contains(name) ? null : exe;
        }
        catch { return null; }
    }

    /// <summary>A well-known player that plays network streams, installed in its usual place.</summary>
    private static string? KnownPlayer()
    {
        string[] candidates =
        {
            @"VideoLAN\VLC\vlc.exe", @"MPC-HC\mpc-hc64.exe", @"MPC-HC\mpc-hc.exe", @"K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe",
            @"MPC-BE x64\mpc-be64.exe", @"DAUM\PotPlayer\PotPlayerMini64.exe", @"Kakao\PotPlayer\PotPlayerMini64.exe", @"PotPlayer\PotPlayerMini64.exe",
        };
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (string.IsNullOrEmpty(root)) continue;
            foreach (var c in candidates)
            {
                var p = Path.Combine(root, c);
                if (File.Exists(p)) return p;
            }
        }
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\VideoLAN\VLC");
            if (k?.GetValue("") is string exe && File.Exists(exe)) return exe;
        }
        catch { }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { var p = Path.Combine(dir.Trim(), "mpv.exe"); if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }

    /// <summary>The classic Windows Media Player, part of Windows 10 and 11; it plays network streams.</summary>
    private static string? ClassicMediaPlayer()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var p = Path.Combine(root, "Windows Media Player", "wmplayer.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int AssocQueryString(int flags, int str, string assoc, string? extra, System.Text.StringBuilder outStr, ref uint outLen);
}
