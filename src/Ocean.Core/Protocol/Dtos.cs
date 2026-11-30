namespace Ocean.Core.Protocol;

/// <summary>Access policy of a share (group of videos).</summary>
public enum AccessMode { Public, Password, Ask }

/// <summary>Per-item override of the share policy.</summary>
public enum ItemAccessMode { Inherit, Public, Password, Ask }

/// <summary>Identifies a lock that a browsing node must open: "s:{shareId}" or "i:{itemId}".</summary>
public sealed class LockInfo
{
    public string Id { get; set; } = "";
    public AccessMode Mode { get; set; }
}

// ---------------------------------------------------------------------------
// Peer-to-peer catalog (served by owner node)
// ---------------------------------------------------------------------------

public sealed class CatalogDto
{
    public string NodeId { get; set; } = "";
    public string NodeName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Host { get; set; } = "";
    /// <summary>The node's Ocean version (Ocean after 1.3.3; older nodes leave it out).</summary>
    public string? AppVersion { get; set; }
    /// <summary>The node's Windows edition, e.g. "Windows 11 Pro 24H2 (build 26100)" (Ocean after 1.3.3).</summary>
    public string? Os { get; set; }
    public long Version { get; set; }
    public DateTimeOffset GeneratedAt { get; set; }
    public List<ShareDto> Shares { get; set; } = new();
    /// <summary>
    /// Set on a delta answer: only items changed since this version are listed (share headers are complete),
    /// and <see cref="RemovedItems"/> lists what disappeared. Null on a full catalog.
    /// </summary>
    public long? DeltaFrom { get; set; }
    public List<string>? RemovedItems { get; set; }
    /// <summary>The multicast this node is hosting right now, if any.</summary>
    public CastInfoDto? Cast { get; set; }
    /// <summary>The multicast this node has scheduled to start later, if any.</summary>
    public CastPlanDto? CastPlan { get; set; }
    /// <summary>The screen this node shares with everyone right now, if any.</summary>
    public ScreenInfoDto? Screen { get; set; }
}

public sealed class ShareDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public AccessMode Mode { get; set; }
    public LockInfo? Lock { get; set; }
    public bool Unlocked { get; set; }
    public int ItemCount { get; set; }
    public long TotalBytes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? NewestItemAt { get; set; }
    /// <summary>Every folder in the share (including empty ones the owner created), "a/b" form. Empty when locked.</summary>
    public List<string> Folders { get; set; } = new();
    public List<ItemDto> Items { get; set; } = new();
}

public class ItemDto
{
    public string Id { get; set; } = "";
    public string ShareId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Forward-slash relative path inside the share, e.g. "Family/2024/beach.mp4".</summary>
    public string RelPath { get; set; } = "";
    /// <summary>Folder the item is shown in, "" = share root. Defaults to its folder on disk; the owner can reorganize.</summary>
    public string Folder { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset ModifiedAt { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public long? DurationMs { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    /// <summary>audio, image, pdf (see MediaKinds); null: a video (all an older Ocean shares).</summary>
    public string? Kind { get; set; }
    /// <summary>A PDF's pages.</summary>
    public int? Pages { get; set; }
    public LockInfo? Lock { get; set; }
    public bool Unlocked { get; set; }
    /// <summary>The owner's tags (null when none).</summary>
    public List<string>? Tags { get; set; }
    /// <summary>Votes and "watched to the end" counts, kept by the owner; Score ranks "Top on the network".</summary>
    public int Up { get; set; }
    public int Down { get; set; }
    public int Finished { get; set; }
    public double Score { get; set; }
    /// <summary>Set by the browsing side: my own vote on it (+1, −1, 0).</summary>
    public int MyVote { get; set; }
    /// <summary>How many notes it has (kept by the owner, see NoteDto); older Ocean sends 0.</summary>
    public int NoteCount { get; set; }
    /// <summary>"preparing" or "ready" when the owner has a lighter copy for watching (see LightVariant); else null.</summary>
    public string? Light { get; set; }
    public long LightSize { get; set; }
    /// <summary>Set by the browsing side: added since the user's last visit.</summary>
    public bool IsNew { get; set; }
    /// <summary>Set by the browsing side: the same video (name + size) is in one of my own shares,
    /// e.g. the other PC downloaded it from me and shares it again. Never counted as new.</summary>
    public bool IsMine { get; set; }
}

public sealed class AccessRequestDto
{
    public string LockId { get; set; } = "";
    public string? Password { get; set; }
}

public static class AccessStatus
{
    public const string Granted = "granted";
    public const string Pending = "pending";
    public const string Denied = "denied";
    public const string WrongPassword = "wrong_password";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
    public const string Error = "error";
}

public sealed class AccessResponseDto
{
    public string Status { get; set; } = AccessStatus.Error;
    public string? Token { get; set; }
    public string? RequestId { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? Message { get; set; }
}

public sealed class PingDto
{
    public string NodeId { get; set; } = "";
    public string NodeName { get; set; } = "";
    public string UserName { get; set; } = "";
    public long CatalogVersion { get; set; }
}

// ---------------------------------------------------------------------------
// Local API (loopback, consumed by the UI)
// ---------------------------------------------------------------------------

public sealed class NodeStatusDto
{
    public string NodeId { get; set; } = "";
    public string NodeName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Host { get; set; } = "";
    public string Version { get; set; } = "";
    public bool RealmSet { get; set; }
    public bool SharingPaused { get; set; }
    public bool RunningAsService { get; set; }
    public string DataDir { get; set; } = "";
    public int PeerPort { get; set; }
    public int NewDays { get; set; }
    public long CatalogVersion { get; set; }
    /// <summary>How the service talks to the network right now, e.g. "Compatibility mode (classic networking): ...".</summary>
    public string NetworkInfo { get; set; } = "";
}

public sealed class PeerDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string User { get; set; } = "";
    public string Host { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; }
    public long CatalogVersion { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public bool Online { get; set; }
    public DateTimeOffset? OfflineSince { get; set; }
    public int ShareCount { get; set; }
    public int ItemCount { get; set; }
    public int NewCount { get; set; }
    public bool CatalogLoaded { get; set; }
    /// <summary>Reached through this node (name), when there is no network path to it from here.</summary>
    public string? Via { get; set; }
    /// <summary>How many nodes can bridge to it right now (requests spread over them).</summary>
    public int ViaCount { get; set; }
    /// <summary>The multicast it is hosting right now, if any.</summary>
    public CastInfoDto? Cast { get; set; }
    /// <summary>The multicast it has scheduled to start later, if any.</summary>
    public CastPlanDto? CastPlan { get; set; }
    /// <summary>The screen it shares with everyone right now, if any.</summary>
    public ScreenInfoDto? Screen { get; set; }
}

public sealed class ItemOverrideDto
{
    public ItemAccessMode Mode { get; set; }
    public bool HasPassword { get; set; }
}

public sealed class ItemOverrideUpsertDto
{
    public ItemAccessMode Mode { get; set; }
    public string? Password { get; set; }
}

public sealed class ShareDefinitionDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public AccessMode Mode { get; set; }
    public bool HasPassword { get; set; }
    public List<string> Roots { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int ItemCount { get; set; }
    public long TotalBytes { get; set; }
    public bool Scanning { get; set; }
    public List<string> Folders { get; set; } = new();
    public Dictionary<string, ItemOverrideDto> Overrides { get; set; } = new();
    /// <summary>What of its folders' files the share shares (MediaKinds: video always, audio, image, pdf).</summary>
    public List<string> Kinds { get; set; } = new() { "video" };
}

public sealed class ShareUpsertDto
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public AccessMode Mode { get; set; }
    /// <summary>Null keeps the existing password; empty string clears it.</summary>
    public string? Password { get; set; }
    public List<string> Roots { get; set; } = new();
    /// <summary>What of its folders' files to share (MediaKinds); null keeps what it was (a new share: videos).</summary>
    public List<string>? Kinds { get; set; }
}

public sealed class LocalItemDto : ItemDto
{
    public string FullPath { get; set; } = "";
    /// <summary>PCs watching this video right now.</summary>
    public int Viewers { get; set; }
    public ItemAccessMode OverrideMode { get; set; }
}

public sealed class PendingAccessDto
{
    public string RequestId { get; set; } = "";
    public string LockId { get; set; } = "";
    public string LockLabel { get; set; } = "";
    public string ShareName { get; set; } = "";
    public string? ItemName { get; set; }
    public string ClientId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string ClientUser { get; set; } = "";
    public string ClientHost { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class GrantDto
{
    public string Id { get; set; } = "";
    public string LockId { get; set; } = "";
    public string LockLabel { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string ClientUser { get; set; } = "";
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DecisionDto
{
    /// <summary>"once" (8 hours), "always", or "deny".</summary>
    public string Decision { get; set; } = "deny";
}

/// <summary>Paused: stopped by the user, what came so far is kept; Resume goes on from there.</summary>
public enum DownloadStatus { Queued, Running, Done, Failed, Canceled, Paused }

/// <summary>The player's place in a video from another PC (POST /api/peers/{id}/buffer): read ahead from there.</summary>
public sealed class BufferAskDto
{
    public string ItemId { get; set; } = "";
    /// <summary>The playhead, in seconds.</summary>
    public double At { get; set; }
}

/// <summary>What of a video is loaded here (in the stream cache, or all of it when it is on this PC).</summary>
public sealed class BufferDto
{
    public long Size { get; set; }
    /// <summary>Byte runs [from, to] (inclusive), in order.</summary>
    public List<long[]> Ranges { get; set; } = new();
    /// <summary>How far ahead of the playhead it is loaded (seconds, from its average bit rate).</summary>
    public double AheadSeconds { get; set; }
    /// <summary>The whole file is on this PC.</summary>
    public bool Local { get; set; }
}

/// <summary>Another PC started downloading from me ("uploadStarted" event): who, and the files it began with.</summary>
public sealed class UploadStartedDto
{
    public string PeerId { get; set; } = "";
    public string PeerName { get; set; } = "";
    public string PeerUser { get; set; } = "";
    /// <summary>The first files (at most 5) and how many began together.</summary>
    public List<string> Names { get; set; } = new();
    public int Count { get; set; }
    public List<string> Shares { get; set; } = new();
}

/// <summary>A download another PC is making of one of my files, as I send it (GET /api/uploads, "uploads" events).</summary>
public sealed class UploadDto
{
    public string Id { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ShareName { get; set; } = "";
    /// <summary>The PC downloading it: its id, its name and its user's name.</summary>
    public string PeerId { get; set; } = "";
    public string PeerName { get; set; } = "";
    public string PeerUser { get; set; } = "";
    public long Size { get; set; }
    /// <summary>How far it has come (bytes from the start of the file).</summary>
    public long Sent { get; set; }
    public double SpeedBps { get; set; }
    /// <summary>Sent at full speed: past the upload limit, not slowed down for people watching.</summary>
    public bool FullSpeed { get; set; }
    /// <summary>A request is being served now (else it paused or is between requests; it goes from the list shortly).</summary>
    public bool Active { get; set; }
    public DateTimeOffset StartedAt { get; set; }
}

public sealed class DownloadJobDto
{
    public string Id { get; set; } = "";
    public string PeerId { get; set; } = "";
    public string PeerName { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string Name { get; set; } = "";
    public string RelPath { get; set; } = "";
    public long Size { get; set; }
    public long Received { get; set; }
    public DownloadStatus Status { get; set; }
    public string? Error { get; set; }
    public string Destination { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public double SpeedBps { get; set; }
    /// <summary>The files of one folder (share, selection) downloaded together share a group: one row, one progress bar.</summary>
    public string? GroupId { get; set; }
    public string? GroupName { get; set; }
}

public sealed class DownloadRequestDto
{
    public string PeerId { get; set; } = "";
    public List<string>? ItemIds { get; set; }
    public string? ShareId { get; set; }
    /// <summary>With ShareId: only this folder (and its subfolders).</summary>
    public string? Folder { get; set; }
    public string? Destination { get; set; }
    /// <summary>What the user picked (a folder's name, a share's...): several files from one request are one group, shown as one download.</summary>
    public string? GroupName { get; set; }
    /// <summary>
    /// A folder the user chose for it (with <see cref="Destination"/>): what was picked goes straight in (a file as is,
    /// a folder as itself with its sub-folders), not under &lt;PC&gt;\&lt;share&gt;\ as in the downloads folder.
    /// </summary>
    public bool Here { get; set; }
}

public sealed class MoveItemsDto
{
    public List<string> ItemIds { get; set; } = new();
    public string Folder { get; set; } = "";
}

/// <summary>Adds disk folders/files to an existing share, optionally into one of its folders.</summary>
public sealed class AddToShareDto
{
    public List<string> Paths { get; set; } = new();
    public string Folder { get; set; } = "";
}

public sealed class FolderOpDto
{
    public string Path { get; set; } = "";
    /// <summary>Rename target.</summary>
    public string? To { get; set; }
}

public sealed class SettingsDto
{
    public string NodeName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string? Secret { get; set; }
    public string DownloadDir { get; set; } = "";
    public int UploadLimitKBps { get; set; }
    public bool SharingPaused { get; set; }
    public int NewDays { get; set; }
    public int MaxConcurrentDownloads { get; set; }
    public bool NotifyNewVideos { get; set; }
    public int OfflineKeepHours { get; set; } = 24;
    public bool AllowPublicNetworks { get; set; } = true;
    /// <summary>Let PCs that have no network path to each other reach each other through this one.</summary>
    public bool AllowBridging { get; set; } = true;
    /// <summary>Older apps only know on/off; <see cref="UpdateMode"/> wins when set.</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary><see cref="UpdateModes"/>: auto-update | auto-check | manual.</summary>
    public string? UpdateMode { get; set; }
    /// <summary>Make lighter copies (720p) of my heavy videos when someone watches them.</summary>
    public bool LightCopies { get; set; } = true;
    /// <summary>Keep a lighter copy this many days after it was last watched.</summary>
    public int LightKeepDays { get; set; } = 7;
    /// <summary>Disk space for lighter copies (GB).</summary>
    public int LightCacheGB { get; set; } = 20;
    /// <summary>Ocean's service (and ffmpeg) use at most this share of the PC's CPU, in percent (100 = no cap).</summary>
    public int CpuLimitPercent { get; set; } = 25;
    /// <summary>Read-only: copies ready now, their size, and whether ffmpeg was found.</summary>
    public int LightReadyCount { get; set; }
    public long LightUsedBytes { get; set; }
    public bool LightAvailable { get; set; }
    /// <summary>Read-only: false when Ocean runs without administrator rights and can't change Windows Firewall itself.</summary>
    public bool FirewallManaged { get; set; }
    /// <summary>"auto" | "classic" | "fast" (applies when the service restarts).</summary>
    public string NetworkMode { get; set; } = "auto";
    /// <summary>Disk space for watched video bytes from other PCs (GB, 0 = off).</summary>
    public int StreamCacheGB { get; set; } = 5;
    /// <summary>Read-only: how much of it is used now.</summary>
    public long StreamCacheUsedBytes { get; set; }
}

public sealed class UnlockRequestDto
{
    public string LockId { get; set; } = "";
    public string? Password { get; set; }
}

public sealed class ErrorDto
{
    public string Error { get; set; } = "";
    public string? Message { get; set; }
    public LockInfo? Lock { get; set; }
}
