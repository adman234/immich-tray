using ImmichTray.Immich;
using ImmichTray.Views;

namespace ImmichTray.CloudFiles;

/// <summary>What a quick check found. <see cref="Everything"/> means too much changed to say where.</summary>
internal sealed record ChangeSet(bool Everything, IReadOnlySet<string> Folders, bool Albums, int AssetCount, bool AlbumListChanged = false)
{
    /// <summary>True if this folder (relative to the Immich folder) should be listed again.</summary>
    public bool Affects(string rel) =>
        Everything || Folders.Contains(rel) ||
        (Albums && rel.StartsWith(VirtualTree.AlbumsFolder + "\\", StringComparison.OrdinalIgnoreCase));

    public ChangeSet Merge(ChangeSet? other)
    {
        if (other == null) return this;
        var folders = new HashSet<string>(Folders, StringComparer.OrdinalIgnoreCase);
        folders.UnionWith(other.Folders);
        return new ChangeSet(Everything || other.Everything, folders, Albums || other.Albums, AssetCount + other.AssetCount,
            AlbumListChanged || other.AlbumListChanged);
    }
}

/// <summary>
/// Asks Immich "what changed since last time?" with one small search (assets by updatedAt),
/// plus the album list. Uploads, edits, favorites, trash and restore all bump an asset's
/// updatedAt, so this catches them without the all-access key the live socket needs.
/// </summary>
internal sealed class ChangeTracker
{
    // Start a little in the past so nothing slips between the last full refresh and the first check.
    private static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(10);

    private DateTimeOffset? _watermark;
    // Immich stores microseconds but sends milliseconds, so an asset can match "after X" again.
    // Remember what was already reported at the edge of the watermark.
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private string? _albumSignature;
    // New uploads whose thumbnails Immich hasn't made yet, and when they were first seen.
    private readonly Dictionary<string, DateTimeOffset> _waitingForThumbnail = new(StringComparer.Ordinal);

    /// <summary>How long to hold back a new photo while Immich makes its thumbnail.</summary>
    public static TimeSpan ThumbnailWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>An upload changed again within this long counts as new (Immich touches it while processing).</summary>
    private static readonly TimeSpan NewUploadWindow = TimeSpan.FromMinutes(10);

    public DateTimeOffset? Watermark => _watermark;

    public void Reset()
    {
        _watermark = null;
        _seen.Clear();
        _albumSignature = null;
        _waitingForThumbnail.Clear();
    }

    /// <summary>Returns what changed since the previous call, or null if nothing did.</summary>
    public async Task<ChangeSet?> CheckAsync(IImmichClient client, bool watchAlbums, CancellationToken ct)
    {
        var albumsChanged = false;
        if (watchAlbums)
        {
            var albums = await client.GetAlbumsAsync(ct);
            var signature = string.Join(";", albums.OrderBy(a => a.Id, StringComparer.Ordinal)
                .Select(a => $"{a.Id}:{a.Name}:{a.AssetCount}:{a.UpdatedAt.UtcTicks}:{a.LastModifiedAssetTimestamp?.UtcTicks}"));
            albumsChanged = _albumSignature != null && signature != _albumSignature;
            _albumSignature = signature;
        }
        else
        {
            _albumSignature = null;
        }

        if (_watermark is not { } since)
        {
            var clock = await client.GetChangesSinceAsync(null, ct);
            _watermark = (clock.ServerTime ?? DateTimeOffset.UtcNow) - StartSlack;
            return null;
        }

        var batch = await client.GetChangesSinceAsync(since, ct);
        var fresh = batch.Assets.Where(a => !(_seen.TryGetValue(a.Id, out var t) && t == a.UpdatedAt)).ToList();
        foreach (var a in fresh) _seen[a.Id] = a.UpdatedAt;

        if (batch.More)
        {
            // Results come back in date-taken order, so the newest change isn't known. Start over from now.
            _watermark = (batch.ServerTime ?? DateTimeOffset.UtcNow) - StartSlack;
        }
        else if (batch.Assets.Count > 0)
        {
            var newest = batch.Assets.Max(a => a.UpdatedAt);
            if (newest > since) _watermark = newest;
        }
        var keepAfter = _watermark!.Value - TimeSpan.FromSeconds(1);
        foreach (var old in _seen.Where(kv => kv.Value < keepAfter).Select(kv => kv.Key).ToList())
            _seen.Remove(old);

        // Hold back brand-new photos until Immich has made their thumbnails, so Explorer doesn't
        // show (and remember) a blank icon. Check on the held ones each time.
        var now = batch.ServerTime ?? DateTimeOffset.UtcNow;
        var report = new List<Asset>();
        foreach (var a in fresh)
        {
            if (IsNewUpload(a) && !a.IsTrashed && a.Thumbhash == null)
                _waitingForThumbnail.TryAdd(a.Id, now);
            else
            {
                _waitingForThumbnail.Remove(a.Id);
                report.Add(a);
            }
        }
        foreach (var (id, since0) in _waitingForThumbnail.ToList())
        {
            if (report.Any(r => r.Id == id)) continue;
            Asset? current = null;
            try { current = await client.GetAssetAsync(id, ct); }
            catch (ImmichApiException) { _waitingForThumbnail.Remove(id); continue; } // deleted meanwhile
            if (current.Thumbhash != null || now - since0 >= ThumbnailWait)
            {
                _waitingForThumbnail.Remove(id);
                report.Add(current);
            }
        }

        if (report.Count == 0 && !batch.More && !albumsChanged) return null;

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in report) folders.Add(VirtualTree.MonthFolderPath(a.LocalDateTime));
        if (report.Count > 0) folders.Add(VirtualTree.AllPhotosFolder);
        // A new upload only lands in albums whose count and date change, and each album folder's own
        // signature catches that, so only those get listed again. Trash, restore and edits don't always
        // change an album's count or date, so for those look at every album.
        var allAlbums = report.Any(a => a.IsTrashed || !IsNewUpload(a));
        return new ChangeSet(batch.More, folders, allAlbums, report.Count, albumsChanged);
    }

    private static bool IsNewUpload(Asset a) =>
        a.CreatedAt is { } created && a.UpdatedAt - created < NewUploadWindow;
}
