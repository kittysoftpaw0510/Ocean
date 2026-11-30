using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

public partial class PlayerView : UserControl
{
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _osd = new() { Interval = TimeSpan.FromSeconds(1.1) };
    private PlayerViewModel? _vm;
    private bool _dragging; // the seek bar's thumb is being dragged
    private bool _pressed;  // the mouse is down on the seek bar: leave the bar where the user put it
    private bool _opened;   // the current video opened (a resume point read before that would be 0)
    private bool _ended;    // reached the end and rewound: keep "watched" instead of recording 0
    private bool _syncing;  // a multicast follower being kept in step (not the user seeking)

    // A jump the player hasn't carried out yet. Over a network stream the player can drop a position change (it
    // arrives while it is still opening or fetching another part), so the jump is checked and repeated until the
    // video is really there; meanwhile the bar shows the target instead of snapping back.
    private double? _seekTarget;
    private double _seekFrom;        // where the player was when the jump was asked for
    private double? _queuedSeek;     // asked for before the video opened
    private DateTime _seekStarted, _seekIssued;
    private int _seekTries;

    // Forward/back pressed several times in a row (or a held arrow key): the steps add up on the bar and the player
    // jumps once, when the presses pause. Every press used to be a jump of its own, each one a new request over
    // the network, and a burst of them stalled playback.
    // Recovering from a failure in the middle of a video. Windows' media player gives up on a video that was playing
    // fine when its graphics device is replaced (the window moved to another monitor, a display or driver change,
    // the window re-created) or when the stream hiccups after a jump. Such a video is opened again where it was,
    // playing or paused as before; only when that keeps failing (3 times within a minute) is the error shown.
    private const int MaxRecoveries = 3;
    private readonly List<DateTime> _recoveries = new();
    private double? _reopenAt;        // reopening after a failure: the bar stays here until the video is back
    private bool _pauseWhenOpened;    // ... and it was paused then

    // Picture in picture: the video element moves into a small window of its own and back (PipWindow).
    private PipWindow? _pip;

    // Seek bar: the time under the mouse, shown after it rests there a moment (SeekTip).
    private readonly System.Windows.Threading.DispatcherTimer _seekTipDelay = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private readonly System.Windows.Threading.DispatcherTimer _stepTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private double? _stepTarget;
    private DateTime _lastStep;

    public PlayerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += OnVisibleChanged;
        _tick.Tick += (_, _) => UpdatePosition();
        NotesView.ShowClose = true;
        NotesView.CloseRequested += () => { if (_vm is not null) _vm.NotesOpen = false; Focus(); };
        _seekTipDelay.Tick += (_, _) => { _seekTipDelay.Stop(); if (Seek.IsMouseOver) SeekTip.IsOpen = true; };
        Seek.MouseMove += Seek_MouseMove;
        Seek.MouseLeave += (_, _) => { _seekTipDelay.Stop(); SeekTip.IsOpen = false; };
        _stepTimer.Tick += (_, _) => { _stepTimer.Stop(); if (_stepTarget is { } t) { _stepTarget = null; SeekTo(t); } };
        _idle.Tick += (_, _) => { if (_vm is { IsFullscreen: true, IsPlaying: true }) SetChrome(false); };
        _osd.Tick += (_, _) => { _osd.Stop(); SpeedOsd.Visibility = Visibility.Collapsed; };
        MouseMove += (_, _) => { SetChrome(true); _idle.Stop(); _idle.Start(); };
        PreviewKeyDown += OnKey;
        // The slider handles a click on its track itself (it jumps the thumb there), so listen to handled clicks too.
        Seek.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(Seek_MouseDown), handledEventsToo: true);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= Vm_PropertyChanged;
        _vm = e.NewValue as PlayerViewModel;
        if (_vm is not null) _vm.PropertyChanged += Vm_PropertyChanged;
        HookNotes();
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) { Focus(); Keyboard.Focus(this); }
        else if (_vm?.IsPip != true) Stop(); // hidden because the video went into its small window: it plays on
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.Generation):
                HideResumed(null, EventArgs.Empty); // (another video: what was said about the last one goes)
                Start();
                break;
            case nameof(PlayerViewModel.Volume):
                Media.Volume = _vm.Volume;
                break;
            case nameof(PlayerViewModel.IsMuted):
                Media.IsMuted = _vm.IsMuted;
                break;
            case nameof(PlayerViewModel.Buffered):
            case nameof(PlayerViewModel.BufferText):
                UpdateBufferBands();
                break;
            case nameof(PlayerViewModel.LoopA):
            case nameof(PlayerViewModel.LoopB):
            case nameof(PlayerViewModel.DurationSeconds):
                UpdateLoopMarks();
                // check the position more often while looping so the jump back happens right at B
                _tick.Interval = TimeSpan.FromMilliseconds(_vm.LoopActive ? 100 : 250);
                break;
            case nameof(PlayerViewModel.Speed):
                ApplySpeed();
                ShowOsd(_vm.Speed == 1.0 ? "Normal speed" : _vm.SpeedText);
                break;
            case nameof(PlayerViewModel.IsFullscreen):
                SetChrome(true);
                break;
            case nameof(PlayerViewModel.IsOpen):
                if (!_vm.IsOpen) { HideResumed(null, EventArgs.Empty); Stop(); }
                break;
            case nameof(PlayerViewModel.Notes):
                HookNotes();
                break;
            case nameof(PlayerViewModel.IsPip):
                if (_vm.IsPip) EnterPip(); else LeavePip();
                break;
            case nameof(PlayerViewModel.Notice):
                if (_vm.Notice is { Length: > 0 } notice) ShowOsd(notice);
                break;
            case nameof(PlayerViewModel.ControlsLocked):
                Seek.IsEnabled = !_vm.ControlsLocked;
                break;
        }
    }

    private void Start()
    {
        if (_vm?.Url is null) return;
        try
        {
            _opened = false; _ended = false;
            _seekTarget = null; _queuedSeek = null; _stepTarget = null; _stepTimer.Stop();
            _reopenAt = null; _pauseWhenOpened = false; _recoveries.Clear();
            Media.Stop();
            Media.Close();
            Media.Volume = _vm.Volume;
            Media.IsMuted = _vm.IsMuted;
            Media.Source = new Uri(_vm.Url);
            Media.Play();
            ApplySpeed();
            _vm.IsPlaying = true;
            _vm.IsBuffering = true;
            _tick.Start();
            SetChrome(true);
            Focus();
        }
        catch (Exception ex) { _vm.Error = ex.Message; }
    }

    private void Stop()
    {
        RememberNow();
        _opened = false;
        _seekTarget = null; _queuedSeek = null; _pressed = false; _stepTarget = null; _stepTimer.Stop();
        _tick.Stop();
        _idle.Stop();
        try { Media.Stop(); Media.Close(); Media.Source = null; } catch { }
        if (_vm is not null) { _vm.IsPlaying = false; _vm.IsBuffering = false; }
    }

    private void SetChrome(bool visible)
    {
        TopBar.Visibility = BottomBar.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        Cursor = visible ? Cursors.Arrow : Cursors.None;
    }

    private void UpdatePosition()
    {
        if (_vm is null || _dragging) return;
        if (_pressed)
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed) return;
            // released somewhere we didn't hear about: still go where the bar was put
            _pressed = false;
            SeekTo(Seek.Value);
        }
        if (_stepTarget is { } stepping) { _vm.PositionSeconds = stepping; return; } // steps still adding up
        if (_reopenAt is { } reopening) { _vm.PositionSeconds = reopening; return; } // coming back after a failure
        try
        {
            if (Media.NaturalDuration.HasTimeSpan)
            {
                var d = Media.NaturalDuration.TimeSpan.TotalSeconds;
                if (d > 0 && Math.Abs(d - _vm.DurationSeconds) > 0.5) _vm.DurationSeconds = d;
            }
            var pos = Media.Position.TotalSeconds;
            // host: report once the file is open and no jump is pending (a stale 0 would rewind everyone)
            if (_vm.CastRole == PlayerViewModel.CastRoles.Host) { if (_opened && _seekTarget is null) _vm.ReportHost(pos, _vm.IsPlaying, force: false); }
            else if (_vm.CastRole == PlayerViewModel.CastRoles.Follower && _vm.FollowValid && _opened) FollowHost(pos);
            if (_seekTarget is { } target && !CheckSeek(pos, target))
            {
                _vm.PositionSeconds = target; // not there yet: keep the bar at the target
                return;
            }
            if (_vm is { LoopActive: true, LoopA: { } a, LoopB: { } b } && pos >= b)
            {
                Media.Position = TimeSpan.FromSeconds(a); // A-B repeat
                pos = a;
            }
            _vm.PositionSeconds = pos;
            if (_opened && _vm.IsPlaying) _vm.Remember(pos);
        }
        catch { }
    }

    /// <summary>Multicast follower: keep in step with the host, a little behind so the data is already here.</summary>
    private void FollowHost(double pos)
    {
        if (_vm is null) return;
        var target = Math.Max(0, _vm.FollowTarget());
        _syncing = true;
        try
        {
            if (_vm.FollowPlaying)
            {
                if (!_vm.IsPlaying && !_ended) { Media.Play(); _vm.IsPlaying = true; ApplySpeed(); }
                if (_seekTarget is null && Math.Abs(pos - target) > 2.5) SeekTo(target);
            }
            else
            {
                if (_vm.IsPlaying) { Media.Pause(); _vm.IsPlaying = false; }
                if (_seekTarget is null && Math.Abs(pos - target) > 1.5) SeekTo(target);
            }
        }
        finally { _syncing = false; }
    }

    /// <summary>Saves where the current video stands (on stop, close, or switching to another video).</summary>
    private void RememberNow()
    {
        if (_vm is null || !_opened || _ended) return;
        _vm.Remember(CurrentSeconds(), force: true);
    }

    // ---- A-B repeat ------------------------------------------------------------------

    private double CurrentSeconds()
    {
        if (_seekTarget is { } target) return target; // where the player is about to be
        try { return Media.Position.TotalSeconds; } catch { return _vm?.PositionSeconds ?? 0; }
    }

    private void Loop_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        ShowOsd(_vm.CycleLoop(CurrentSeconds()));
        Focus();
    }

    private void SeekHost_SizeChanged(object sender, SizeChangedEventArgs e) { UpdateLoopMarks(); UpdateBufferBands(); }

    private static readonly System.Windows.Media.Brush BufferBrush = Frozen(System.Windows.Media.Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    private static System.Windows.Media.Brush Frozen(System.Windows.Media.Color c) { var b = new System.Windows.Media.SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>The loaded parts of the video, a lighter band on the seek bar's track (under the played part).</summary>
    private void UpdateBufferBands()
    {
        if (_vm is null) return;
        BufferBands.Children.Clear();
        var w = SeekHost.ActualWidth;
        const double pad = 7;
        var track = Math.Max(0, w - 2 * pad);
        if (track <= 0) return;
        foreach (var (from, to) in _vm.Buffered)
        {
            var x = pad + track * Math.Clamp(from, 0, 1);
            var width = track * (Math.Clamp(to, 0, 1) - Math.Clamp(from, 0, 1));
            if (width < 1) continue;
            var band = new System.Windows.Shapes.Rectangle { Width = width, Height = 4, RadiusX = 2, RadiusY = 2, Fill = BufferBrush };
            Canvas.SetLeft(band, x); Canvas.SetTop(band, 8);
            BufferBands.Children.Add(band);
        }
        BufferBands.ToolTip = _vm.BufferText.Length > 0 ? _vm.BufferText : null;
    }

    /// <summary>Places the A/B markers and the highlighted band over the seek bar.</summary>
    private void UpdateLoopMarks()
    {
        if (_vm is null) return;
        var d = _vm.DurationSeconds;
        var w = SeekHost.ActualWidth;
        const double pad = 7; // half the slider thumb: where the track starts and ends
        double X(double t) => pad + Math.Max(0, w - 2 * pad) * Math.Clamp(t / d, 0, 1);
        void Place(FrameworkElement mark, double? t)
        {
            if (t is null || d <= 0 || w <= 0) { mark.Visibility = Visibility.Collapsed; return; }
            mark.Visibility = Visibility.Visible;
            Canvas.SetLeft(mark, X(t.Value) - 4);
            Canvas.SetTop(mark, -14);
        }
        Place(MarkA, _vm.LoopA);
        Place(MarkB, _vm.LoopB);
        if (_vm is { LoopA: { } a, LoopB: { } b } && d > 0 && w > 0)
        {
            LoopBand.Visibility = Visibility.Visible;
            Canvas.SetLeft(LoopBand, X(a));
            LoopBand.Width = Math.Max(2, X(b) - X(a));
        }
        else LoopBand.Visibility = Visibility.Collapsed;
    }

    private void TogglePlay()
    {
        if (_vm is null) return;
        if (_vm.ControlsLocked && !_syncing) { ShowOsd("The host controls playback"); return; }
        if (_vm.IsPlaying) { Media.Pause(); _vm.IsPlaying = false; }
        else
        {
            if (Media.Source is null && _vm.Url is not null) { Start(); return; }
            Media.Play(); _vm.IsPlaying = true;
            _ended = false;
            ApplySpeed(); // MediaElement may reset the rate when playback restarts
        }
        _vm.ReportHost(CurrentSeconds(), _vm.IsPlaying, force: true);
    }

    // ---- speed ---------------------------------------------------------------------

    private void ApplySpeed()
    {
        if (_vm is null) return;
        try { Media.SpeedRatio = _vm.Speed; } catch { }
    }

    private readonly DispatcherTimer _resumePill = new() { Interval = TimeSpan.FromSeconds(8) };

    /// <summary>"Resumed at 12:34 · Start over", for a few seconds.</summary>
    private void ShowResumed(double at)
    {
        ResumePillText.Text = "Resumed at " + Core.Format.Duration(TimeSpan.FromSeconds(at));
        ResumePill.Visibility = Visibility.Visible;
        _resumePill.Tick -= HideResumed; _resumePill.Tick += HideResumed;
        _resumePill.Stop(); _resumePill.Start();
    }

    private void HideResumed(object? sender, EventArgs e) { _resumePill.Stop(); ResumePill.Visibility = Visibility.Collapsed; }

    private void StartOver_Click(object sender, RoutedEventArgs e)
    {
        HideResumed(null, EventArgs.Empty);
        SeekTo(0);
        Focus();
    }

    private void ShowOsd(string text)
    {
        SpeedOsdText.Text = text;
        SpeedOsd.Visibility = Visibility.Visible;
        _osd.Stop(); _osd.Start();
    }

    private void Speed_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (!_vm.CanChangePace) { ShowOsd(PlayerViewModel.PaceLockedNote); return; }
        var menu = new ContextMenu { PlacementTarget = SpeedButton, Placement = PlacementMode.Top };
        foreach (var s in PlayerViewModel.Speeds)
        {
            var value = s;
            var item = new MenuItem
            {
                Header = value == 1.0 ? "Normal" : PlayerViewModel.FormatSpeed(value),
                Icon = Math.Abs(value - _vm.Speed) < 0.001
                    ? new TextBlock { Text = "", Style = (Style)FindResource("Icon"), FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource("Accent") }
                    : null,
            };
            item.Click += (_, _) => _vm.Speed = value;
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void SeekTo(double seconds)
    {
        if (_vm is null) return;
        HideResumed(null, EventArgs.Empty);
        if (_vm.ControlsLocked && !_syncing) { ShowOsd("The host controls playback"); return; }
        var d = _vm.DurationSeconds;
        seconds = Math.Max(0, d > 0 ? Math.Min(seconds, d) : seconds);
        // A deliberate jump out of the A-B range ends the repeat instead of snapping back to A.
        if (_vm.EndLoopIfOutside(seconds)) ShowOsd("Repeat off");
        _ended = false;
        _vm.PositionSeconds = seconds;
        if (!_syncing) _vm.ReportHost(seconds, _vm.IsPlaying, force: true);
        if (!_opened) { _queuedSeek = seconds; return; } // still opening: the player would ignore it now
        BeginSeek(seconds);
    }

    private void BeginSeek(double seconds)
    {
        try { _seekFrom = Media.Position.TotalSeconds; } catch { _seekFrom = 0; }
        _seekTarget = seconds;
        _seekStarted = DateTime.UtcNow;
        _seekTries = 0;
        IssueSeek(seconds);
    }

    private void IssueSeek(double seconds)
    {
        _seekTries++;
        _seekIssued = DateTime.UtcNow;
        if (_seekTries > 1) Services.AppLog.Info("Player", $"jump to {seconds:0.#} s not done yet, asking again (try {_seekTries})");
        try { Media.Position = TimeSpan.FromSeconds(seconds); } catch { }
    }

    /// <summary>
    /// True once the player has made the pending jump (or we gave up on it); otherwise asks again now and then.
    /// </summary>
    private bool CheckSeek(double pos, double target)
    {
        var now = DateTime.UtcNow;
        var since = (now - _seekStarted).TotalSeconds;
        var played = 1.5 + since * Math.Max(1, _vm!.Speed); // how far playback could have moved on by itself
        // at the target (or playing on from it), or somewhere the old position couldn't have reached on its own
        // (the player starts at the key frame before the target, which can be several seconds earlier)
        var landed = (pos >= target - 1.5 && pos <= target + played) || Math.Abs(pos - _seekFrom) > played;
        if (landed || since > 30)
        {
            if (!landed) Services.AppLog.Warn("Player", $"jump to {target:0.#} s didn't happen (player stays at {pos:0.#} s): {_vm.Title}");
            _seekTarget = null;
            return true;
        }
        // ask again after 1.5, 3, 6, 12 s; longer while the player says it is fetching (it may be on its way)
        var wait = 1.5 * Math.Pow(2, Math.Min(_seekTries - 1, 3));
        if (_vm.IsBuffering) wait = Math.Max(wait, 5);
        if ((now - _seekIssued).TotalSeconds >= wait) IssueSeek(target);
        return false;
    }

    // ---- events ----------------------------------------------------------------

    private void Media_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.IsBuffering = false;
        if (Media.NaturalDuration.HasTimeSpan) _vm.DurationSeconds = Media.NaturalDuration.TimeSpan.TotalSeconds;
        ApplySpeed();
        // A jump asked for while opening, else Continue watching: where the user stopped last time.
        var resume = _vm.StartAt;
        _vm.StartAt = 0;
        var start = _queuedSeek ?? resume;
        _queuedSeek = null;
        if (start > 0 && (_vm.DurationSeconds <= 0 || start < _vm.DurationSeconds - 1))
        {
            _vm.PositionSeconds = start;
            BeginSeek(start);
            if (start == resume && !_vm.QuietStart) ShowResumed(start);
        }
        _vm.QuietStart = false;
        _opened = true;
        if (_reopenAt is not null)
        {
            _reopenAt = null;
            if (_pauseWhenOpened) { Media.Pause(); _vm.IsPlaying = false; }
            _pauseWhenOpened = false;
        }
    }

    /// <summary>At the end: rewind to the start and wait (first frame shown, slider at 0, Play starts over).</summary>
    private void Media_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _seekTarget = null; // a jump to the very end lands here
        if (_vm is { LoopActive: true, LoopA: { } a })
        {
            // B was at (or past) the very end: keep repeating from A
            try { Media.Position = TimeSpan.FromSeconds(a); Media.Play(); ApplySpeed(); } catch { }
            _vm.PositionSeconds = a;
            return;
        }
        try
        {
            Media.Pause();
            Media.Position = TimeSpan.Zero; // ScrubbingEnabled renders the first frame while paused
        }
        catch { }
        _vm.Remember(_vm.DurationSeconds, finished: true, force: true);
        _ended = true;
        _vm.IsPlaying = false;
        _vm.PositionSeconds = 0;
        SetChrome(true);
    }

    private void Media_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (_vm is null) return;
        // a video that was playing (or is being reopened after that): open it again where it was
        var midVideo = _opened || _reopenAt is not null;
        if (midVideo && TryRecover(e.ErrorException)) return;
        if (midVideo) { _vm.RetryAt = _reopenAt ?? CurrentSecondsSafe(); _vm.StreamLost = true; }
        _reopenAt = null; _pauseWhenOpened = false;
        _seekTarget = null; _queuedSeek = null;
        _vm.IsPlaying = false; _vm.IsBuffering = false;
        _vm.Error = e.ErrorException?.Message ?? "Unknown playback error";
        Services.AppLog.Warn("Player", $"playback failed: {_vm.Title} ({_vm.Peer?.Label})", e.ErrorException);
        SetChrome(true);
    }

    /// <summary>Opens the video again where it was (after a short pause); false when it keeps failing.</summary>
    private bool TryRecover(Exception? why)
    {
        if (_vm?.Url is not { } url) return false;
        var now = DateTime.UtcNow;
        _recoveries.RemoveAll(t => now - t > TimeSpan.FromMinutes(1));
        if (_recoveries.Count >= MaxRecoveries) return false;
        _recoveries.Add(now);
        var at = _reopenAt ?? _stepTarget ?? _seekTarget ?? CurrentSecondsSafe();
        var play = _reopenAt is not null ? !_pauseWhenOpened : _vm.IsPlaying;
        Services.AppLog.Info("Player", $"playback interrupted at {at:0.#} s ({why?.Message ?? "unknown"}): opening it again (try {_recoveries.Count} of {MaxRecoveries}): {_vm.Title}");
        _opened = false; _seekTarget = null; _queuedSeek = null; _stepTarget = null; _stepTimer.Stop();
        _reopenAt = at; _pauseWhenOpened = !play;
        _vm.IsBuffering = true;
        var generation = _vm.Generation;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            // let the device or the stream settle; longer each time, so a restart of this PC's service (a few
            // seconds) is ridden out too
            await Task.Delay(_recoveries.Count switch { <= 1 => 700, 2 => 2000, _ => 5000 });
            // the user opened something else or closed the player meanwhile: nothing to recover
            if (_vm is null || !_vm.IsOpen || _vm.Generation != generation || _vm.Url != url || _reopenAt is null) return;
            try
            {
                _vm.StartAt = _reopenAt.Value; _vm.QuietStart = true;
                Media.Close();
                Media.Source = new Uri(url);
                Media.Play(); // also when it was paused: it pauses again once open, on the right frame
                ApplySpeed();
                _vm.IsPlaying = play;
            }
            catch (Exception ex) { _reopenAt = null; _vm.Error = ex.Message; }
        });
        return true;
    }

    private double CurrentSecondsSafe()
    {
        try { return Media.Position.TotalSeconds > 0 ? Media.Position.TotalSeconds : _vm?.PositionSeconds ?? 0; }
        catch { return _vm?.PositionSeconds ?? 0; }
    }

    private void Media_BufferingStarted(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.IsBuffering = true;
        if (_opened && _seekTarget is null) _vm.NoteStall(CurrentSeconds()); // a stall mid-video (not a seek): the lighter copy may take over
    }
    private void Media_BufferingEnded(object sender, RoutedEventArgs e) { if (_vm is not null) _vm.IsBuffering = false; }

    /// <summary>The notes of the video playing know where playback is (a new note's moment) and can jump to a note's moment.</summary>
    private void HookNotes()
    {
        if (_vm?.Notes is not { } notes) return;
        notes.CurrentPosition = () => CurrentSeconds();
        notes.SeekTo = seconds => { SeekTo(seconds); if (_vm is { IsPlaying: false }) TogglePlay(); };
    }

    /// <summary>The video goes into the small window, playing on as it is (the element moves, nothing reloads).</summary>
    private void EnterPip()
    {
        if (_pip is not null || _vm is null) return;
        SeekTip.IsOpen = false;
        Root.Children.Remove(Media);
        var pip = new PipWindow(_vm);
        pip.PlayPause += TogglePlay;
        pip.Step += Step;
        pip.BackToPlayer += () => { if (_vm is not null) _vm.IsPip = false; };
        pip.CloseVideo += () => _vm?.CloseCommand.Execute(null);
        pip.Attach(Media);
        _pip = pip;
        pip.Show();
        pip.Activate();
    }

    /// <summary>The video comes back into the full player (or the player closed).</summary>
    private void LeavePip()
    {
        if (_pip is not { } pip) return;
        _pip = null;
        pip.Detach(Media);
        Root.Children.Insert(0, Media);
        pip.CloseFromPlayer();
        // back to the full player: Ocean's window may be minimized or in the tray meanwhile
        if (_vm?.IsOpen == true && Window.GetWindow(this) is { } main)
        {
            if (!main.IsVisible) main.Show();
            if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
            main.Activate(); Focus(); Keyboard.Focus(this);
        }
    }

    /// <summary>The time under the mouse on the seek bar (shown after it rests there half a second).</summary>
    private void Seek_MouseMove(object sender, MouseEventArgs e)
    {
        if (_vm is null || _vm.DurationSeconds <= 0) { SeekTip.IsOpen = false; return; }
        double seconds;
        if (Seek.Template?.FindName("PART_Track", Seek) is System.Windows.Controls.Primitives.Track track && track.ActualWidth > 0)
            seconds = track.ValueFromPoint(e.GetPosition(track));
        else
            seconds = e.GetPosition(Seek).X / Math.Max(1, Seek.ActualWidth) * _vm.DurationSeconds;
        seconds = Math.Clamp(seconds, 0, _vm.DurationSeconds);
        SeekTipText.Text = Core.Format.Duration(TimeSpan.FromSeconds(seconds));
        var tip = (FrameworkElement)SeekTip.Child;
        tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        SeekTip.HorizontalOffset = e.GetPosition(Seek).X - tip.DesiredSize.Width / 2;
        SeekTip.VerticalOffset = -tip.DesiredSize.Height - 6;
        if (!SeekTip.IsOpen && !_seekTipDelay.IsEnabled) _seekTipDelay.Start();
    }

    private void Media_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pip is not null) { _pip.OnMouseDown(sender, e); return; } // in the small window: drag it, double-click: back
        if (e.ClickCount == 2) _vm?.ToggleFullscreenCommand.Execute(null);
        else TogglePlay();
        Focus();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlay();
    private void Back_Click(object sender, RoutedEventArgs e) => Step(-10);
    private void Fwd_Click(object sender, RoutedEventArgs e) => Step(+10);

    /// <summary>
    /// Forward/back by <paramref name="delta"/> seconds. A single press jumps at once; presses that follow within
    /// 0.4 s add up and the player jumps once they pause (see <see cref="_stepTimer"/>).
    /// </summary>
    private void Step(double delta)
    {
        if (_vm is null) return;
        if (_vm.ControlsLocked) { ShowOsd("The host controls playback"); return; }
        var now = DateTime.UtcNow;
        var from = _stepTarget ?? CurrentSeconds();
        var d = _vm.DurationSeconds;
        var to = Math.Max(0, d > 0 ? Math.Min(from + delta, d) : from + delta);
        var burst = _stepTarget is not null || (now - _lastStep).TotalMilliseconds < 400;
        _lastStep = now;
        if (!burst) { SeekTo(to); return; }
        _stepTarget = to;
        _vm.PositionSeconds = to;
        _stepTimer.Stop(); _stepTimer.Start();
    }

    // Seek bar. Dragging the thumb jumps when it is let go. A click on the track moves the thumb there at once
    // (IsMoveToPointEnabled) and jumps when the button is released, wherever that happens: the bar takes the mouse
    // until then, and position updates leave the bar alone meanwhile so the click can't be undone.
    private void Seek_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _pressed = true;
        if (e.Handled && !_dragging) Seek.CaptureMouse(); // a track click (the thumb takes the mouse itself)
    }

    private void Seek_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed || _dragging) return; // a thumb drag ends in Seek_DragCompleted
        _pressed = false;
        if (Seek.IsMouseCaptured) Seek.ReleaseMouseCapture();
        SeekTo(Seek.Value);
    }

    private void Seek_DragStarted(object sender, DragStartedEventArgs e) => _dragging = true;

    private void Seek_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _dragging = false; _pressed = false;
        if (e.HorizontalChange != 0) SeekTo(Seek.Value); // a click on the thumb without moving it isn't a jump
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_vm is null || !_vm.IsOpen) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return; // typing a note: letters are letters
        // Shift+> / Shift+< change speed (same keys as most web players)
        if (Keyboard.Modifiers == ModifierKeys.Shift && e.Key is Key.OemPeriod or Key.OemComma)
        {
            if (!_vm.StepSpeed(e.Key == Key.OemPeriod ? +1 : -1)) ShowOsd(PlayerViewModel.PaceLockedNote);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.OemOpenBrackets: ShowOsd(_vm.SetLoopA(CurrentSeconds())); break;      // [  set A
            case Key.OemCloseBrackets: ShowOsd(_vm.SetLoopB(CurrentSeconds())); break;     // ]  set B
            case Key.Oem5: case Key.OemBackslash:                                         // \  clear
                if (_vm.LoopA is not null) { _vm.ClearLoop(); ShowOsd("Repeat off"); }
                break;
            case Key.Escape:
                if (_vm.IsFullscreen) _vm.IsFullscreen = false; else _vm.CloseCommand.Execute(null);
                break;
            case Key.Space: case Key.K: TogglePlay(); break;
            case Key.Left: case Key.J: Step(-10); break;
            case Key.Right: case Key.L: Step(+10); break;
            case Key.Up: _vm.Volume = Math.Min(1, _vm.Volume + 0.05); break;
            case Key.Down: _vm.Volume = Math.Max(0, _vm.Volume - 0.05); break;
            case Key.F: _vm.ToggleFullscreenCommand.Execute(null); break;
            case Key.P: _vm.TogglePipCommand.Execute(null); break;
            case Key.N: _vm.ToggleNotesCommand.Execute(null); break;
            case Key.M: _vm.ToggleMuteCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }
}
