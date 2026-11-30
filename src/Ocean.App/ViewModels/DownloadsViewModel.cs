using System.IO;
using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ocean.Core;
using Ocean.Core.Protocol;

namespace Ocean.App.ViewModels;

public partial class DownloadVm : ObservableObject
{
    public string Id { get; }
    public string PeerName { get; }
    public string Name { get; }
    public string RelPath { get; }
    public DateTimeOffset CreatedAt { get; }
    /// <summary>Part of a folder (share, selection) downloaded together: shown in its group's row.</summary>
    public string? GroupId { get; }
    public string? GroupName { get; }
    [ObservableProperty] private long _size;
    [ObservableProperty] private long _received;
    [ObservableProperty] private DownloadStatus _status;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string _destination = "";
    [ObservableProperty] private double _speedBps;

    public DownloadVm(DownloadJobDto d, string? peerName = null)
    {
        Id = d.Id; PeerName = peerName ?? d.PeerName; Name = d.Name; RelPath = d.RelPath; CreatedAt = d.CreatedAt; GroupId = d.GroupId; GroupName = d.GroupName;
        Update(d);
    }

    public void Update(DownloadJobDto d)
    {
        Size = d.Size; Received = d.Received; Status = d.Status; Error = d.Error; Destination = d.Destination; SpeedBps = d.SpeedBps;
        OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsDone)); OnPropertyChanged(nameof(IsFailed)); OnPropertyChanged(nameof(CanRetry)); OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(IsPaused)); OnPropertyChanged(nameof(CanPause)); OnPropertyChanged(nameof(ShowBar)); OnPropertyChanged(nameof(Glyph));
    }

    /// <summary>Not over yet (it can still be canceled): waiting, coming, or paused.</summary>
    public bool IsActive => Status is DownloadStatus.Queued or DownloadStatus.Running or DownloadStatus.Paused;
    public bool IsPaused => Status == DownloadStatus.Paused;
    public bool CanPause => Status is DownloadStatus.Queued or DownloadStatus.Running;
    /// <summary>The bar shows while it comes, and where it stopped while paused.</summary>
    public bool ShowBar => Status == DownloadStatus.Running || (Status == DownloadStatus.Paused && Received > 0);
    public bool IsDone => Status == DownloadStatus.Done;
    public bool IsFailed => Status == DownloadStatus.Failed;
    public bool CanRetry => Status is DownloadStatus.Failed or DownloadStatus.Canceled;
    public double Percent => Size > 0 ? Math.Clamp(Received * 100.0 / Size, 0, 100) : 0;
    public string Glyph => Status switch { DownloadStatus.Done => "", DownloadStatus.Failed => "", DownloadStatus.Canceled => "", DownloadStatus.Running => "", DownloadStatus.Paused => "", _ => "" };
    public string StatusText => Status switch
    {
        DownloadStatus.Queued => Error is null ? "Queued" : Error,
        DownloadStatus.Running => $"{Format.Bytes(Received)} of {Format.Bytes(Size)}{(SpeedBps > 0 ? "  ·  " + Format.Speed(SpeedBps) + "  ·  " + Eta() : "")}",
        DownloadStatus.Done => $"Done  ·  {Format.Bytes(Size)}",
        DownloadStatus.Failed => "Failed: " + (Error ?? "unknown error"),
        DownloadStatus.Canceled => "Canceled",
        DownloadStatus.Paused => Received > 0 && Size > 0 ? $"Paused at {Percent:0}%  ·  {Format.Bytes(Received)} of {Format.Bytes(Size)}" : "Paused",
        _ => "",
    };
    public string ProgressText => Status == DownloadStatus.Running ? $"{Percent:0}%" : "";
    private string Eta()
    {
        if (SpeedBps <= 0 || Size <= Received) return "";
        var s = (Size - Received) / SpeedBps;
        return s < 60 ? $"{s:0}s left" : s < 3600 ? $"{s / 60:0} min left" : $"{s / 3600:0.#} h left";
    }
}

/// <summary>
/// A folder (share, selection) downloaded together: one row, one progress bar for all its bytes, and under it which
/// file is coming now and how many are done. Its files are listed when unfolded; the buttons act on all of them.
/// </summary>
public partial class DownloadGroupVm : ObservableObject
{
    public string GroupId { get; }
    public string Name { get; }
    public string PeerName { get; }
    public ObservableCollection<DownloadVm> Files { get; } = new();
    [ObservableProperty] private bool _expanded;

    public DownloadGroupVm(string groupId, string name, string peerName) { GroupId = groupId; Name = name; PeerName = peerName; }

    public DateTimeOffset CreatedAt => Files.Count == 0 ? DateTimeOffset.MinValue : Files.Max(f => f.CreatedAt);
    public int Count => Files.Count;
    public int DoneCount => Files.Count(f => f.IsDone);
    public int FailedCount => Files.Count(f => f.Status is DownloadStatus.Failed or DownloadStatus.Canceled);
    public long Size => Files.Sum(f => f.Size);
    public long Received => Files.Sum(f => f.IsDone ? f.Size : f.Received);
    public double SpeedBps => Files.Where(f => f.Status == DownloadStatus.Running).Sum(f => f.SpeedBps);
    public double Percent => Size > 0 ? Math.Clamp(Received * 100.0 / Size, 0, 100) : 0;

    /// <summary>Not over yet: some file waits, comes or is paused.</summary>
    public bool IsActive => Files.Any(f => f.IsActive);
    public bool IsRunning => Files.Any(f => f.Status == DownloadStatus.Running);
    /// <summary>Paused: nothing comes or waits, some are paused.</summary>
    public bool IsPaused => !Files.Any(f => f.Status is DownloadStatus.Queued or DownloadStatus.Running) && Files.Any(f => f.IsPaused);
    public bool CanPause => Files.Any(f => f.CanPause);
    public bool IsDone => Files.Count > 0 && Files.All(f => f.IsDone);
    public bool IsFailed => !IsActive && FailedCount > 0;
    public bool CanRetry => FailedCount > 0;
    public bool HasDone => DoneCount > 0;
    public bool ShowBar => !IsDone && !IsFailed;
    public string Glyph => IsDone ? "\uE8B7" : IsFailed ? "\uE783" : IsPaused ? "\uE769" : IsRunning ? "\uE896" : "\uE823";
    public string FilesText => Count == 1 ? "1 file" : $"{Count} files";

    /// <summary>The big line: how far all of it is.</summary>
    public string StatusText
    {
        get
        {
            if (IsDone) return $"Done  ·  {FilesText}  ·  {Format.Bytes(Size)}";
            if (IsFailed) return $"{FailedCount} of {Count} not downloaded  ·  {DoneCount} done";
            var of = $"{Format.Bytes(Received)} of {Format.Bytes(Size)}";
            if (IsPaused) return $"Paused at {Percent:0}%  ·  {of}";
            if (!IsRunning) return Files.FirstOrDefault(f => f.Status == DownloadStatus.Queued && f.Error is not null)?.Error ?? $"Queued  ·  {of}";
            var speed = SpeedBps;
            var left = speed > 0 && Size > Received ? (Size - Received) / speed : 0;
            var eta = left <= 0 ? "" : left < 60 ? $"  ·  {left:0}s left" : left < 3600 ? $"  ·  {left / 60:0} min left" : $"  ·  {left / 3600:0.#} h left";
            return $"{of}{(speed > 0 ? "  ·  " + Format.Speed(speed) : "")}{eta}";
        }
    }

    /// <summary>The small line under the bar: which file comes now, and how many are done.</summary>
    public string NowText
    {
        get
        {
            var done = $"{DoneCount} of {Count} done";
            if (IsDone) return "";
            if (IsFailed) return "Not downloaded: " + string.Join(", ", Files.Where(f => f.Status is DownloadStatus.Failed or DownloadStatus.Canceled).Take(3).Select(f => f.Name)) + (FailedCount > 3 ? "…" : "");
            var now = Files.Where(f => f.Status == DownloadStatus.Running).Select(f => f.Name).ToList();
            if (now.Count > 0) return $"Now: {string.Join(", ", now.Take(2))}{(now.Count > 2 ? "…" : "")}  ·  {done}" + (FailedCount > 0 ? $"  ·  {FailedCount} failed" : "");
            return done + (FailedCount > 0 ? $"  ·  {FailedCount} failed" : "");
        }
    }

    /// <summary>Where it goes on this PC: the folder all its files are in.</summary>
    public string Folder
    {
        get
        {
            var dirs = Files.Select(f => Path.GetDirectoryName(f.Destination) ?? "").Where(d => d.Length > 0).ToList();
            if (dirs.Count == 0) return "";
            var common = dirs[0];
            foreach (var d in dirs.Skip(1))
                while (common.Length > 0 && !(d.Equals(common, StringComparison.OrdinalIgnoreCase) || d.StartsWith(common + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    common = Path.GetDirectoryName(common) ?? "";
            return common;
        }
    }

    public void Refresh()
    {
        foreach (var p in new[] { nameof(Count), nameof(DoneCount), nameof(FailedCount), nameof(Size), nameof(Received), nameof(SpeedBps), nameof(Percent),
                     nameof(IsActive), nameof(IsRunning), nameof(IsPaused), nameof(CanPause), nameof(IsDone), nameof(IsFailed), nameof(CanRetry), nameof(HasDone),
                     nameof(ShowBar), nameof(Glyph), nameof(FilesText), nameof(StatusText), nameof(NowText) })
            OnPropertyChanged(p);
    }

    [RelayCommand] private void ToggleFiles() => Expanded = !Expanded;
}

/// <summary>A download another PC is making of one of my files, as I send it.</summary>
public partial class UploadVm : ObservableObject
{
    public string Id { get; }
    public string Name { get; }
    public string ShareName { get; }
    [ObservableProperty] private string _who = "";
    [ObservableProperty] private long _size;
    [ObservableProperty] private long _sent;
    [ObservableProperty] private double _speedBps;
    [ObservableProperty] private bool _fullSpeed;
    [ObservableProperty] private bool _active;

    public UploadVm(UploadDto d, string who) { Id = d.Id; Name = d.Name; ShareName = d.ShareName; Update(d, who); }

    public void Update(UploadDto d, string who)
    {
        Who = who; Size = d.Size; Sent = d.Sent; SpeedBps = d.SpeedBps; FullSpeed = d.FullSpeed; Active = d.Active;
        OnPropertyChanged(nameof(Percent)); OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(FullSpeedTip));
    }

    public double Percent => Size > 0 ? Math.Min(100, Sent * 100.0 / Size) : 0;
    /// <summary>"143 MB of 381 MB  ·  11 MB/s  ·  22s left"; between requests: where it stopped.</summary>
    public string ProgressText
    {
        get
        {
            var of = Size > 0 ? $"{Format.Bytes(Sent)} of {Format.Bytes(Size)}" : Format.Bytes(Sent);
            if (!Active) return Sent >= Size && Size > 0 ? $"Sent  ·  {Format.Bytes(Size)}" : $"{of}  ·  stopped (paused or waiting on their side)";
            if (SpeedBps <= 0) return of;
            var left = Size > Sent ? (Size - Sent) / SpeedBps : 0;
            var eta = left < 1 ? "" : left < 60 ? $"  ·  {left:0}s left" : left < 3600 ? $"  ·  {left / 60:0} min left" : $"  ·  {left / 3600:0.#} h left";
            return $"{of}  ·  {Format.Speed(SpeedBps)}{eta}";
        }
    }
    public string FullSpeedTip => FullSpeed
        ? "Full speed is on: sent as fast as the network goes. Click to send it at the normal pace again."
        : "Full speed: send this one as fast as the network goes (past your upload limit, not slowed down for people watching).";
}

public partial class DownloadsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    public ObservableCollection<DownloadVm> Jobs { get; } = new();
    /// <summary>What the page lists, newest first: single downloads, and folders downloaded together (one row each).</summary>
    public ObservableCollection<object> Rows { get; } = new();
    private readonly Dictionary<string, DownloadGroupVm> _groups = new(StringComparer.Ordinal);

    public DownloadGroupVm? GroupOf(string? groupId) => groupId is not null && _groups.TryGetValue(groupId, out var g) ? g : null;
    /// <summary>What others download from me right now (empty: the section doesn't show).</summary>
    public ObservableCollection<UploadVm> Sending { get; } = new();
    [ObservableProperty] private int _sendingCount;
    [ObservableProperty] private string _sendingSummary = "";
    [ObservableProperty] private int _activeCount;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private string _downloadDir = "";

    public DownloadsViewModel(MainViewModel main) { _main = main; }

    public async Task LoadAsync()
    {
        try
        {
            var list = await _main.Api.GetAsync<List<DownloadJobDto>>("/api/downloads") ?? new();
            Jobs.Clear(); Rows.Clear(); _groups.Clear();
            foreach (var d in list.OrderBy(d => d.CreatedAt)) Add(new DownloadVm(d, PeerLabel(d)));
            Recount();
            SetSending(await _main.Api.GetAsync<List<UploadDto>>("/api/uploads") ?? new());
        }
        catch (Exception ex) { _main.Error("Could not load downloads", ex); }
    }

    /// <summary>The list of what I send, as the service has it now (rows kept in place, so nothing jumps).</summary>
    public void SetSending(List<UploadDto> list)
    {
        foreach (var gone in Sending.Where(s => list.All(d => d.Id != s.Id)).ToList()) Sending.Remove(gone);
        foreach (var d in list)
        {
            var who = _main.Peers.FirstOrDefault(p => p.Id == d.PeerId)?.Label
                      ?? (d.PeerUser.Length > 0 ? d.PeerUser : d.PeerName.Length > 0 ? d.PeerName : "another PC");
            var vm = Sending.FirstOrDefault(s => s.Id == d.Id);
            if (vm is null) Sending.Add(new UploadVm(d, who)); else vm.Update(d, who);
        }
        SendingCount = Sending.Count(s => s.Active);
        var speed = Sending.Where(s => s.Active).Sum(s => s.SpeedBps);
        SendingSummary = SendingCount == 0 ? "" : $"{SendingCount} sending{(speed > 0 ? "  ·  " + Format.Speed(speed) : "")}";
    }

    [RelayCommand]
    private async Task ToggleFullSpeed(UploadVm? up)
    {
        if (up is null) return;
        var on = !up.FullSpeed;
        up.FullSpeed = on; // (at once; the next update confirms it)
        try { await _main.Api.PostAsync($"/api/uploads/{up.Id}/fullspeed?on={(on ? "true" : "false")}"); }
        catch (Exception ex) { up.FullSpeed = !on; _main.Error("Could not change its speed", ex); }
    }

    // the name the sender uses now (older downloads recorded the PC's name)
    private string? PeerLabel(DownloadJobDto d) => _main.Peers.FirstOrDefault(p => p.Id == d.PeerId)?.Label;

    public void Upsert(DownloadJobDto d)
    {
        var vm = Jobs.FirstOrDefault(j => j.Id == d.Id);
        if (vm is null) Add(new DownloadVm(d, PeerLabel(d)));
        else { vm.Update(d); GroupOf(vm.GroupId)?.Refresh(); }
        Recount();
    }

    /// <summary>A new download: on top of the list, or into its folder's row (which comes on top when it is new).</summary>
    private void Add(DownloadVm vm)
    {
        Jobs.Insert(0, vm);
        if (vm.GroupId is not { } gid) { Rows.Insert(0, vm); return; }
        if (!_groups.TryGetValue(gid, out var g))
        {
            _groups[gid] = g = new DownloadGroupVm(gid, vm.GroupName ?? "Files", vm.PeerName);
            Rows.Insert(0, g);
        }
        g.Files.Add(vm);
        g.Refresh();
    }

    public void RemoveJob(string id)
    {
        var vm = Jobs.FirstOrDefault(j => j.Id == id);
        if (vm is not null)
        {
            Jobs.Remove(vm);
            if (GroupOf(vm.GroupId) is { } g)
            {
                g.Files.Remove(vm);
                if (g.Files.Count == 0) { Rows.Remove(g); _groups.Remove(g.GroupId); } else g.Refresh();
            }
            else Rows.Remove(vm);
        }
        Recount();
    }

    // ---- a folder downloaded together: one action on all its files
    private async Task OnGroup(DownloadGroupVm? g, string action, string fail)
    {
        if (g is null) return;
        try { await _main.Api.PostAsync($"/api/downloads/groups/{g.GroupId}/{action}"); } catch (Exception ex) { _main.Error(fail, ex); }
    }
    [RelayCommand] private Task PauseGroup(DownloadGroupVm? g) => OnGroup(g, "pause", "Could not pause");
    [RelayCommand] private Task ResumeGroup(DownloadGroupVm? g) => OnGroup(g, "resume", "Could not resume");
    [RelayCommand] private Task CancelGroup(DownloadGroupVm? g) => OnGroup(g, "cancel", "Could not cancel");
    [RelayCommand] private Task RetryGroup(DownloadGroupVm? g) => OnGroup(g, "retry", "Could not retry");
    [RelayCommand] private Task RemoveGroup(DownloadGroupVm? g) => OnGroup(g, "remove", "Could not remove");

    [RelayCommand]
    private void OpenGroupFolder(DownloadGroupVm? g)
    {
        if (g is null) return;
        try
        {
            var dir = g.Folder;
            // (nothing of it here yet: the nearest folder that is)
            while (dir.Length > 0 && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir) ?? "";
            if (dir.Length == 0) { OpenDownloadsFolder(); return; }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void Recount()
    {
        ActiveCount = Jobs.Count(j => j.IsActive);
        var running = Jobs.Where(j => j.Status == DownloadStatus.Running).ToList();
        var speed = running.Sum(j => j.SpeedBps);
        Summary = ActiveCount == 0 ? (Jobs.Count == 0 ? "" : $"{Jobs.Count(j => j.IsDone)} completed")
                                   : $"{ActiveCount} active{(speed > 0 ? "  ·  " + Format.Speed(speed) : "")}";
        IsEmpty = Rows.Count == 0;
        _main.ActiveDownloads = ActiveCount;
    }

    [RelayCommand]
    private async Task Cancel(DownloadVm? job)
    {
        if (job is null) return;
        try { await _main.Api.PostAsync($"/api/downloads/{job.Id}/cancel"); } catch (Exception ex) { _main.Error("Could not cancel", ex); }
    }

    [RelayCommand]
    private async Task Pause(DownloadVm? job)
    {
        if (job is null) return;
        try { await _main.Api.PostAsync($"/api/downloads/{job.Id}/pause"); } catch (Exception ex) { _main.Error("Could not pause", ex); }
    }

    [RelayCommand]
    private async Task Resume(DownloadVm? job)
    {
        if (job is null) return;
        try { await _main.Api.PostAsync($"/api/downloads/{job.Id}/resume"); } catch (Exception ex) { _main.Error("Could not resume", ex); }
    }

    [RelayCommand]
    private async Task Retry(DownloadVm? job)
    {
        if (job is null) return;
        try { await _main.Api.PostAsync($"/api/downloads/{job.Id}/retry"); } catch (Exception ex) { _main.Error("Could not retry", ex); }
    }

    [RelayCommand]
    private async Task Remove(DownloadVm? job)
    {
        if (job is null) return;
        try { await _main.Api.DeleteAsync($"/api/downloads/{job.Id}"); RemoveJob(job.Id); } catch (Exception ex) { _main.Error("Could not remove", ex); }
    }

    [RelayCommand]
    private async Task ClearCompleted()
    {
        try { await _main.Api.PostAsync("/api/downloads/clear"); await LoadAsync(); } catch (Exception ex) { _main.Error("Could not clear", ex); }
    }

    [RelayCommand]
    private void Open(DownloadVm? job)
    {
        if (job is null || !job.IsDone) return;
        try { Process.Start(new ProcessStartInfo(job.Destination) { UseShellExecute = true }); }
        catch (Exception ex) { _main.Error("Could not open", ex); }
    }

    [RelayCommand]
    private void Reveal(DownloadVm? job)
    {
        if (job is null) return;
        try
        {
            if (File.Exists(job.Destination)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{job.Destination}\"") { UseShellExecute = true });
            else OpenDownloadsFolder();
        }
        catch { }
    }

    [RelayCommand]
    private void OpenDownloadsFolder()
    {
        try
        {
            if (string.IsNullOrEmpty(DownloadDir)) return;
            Directory.CreateDirectory(DownloadDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DownloadDir}\"") { UseShellExecute = true });
        }
        catch { }
    }
}
