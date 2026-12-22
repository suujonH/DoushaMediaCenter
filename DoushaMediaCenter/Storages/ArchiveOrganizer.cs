using System.Runtime.Versioning;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Storages;

/// <summary>One archived file to rename inside the archive storage.</summary>
public sealed record ArchiveMove(string Sha256, string FromKey, string ToKey);

/// <summary>
/// Renames archived files so their keys follow <see cref="ArchiveNaming"/>. Targets are computed from the DB only;
/// a file is moved inside the archive storage (never overwriting) and the DB is updated only after the move succeeded.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ArchiveOrganizer(ResourceDatabase database, StorageStore storages,
    Func<StorageRecord, IStorageClient> factory, TaskCenter tasks)
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(2);

    private readonly LibraryStore _library = new(database);
    private readonly FileStore _files = new(database);
    private readonly ScrapeStore _scrapes = new(database);
    private readonly object _gate = new();
    private Timer? _timer;
    private bool _running;
    private bool _again;

    /// <summary>Asks for a pass over all archived files; calls within 2 seconds merge into one.</summary>
    public void RequestAll()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = new Timer(_ => Fire(), null, Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The key the file should have, from the DB only; null without an archive storage or when not archived there.</summary>
    public string? TargetKey(string sha256)
    {
        if (storages.Archive is not { } archive || _files.GetArchive(sha256) is not { } current || current.StorageId != archive.Id
            || _files.GetUid(sha256) is not { } uid)
            return null;
        return DesiredKey(archive, sha256, uid, current.Key, Numbers());
    }

    private IReadOnlyDictionary<string, string> Numbers() => _scrapes.ValuesOf(Scraping.MetaFields.Number);

    private string DesiredKey(StorageRecord archive, string sha256, string uid, string currentKey, IReadOnlyDictionary<string, string> numbers)
    {
        var chain = _library.PrimaryItemOf(sha256) is { } item ? _library.Chain(item.Id) : [];
        var position = chain.Count > 0 ? _library.PositionOf(chain[0]) : 1;
        var count = chain.Count > 0 ? _library.VideoCount(chain[0]) : 0;
        return ArchiveAccess.FullKey(archive, ArchiveNaming.RelativePath(uid, Path.GetExtension(currentKey), chain, position, count, numbers));
    }

    private void Fire()
    {
        lock (_gate)
        {
            if (_running)
            {
                // One pass at a time: run again once the current one has finished.
                _again = true;
                return;
            }
            _running = true;
        }
        try
        {
            var moves = Plan(out var archive);
            if (moves.Count == 0 || archive == null)
            {
                Finished();
                return;
            }
            // Completion fires for any end (also a cancel before it ever started), so the gate cannot stay closed.
            var task = tasks.Enqueue(new OrganizeTask(this, archive, moves));
            _ = task.Completion.ContinueWith(_ => Finished(), TaskScheduler.Default);
        }
        catch (Exception e)
        {
            Log.Warning("Archive", $"Organizing the archive failed: {e.Message}");
            Finished();
        }
    }

    private void Finished()
    {
        bool again;
        lock (_gate)
        {
            _running = false;
            again = _again;
            _again = false;
        }
        if (again)
            RequestAll();
    }

    private List<ArchiveMove> Plan(out StorageRecord? archive)
    {
        var moves = new List<ArchiveMove>();
        archive = storages.Archive;
        if (archive == null)
            return moves;

        var rows = new List<(string Sha, string Uid, string Key)>();
        var active = new HashSet<string>();
        using (var connection = database.Open())
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT Sha256, Uid, ArchivePath FROM File WHERE ArchivePath IS NOT NULL AND ArchiveStorageId = $storage";
                command.Parameters.AddWithValue("$storage", archive.Id);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    if (!reader.IsDBNull(1))
                        rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
            // A file whose Archive stage is running is being written right now.
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT j.Sha256 FROM TranscodeJob j JOIN JobStage s ON s.JobId = j.Id " +
                                      "WHERE s.Stage = 'Archive' AND s.State = 'Running'";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    active.Add(reader.GetString(0));
            }
        }

        // Every key in use (case-insensitive: the archive may be a Windows folder) plus the targets handed out so far.
        var taken = new HashSet<string>(rows.Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
        var numbers = Numbers();
        foreach (var (sha, uid, key) in rows)
        {
            if (active.Contains(sha))
                continue;
            var wanted = DesiredKey(archive, sha, uid, key, numbers);
            if (wanted == key)
                continue;

            var target = wanted;
            var ext = Path.GetExtension(wanted);
            var stem = wanted[..^ext.Length];
            for (var n = 2; !string.Equals(target, key, StringComparison.OrdinalIgnoreCase)
                            && taken.Contains(target); n++)
                target = $"{stem} ({n}){ext}";
            // Already at the first free name (e.g. "X (2)" while "X" belongs to another file).
            if (string.Equals(target, key, StringComparison.OrdinalIgnoreCase))
                continue;

            taken.Add(target);
            moves.Add(new ArchiveMove(sha, key, target));
        }
        return moves;
    }

    private async Task RunMovesAsync(StorageRecord archive, IReadOnlyList<ArchiveMove> moves, TaskProgress progress, CancellationToken ct)
    {
        using var client = factory(archive);
        var done = 0;
        foreach (var move in moves)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report((double)done / moves.Count, $"{done} / {moves.Count}");
            done++;
            try
            {
                // The DB may have changed since planning: move only if the file is still where we planned.
                if (_files.GetArchive(move.Sha256) is not { } now || now.StorageId != archive.Id || now.Key != move.FromKey)
                    continue;
                // MoveAsync on object storage would overwrite; never touch an existing target.
                if (await client.GetSizeAsync(move.ToKey, ct) != null)
                {
                    Log.Warning("Archive", $"Not renaming {move.FromKey}: target already exists: {move.ToKey}");
                    continue;
                }
                await client.MoveAsync(move.FromKey, move.ToKey, ct);
                // DB only after the move succeeded.
                _files.SetArchive(move.Sha256, archive.Id, move.ToKey);
                Log.Info("Archive", $"Renamed archive {move.FromKey} -> {move.ToKey}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                Log.Warning("Archive", $"Could not rename {move.FromKey} to {move.ToKey}: {e.Message}");
            }
        }
        progress.Report(1, $"{moves.Count} / {moves.Count}");
    }

    private sealed class OrganizeTask(ArchiveOrganizer owner, StorageRecord archive, IReadOnlyList<ArchiveMove> moves)
        : TrackedTask(TaskKind.Upload, $"整理归档 · {moves.Count} 个文件")
    {
        public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Transfer];

        protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
        {
            await owner.RunMovesAsync(archive, moves, progress, cancellationToken);
            // When episodes move up by one, each target was still held by the next file and got a " (2)": now it is free.
            for (var pass = 0; pass < 3 && owner.Plan(out var now) is { Count: > 0 } rest && now?.Id == archive.Id; pass++)
                await owner.RunMovesAsync(now, rest, progress, cancellationToken);
        }
    }
}
