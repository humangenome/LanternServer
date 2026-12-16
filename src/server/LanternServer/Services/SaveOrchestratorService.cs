using System.IO.Compression;
using System.Security.Cryptography;
using Lantern.Persistence;
using Lantern.Protocol;
using LanternServer.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LanternServer.Services;

/// <summary>
/// Save snapshot orchestrator. On a triggered snapshot, sends
/// <see cref="FrameType.SaveQuiesce"/> to the plugin, waits for the
/// game-side quiesce to complete, copies save files to the snapshot
/// directory under an atomic-rename pattern, hashes them, records a
/// row in the database, and rotates old snapshots past retention.
/// </summary>
public sealed class SaveOrchestratorService : IHostedService, IDisposable
{
    private readonly ILogger<SaveOrchestratorService> _log;
    private readonly LanternServerOptions _opts;
    private readonly PipeServerState _state;
    private readonly G2RestartCoordinator _coordinator;
    private readonly LanternDb _db;
    private readonly string _dbPath;
    private FileSystemWatcher? _watcher;
    private readonly System.Threading.SemaphoreSlim _autoLock = new(1, 1);
    private DateTime _lastAutoSnapshotUtc = DateTime.MinValue;
    private static readonly TimeSpan AutoSnapshotDebounce = TimeSpan.FromSeconds(45);
    private string GameSaveTree => Path.Combine(_opts.GameUserDir, "Saved", "Grounded2");

    public SaveOrchestratorService(
        ILogger<SaveOrchestratorService> log,
        IOptions<LanternServerOptions> opts,
        PipeServerState state,
        G2RestartCoordinator coordinator)
    {
        _log = log;
        _opts = opts.Value;
        _state = state;
        _coordinator = coordinator;
        _dbPath = Path.Combine(Path.GetDirectoryName(_opts.HmacKeyPath) ?? "data", "lantern.db");
        _db = new LanternDb(_dbPath);
    }

    public LanternDb Database => _db;

    /// <summary>Free bytes on the drive that really holds a path, or null when it cannot be read (tests replace it).</summary>
    internal Func<string, long?> FreeSpaceProbe { get; set; } = RestoreZipLimits.FreeBytesOf;

    private RestoreZipLimits.Caps RestoreCaps => new(
        _opts.MaxRestoreUnpackedBytes, _opts.MaxRestoreEntries, _opts.MaxRestoreEntryBytes, _opts.RestoreFreeSpaceFloorBytes);

    // The free space on the drive the Saved folder (where the unpack and the swap happen) really lives on, links
    // followed. Read for every restore; null when it cannot be read, and the restore is then refused.
    private long? RestoreFreeBytes()
    {
        var saved = Path.GetDirectoryName(GameSaveTree);
        if (string.IsNullOrEmpty(saved)) return null;
        try { return FreeSpaceProbe(saved); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Why a world zip may not be restored, read from the zip before anything is stopped or written, or null when it
    /// may: the caps and names from its list of entries and the free space on the drive
    /// (<see cref="RestoreZipLimits.CheckBeforeUnpack"/>), then one read of its data that writes nothing
    /// (<see cref="RestoreZipLimits.CheckStatedSizesHold"/>). A zip that cannot be opened or read is refused too.
    /// </summary>
    internal string? RestoreZipProblem(string zipPath)
    {
        var tail = RestoreZipLimits.CheckListFromTail(zipPath, _opts.MaxRestoreEntries);
        if (tail is not null) return tail;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            return RestoreZipLimits.CheckBeforeUnpack(archive, RestoreCaps, RestoreFreeBytes())
                ?? RestoreZipLimits.CheckStatedSizesHold(archive);
        }
        catch (Exception)
        {
            return "could not be opened or read as a zip";
        }
    }

    public Task StartAsync(CancellationToken _)
    {
        _log.LogInformation("Save orchestrator ready; db={Path}, save_dir={Dir}, snapshots_enabled={Enabled}",
            _dbPath, _opts.SaveDir, _opts.SnapshotsEnabled);
        if (_opts.SnapshotsEnabled)
        {
            TryStartFileWatcher();
        }
        else
        {
            _log.LogInformation("Auto-snapshot FileSystemWatcher disabled by config (SnapshotsEnabled=false)");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken _)
    {
        try { _watcher?.Dispose(); } catch { }
        _watcher = null;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        try { _watcher?.Dispose(); } catch { }
        try { _autoLock.Dispose(); } catch { }
    }

    /// <summary>
    /// Watch the canonical per-instance Grounded2 tree for completed World.csav
    /// writes. Each save is a directory containing World.csav, HostPlayer.csav,
    /// player files, and SaveGameHeaderData.savheader.
    /// </summary>
    private void TryStartFileWatcher()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_opts.GameUserDir))
            {
                _log.LogInformation("FileSystemWatcher skipped: GameUserDir not configured");
                return;
            }
            var sourceDir = GameSaveTree;
            Directory.CreateDirectory(sourceDir);
            _watcher = new FileSystemWatcher(sourceDir, "World.csav")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = true,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, e) => _ = OnSaveFileChangedAsync(e.FullPath);
            _watcher.Created += (_, e) => _ = OnSaveFileChangedAsync(e.FullPath);
            _watcher.Renamed += (_, e) => _ = OnSaveFileChangedAsync(e.FullPath);
            _log.LogInformation("FileSystemWatcher armed on {Dir} (**/World.csav)", sourceDir);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "FileSystemWatcher failed to start; auto-snapshots disabled");
        }
    }

    private async Task OnSaveFileChangedAsync(string path)
    {
        // Debounce: Grounded 2 may emit multiple write events per save (size, mtime,
        // last access). Only one snapshot per AutoSnapshotDebounce window.
        if (!await _autoLock.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var now = DateTime.UtcNow;
            if (now - _lastAutoSnapshotUtc < AutoSnapshotDebounce) return;
            // Wait briefly for Grounded 2 to finish its write
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var rec = await SnapshotAsync(requestedBy: AutomaticRequester, CancellationToken.None).ConfigureAwait(false);
            if (rec is not null)
            {
                _lastAutoSnapshotUtc = now;
                _log.LogInformation("Auto-snapshot {Id} fired from {Path}", rec.SnapshotId, path);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Auto-snapshot from FileSystemWatcher failed for {Path}", path);
        }
        finally
        {
            _autoLock.Release();
        }
    }

    /// <summary>
    /// Trigger a snapshot. Returns the snapshot record on success, null on failure.
    /// Invoked from RCON ("save snapshot"), the FileSystemWatcher when Grounded 2 auto-saves,
    /// or a scheduled timer.
    /// </summary>
    public async Task<SnapshotRecord?> SnapshotAsync(string requestedBy, CancellationToken ct = default)
    {
        // The stamp is the id's first part, set here only: no request can choose it.
        var kind = requestedBy == AutomaticRequester ? AutomaticIdPrefix : "snap-";
        var snapshotId = $"{kind}{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}".Substring(0, 36);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            // If the optional plugin is connected, request a quiesce. The shipping host
            // normally reaches this path from a completed World.csav file event; wait
            // briefly for the companion .csav/header writes to settle before archiving.
            var conn = _state.Connection;
            if (conn is not null)
            {
                await conn.SendAsync(FrameType.SaveQuiesce,
                    new SaveQuiesceMessage(snapshotId, TimeoutSeconds: 30),
                    ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }

            Directory.CreateDirectory(_opts.SaveDir);
            var sourceDir = GameSaveTree;
            if (!Directory.Exists(sourceDir))
            {
                _log.LogWarning("Save source dir not found: {Dir}", sourceDir);
                return null;
            }

            if (!HasWorldToProtect())
            {
                _log.LogWarning("Save source contains no non-empty World.csav: {Dir}", sourceDir);
                return null;
            }

            var snapshotPath = Path.Combine(_opts.SaveDir, $"{snapshotId}.zip");
            var tmpPath = snapshotPath + ".tmp";
            var linksLeftOut = CreateSaveTreeZip(sourceDir, tmpPath, SecondDriveRule.ForUserFolder(_opts.GameUserDir));
            if (linksLeftOut.Count > 0)
                _log.LogWarning("Snapshot {Id}: {Count} link(s) in the save folder were left out, not followed: {Links}",
                    snapshotId, linksLeftOut.Count, string.Join(", ", linksLeftOut.Take(10)));
            File.Move(tmpPath, snapshotPath);

            var size = new FileInfo(snapshotPath).Length;
            var hash = await Sha256OfAsync(snapshotPath, ct).ConfigureAwait(false);

            var record = new SnapshotRecord(
                SnapshotId: snapshotId,
                TakenUnix: now,
                FilePath: snapshotPath,
                SizeBytes: size,
                Sha256Hex: hash,
                RetentionDays: 30);
            _db.RecordSnapshot(record);
            _db.Audit(requestedBy, "save.snapshot", target: snapshotId,
                detailJson: $"{{\"path\":\"{snapshotPath}\",\"bytes\":{size}}}", unixSeconds: now);

            _log.LogInformation("Snapshot {Id} written: {Bytes} bytes sha={Hash}", snapshotId, size, hash[..16]);
            RotateOldSnapshots();
            return record;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Snapshot {Id} failed", snapshotId);
            return null;
        }
    }

    private const string AutomaticRequester = "auto:filewatcher";

    // Rows rotation has left alone, so each is named in the log once per process, not on every pass.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _leftByRotation = new(StringComparer.Ordinal);
    private const string AutomaticIdPrefix = "auto-";

    // Only a backup stamped as automatic when it was taken may expire. One asked for, an upload, a copy taken before a
    // restore, and any whose kind cannot be told (every one stored before the stamp) is never removed: it may be the
    // only copy of that world, and a removal has no undo.
    private static bool MayExpire(SnapshotRecord s) =>
        s.SnapshotId.StartsWith(AutomaticIdPrefix, StringComparison.Ordinal) &&
        string.Equals(Path.GetFileName(s.FilePath), s.SnapshotId + ".zip", StringComparison.Ordinal);

    private void RotateOldSnapshots()
    {
        try
        {
            var snapshots = _db.ListSnapshots(int.MaxValue);
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var s in snapshots)
            {
                if (!MayExpire(s)) continue;
                var ageSeconds = nowUnix - s.TakenUnix;
                var maxSeconds = s.RetentionDays * 86_400;
                if (ageSeconds <= maxSeconds) continue;
                // Only a plain file directly in the backup folder is ever removed. A row whose stored path is
                // anywhere else, or is a link, keeps its file AND its row: a removal has no undo.
                var outcome = FolderBoundDelete.TryDelete(_opts.SaveDir, s.FilePath, out var why);
                if (outcome == FolderBoundDelete.Outcome.Refused)
                {
                    if (_leftByRotation.TryAdd(s.SnapshotId, 0))
                        _log.LogWarning("Backup rotation left {Id}: {Why} ({Path})", s.SnapshotId, why, s.FilePath);
                    continue;
                }
                if (outcome == FolderBoundDelete.Outcome.Failed)
                {
                    // Keep the row while its zip is still there; the next pass tries again.
                    _log.LogWarning("Snapshot rotation could not delete {Path}: {Why}", s.FilePath, why);
                    continue;
                }
                // The zip is gone (deleted now or earlier), so the row goes too: a row without its
                // file kept listing a snapshot that could not be downloaded or restored.
                _db.DeleteSnapshot(s.SnapshotId);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Snapshot rotation pass failed");
        }
    }

    /// <summary>
    /// Zips the save tree to <paramref name="destinationPath"/> and returns the links in it that were
    /// left out. The walk never follows a link (<see cref="SnapshotWalk"/>), and the file list is made
    /// before the zip exists, so a save folder under any link but the server's own folder kept on a
    /// second drive is refused with nothing written. Zip names are relative to the real save folder.
    /// </summary>
    internal static List<string> CreateSaveTreeZip(string sourceDir, string destinationPath, SecondDriveRule? rule = null)
    {
        var linksLeftOut = new List<string>();
        var files = SnapshotWalk.PlainFiles(sourceDir, linksLeftOut, out var walkedRoot, rule: rule);
        using var archive = System.IO.Compression.ZipFile.Open(
            destinationPath,
            System.IO.Compression.ZipArchiveMode.Create);

        foreach (var file in files)
        {
            var relativePath = Path.GetRelativePath(walkedRoot, file).Replace('\\', '/');
            var info = new FileInfo(file);
            if (info.Length == 0 && IsWorldPath(relativePath))
            {
                continue;
            }

            archive.CreateEntryFromFile(file, relativePath, System.IO.Compression.CompressionLevel.Optimal);
        }

        return linksLeftOut;
    }

    private static bool IsWorldPath(string relativePath) =>
        string.Equals(Path.GetFileName(relativePath), "World.csav", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the live save tree holds a world worth a snapshot. The one check both
    /// <see cref="SnapshotAsync"/> and a restore's "is there anything to protect" decision use, so
    /// the two can never disagree.
    /// </summary>
    private bool HasWorldToProtect() => HasNonEmptyWorld(GameSaveTree);

    /// <summary>
    /// Whether a snapshot can be written to <see cref="LanternServerOptions.SaveDir"/> at all: the
    /// folder exists or can be made, and a file can be created and removed there. A restore checks
    /// this before it stops the game, so a snapshot folder that cannot take a file refuses the
    /// restore with the game still running.
    /// </summary>
    private bool CanWriteSnapshots()
    {
        try
        {
            Directory.CreateDirectory(_opts.SaveDir);
            var probe = Path.Combine(_opts.SaveDir, $".write-check-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, new byte[] { 0 });
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Snapshot folder {Dir} cannot take a new snapshot", _opts.SaveDir);
            return false;
        }
    }

    internal static bool HasNonEmptyWorld(string sourceDir) =>
        Directory.Exists(sourceDir) &&
        Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly)
            .Any(saveDir =>
            {
                var world = Path.Combine(saveDir, "World.csav");
                return File.Exists(world) && new FileInfo(world).Length > 0;
            });

    internal static bool ZipHasValidSaveTree(string zipPath)
    {
        // Opening reads the zip's whole list of entries into memory, so its size is read from the tail first.
        var tail = RestoreZipLimits.CheckListFromTail(zipPath, int.MaxValue);
        if (tail is not null) throw new InvalidDataException("The zip " + tail);
        using var probe = ZipFile.OpenRead(zipPath);
        return probe.Entries.Any(entry =>
        {
            if (entry.Length <= 0) return false;
            var parts = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 2
                && parts[0] is not "." and not ".."
                && string.Equals(parts[1], "World.csav", StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>The upload has no save folder with a non-empty World.csav directly inside it at its top.</summary>
    internal const string ImportNoSaveFolder = "no_save_folder";

    /// <summary>The upload could not be opened as a zip.</summary>
    internal const string ImportNotAZip = "not_a_zip";

    /// <summary>
    /// Why an uploaded zip cannot become the world, as a fixed code the app turns into its own words,
    /// or null when its shape is right. Never a path or an exception text: the answer goes over the wire.
    /// </summary>
    internal static string? ImportZipProblem(string zipPath)
    {
        // A zip whose tail records refuse it (ZipHasValidSaveTree reads them before opening) answers not_a_zip: the
        // app has no words of its own for it, so it keeps its own line.
        try
        {
            return ZipHasValidSaveTree(zipPath) ? null : ImportNoSaveFolder;
        }
        catch (Exception)
        {
            return ImportNotAZip;
        }
    }

    private static async Task<string> Sha256OfAsync(string path, CancellationToken ct)
    {
        await using var f = File.OpenRead(path);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(f, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// Snapshots whose zip is still on disk, newest first (the list API and RCON "save list").
    /// A row whose file is missing is left out rather than offered for a download or restore that
    /// cannot work, and does not count toward <paramref name="limit"/>.
    /// </summary>
    public IReadOnlyList<SnapshotRecord> ListSnapshots(int limit = 50) =>
        _db.ListSnapshots(int.MaxValue).Where(s => File.Exists(s.FilePath)).Take(limit).ToList();

    /// <summary>
    /// Restore a previously-taken snapshot by ID. Stops the game, takes a pre-restore
    /// snapshot when there is a world to keep (so the operation is reversible), swaps
    /// the canonical Grounded2 save tree, then releases the gate
    /// so the supervisor relaunches Grounded 2 with the restored world.
    /// </summary>
    public async Task<bool> RestoreSnapshotAsync(string snapshotId, string requestedBy, CancellationToken ct = default)
    {
        var snap = _db.ListSnapshots(int.MaxValue).FirstOrDefault(s => s.SnapshotId == snapshotId);
        if (snap is null)
        {
            _log.LogWarning("Restore failed: snapshot {Id} not found", snapshotId);
            return false;
        }
        if (!File.Exists(snap.FilePath))
        {
            _log.LogWarning("Restore failed: snapshot file missing {Path}", snap.FilePath);
            return false;
        }
        return await RestoreFromZipPathAsync(snap.FilePath, requestedBy, $"restore:{snapshotId}", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Restore from a freshly-uploaded zip on disk (e.g. an imported vanilla
    /// save or a cross-server transfer payload). The zip must contain at least
    /// one non-empty World.csav under a save directory.
    /// Stops the game, takes a pre-restore snapshot when a world exists (refusing before the
    /// stop if none could be written), swaps in the new files, then releases the supervisor gate.
    /// </summary>
    public async Task<bool> RestoreFromZipPathAsync(
        string zipPath, string requestedBy, string auditAction, CancellationToken ct = default)
    {
        if (!File.Exists(zipPath))
        {
            _log.LogWarning("Restore failed: source zip missing {Path}", zipPath);
            return false;
        }

        // Before anything opens the zip (opening reads its whole list of entries into memory): the size of that list
        // and the records at its tail, read from the file itself.
        var tail = RestoreZipLimits.CheckListFromTail(zipPath, _opts.MaxRestoreEntries);
        if (tail is not null)
        {
            _log.LogWarning("Restore refused before stopping the game: zip {Path} {Why}", zipPath, tail);
            return false;
        }

        // Reject the wrong folder before taking the server down. The archive must
        // contain the contents of Saved\Grounded2: <save-folder>\World.csav.
        try
        {
            if (!ZipHasValidSaveTree(zipPath))
            {
                _log.LogWarning("Restore rejected: zip {Path} contains no direct non-empty save-folder/World.csav", zipPath);
                return false;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Restore rejected: zip {Path} could not be opened", zipPath);
            return false;
        }

        // Everything else a zip is refused for, checked before anything is stopped or written (the same set as the
        // sibling servers): what it unpacks to, counted from its list of entries (a small zip can unpack to
        // far more than its upload size and fill the drive every server on the machine shares), the free space that
        // would leave (unreadable = refused), an entry whose path leaves the folder or whose name Windows would not
        // store as a plain file, and, in one read of the data that writes nothing, an entry whose data is not the
        // size it states or fails its checksum.
        var problem = RestoreZipProblem(zipPath);
        if (problem is not null)
        {
            _log.LogWarning("Restore refused before stopping the game: zip {Path} {Why}", zipPath, problem);
            return false;
        }

        using var _ = await _coordinator.BeginRestoreAsync(ct).ConfigureAwait(false);

        // 0. Decide BEFORE stopping the game whether there is a world to protect. It used to stop
        // the game and then abort, because the pre-restore snapshot finds nothing on a server with
        // no world yet: an import onto a new server stopped it and changed nothing. With a world,
        // refuse now, game still running, if no snapshot could be written.
        if (HasWorldToProtect())
        {
            if (!CanWriteSnapshots())
            {
                _log.LogWarning("Restore refused before stopping the game: a world exists and no pre-restore snapshot can be written");
                return false;
            }
        }
        else
        {
            _log.LogInformation("Restore: no world in {Dir} yet, so there is nothing to keep a copy of", GameSaveTree);
        }

        // 1. Stop Grounded 2 first. Taking a snapshot BEFORE the kill would
        // capture a mixed set of World/HostPlayer/player files. Kill, wait for
        // exact exit, then snapshot the stable tree.
        _coordinator.KillGame(TimeSpan.FromSeconds(20));
        if (_coordinator.IsOwnedGameRunning())
        {
            _log.LogWarning("Restore aborted: the owned Grounded 2 process did not stop");
            return false;
        }

        // 2. Snapshot the now-stable state so a bad restore is reversible. Asked again after the
        // stop, with the same check, so a first save the game wrote while stopping is kept too.
        SnapshotRecord? pre = null;
        if (HasWorldToProtect())
        {
            pre = await SnapshotAsync($"pre-restore:{requestedBy}", ct).ConfigureAwait(false);
            if (pre is null)
            {
                // The game is stopped but the world is untouched; releasing the gate lets the
                // supervisor start it again on the same world.
                _log.LogWarning("Restore aborted: pre-restore snapshot failed; the world was not changed");
                return false;
            }
        }

        // 3. Atomic Grounded2-tree swap. Extract the incoming zip into a temp
        // directory first; on success, rename the old tree out of the
        // way and rename the temp dir into place. If anything fails before
        // the rename, the live Grounded2 tree is untouched and the operation is
        // a no-op rather than a corruption.
        try
        {
            var saveGamesDir = GameSaveTree;
            Directory.CreateDirectory(Path.GetDirectoryName(saveGamesDir)!);

            var stagingDir = saveGamesDir + ".incoming-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var prevDir = saveGamesDir + ".old-" + Guid.NewGuid().ToString("N").Substring(0, 8);

            bool savesMovedAside = false;
            try
            {
                Directory.CreateDirectory(stagingDir);
                // The checks above run again here, the free space read again after the pre-restore copy. Entries may
                // not escape the staging dir (zip-slip is an IOException), nothing is written through a link, and the
                // unpack stops the moment it writes more than the caps allow, whatever sizes the zip states; the
                // staging dir is the sandbox and is removed on any failure below.
                RestoreZipLimits.ExtractWithinCaps(zipPath, stagingDir, RestoreCaps, RestoreFreeBytes());
                if (!HasNonEmptyWorld(stagingDir))
                    throw new InvalidDataException("Extracted restore contains no non-empty World.csav");

                if (Directory.Exists(saveGamesDir))
                {
                    Directory.Move(saveGamesDir, prevDir);
                    savesMovedAside = true;
                }
                Directory.Move(stagingDir, saveGamesDir);
                if (Directory.Exists(prevDir))
                {
                    try { Directory.Delete(prevDir, recursive: true); } catch { /* best effort */ }
                }
            }
            catch (Exception ex)
            {
                // Rollback. If we already renamed the live Grounded2 tree out to
                // prevDir but couldn't get staging into place, restore the
                // original so the customer doesn't end up with NO save dir.
                if (savesMovedAside && Directory.Exists(prevDir) && !Directory.Exists(saveGamesDir))
                {
                    try { Directory.Move(prevDir, saveGamesDir); }
                    catch (Exception rollbackEx)
                    {
                        _log.LogError(rollbackEx,
                            "CRITICAL: rollback of Grounded2 saves from {Prev} to {Live} failed after restore error; " +
                            "manual recovery may be required",
                            prevDir, saveGamesDir);
                    }
                }
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); } catch { }
                }
                _log.LogError(ex, "Restore failed; Grounded2 saves rolled back from {Prev}", prevDir);
                throw;
            }

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var preJson = pre is null ? "null" : $"\"{pre.SnapshotId}\"";
            _db.Audit(requestedBy, auditAction, target: pre?.SnapshotId,
                detailJson: $"{{\"pre_snapshot\":{preJson},\"source\":\"{Path.GetFileName(zipPath)}\"}}",
                unixSeconds: nowUnix);

            // The FileSystemWatcher's directory handle was opened against
            // the original Grounded2 tree; Directory.Move above replaced
            // that inode. Tear it down and re-arm against the new dir or
            // future auto-snapshots stop firing until LanternServer restart.
            // Only when auto-snapshots are on: re-arming unconditionally turned them on after
            // every restore on hosts configured with SnapshotsEnabled=false (managed hosting),
            // until LanternServer restarted. Seen on a test server on 2026-10-12.
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
            if (_opts.SnapshotsEnabled) TryStartFileWatcher();

            _log.LogInformation("Restore complete from {Zip}; pre-snapshot {Id}", zipPath, pre?.SnapshotId ?? "(none: no world before)");
            return true;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Restore failed while swapping Grounded2 saves");
            return false;
        }
        // gate released by `using` — supervisor will relaunch Grounded 2 on its
        // next loop iteration.
    }
}
