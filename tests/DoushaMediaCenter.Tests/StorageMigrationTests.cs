using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>LegacyMigration.MigrateStorages: pipeline.json ArchiveRoot / Distribution / Media become Storage rows.</summary>
public sealed class StorageMigrationTests : IDisposable
{
    private const string Secret = "legacy-secret-value";

    private readonly TestDatabase _db = new();
    private readonly StorageStore _storages;
    private readonly JsonSettings<PipelineSettings> _pipeline;
    private readonly string _root;

    public StorageMigrationTests()
    {
        _storages = new StorageStore(_db.App);
        _pipeline = new JsonSettings<PipelineSettings>(_db.App, "pipeline");
        _root = Path.Combine(_db.Directory, "legacy-nas");
        // The legacy folder is never created: the migration must work on DB rows alone.
    }

    public void Dispose() => _db.Dispose();

    private StorageSettings Legacy => _pipeline.Value.Storage;

    private void SetUpLegacy(bool distribution = true)
    {
        Legacy.ArchiveRoot = _root;
        Legacy.Media = new S3Location
        {
            Endpoint = "http://minio.lan:9000", Bucket = "media", AccessKeyId = "MAK", SecretAccessKey = Secret, Region = "eu-west-1",
        };
        if (distribution)
            Legacy.Distribution = new S3Location { Endpoint = "https://dist.example.com", Bucket = "dist", AccessKeyId = "DAK", SecretAccessKey = Secret };
    }

    private void Migrate() => LegacyMigration.MigrateStorages(_storages, _db.Database, _pipeline);

    private string Text(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToString(command.ExecuteScalar() is DBNull or null ? "" : command.ExecuteScalar()) ?? "";
    }

    private string ArchivedJob(string id, bool archiveDone, bool bucketDone, JobState state = JobState.Pending)
    {
        var sha = _db.AddVideo();
        var store = new TranscodeStore(_db.Database);
        store.Add(id, sha, "Movie.MKV", null, "p", "{}", state);
        if (archiveDone)
            store.SetStage(id, new StageRecord(JobStage.Archive, StageState.Done, 100));
        if (bucketDone)
            store.SetStage(id, new StageRecord(JobStage.Bucket, StageState.Done, 100));
        return sha;
    }

    [Fact]
    public void Legacy_settings_become_storage_rows_with_roles()
    {
        SetUpLegacy();
        Migrate();

        var list = _storages.List();
        Assert.Equal(3, list.Count);
        var archive = _storages.Archive!;
        Assert.Equal((StorageKind.Local, _root), (archive.Kind, archive.Path));

        var media = list.Single(s => s.Bucket == "media");
        Assert.Equal(StorageKind.S3, media.Kind);
        Assert.Equal(("minio.lan:9000", true, "eu-west-1", "MAK"), (media.Endpoint, media.UseHttp, media.Region, media.AccessKeyId));
        Assert.Equal(Secret, media.SecretAccessKey);
        Assert.Equal((AccessMode.Backend, Delivery.Hmac, true, false), (media.AccessMode, media.Delivery, media.IsDefaultStreaming, media.IsArchive));
        Assert.Equal(media.Id, _storages.DefaultStreaming!.Id);

        var distribution = list.Single(s => s.Bucket == "dist");
        Assert.Equal(("dist.example.com", false, AccessMode.None, false), (distribution.Endpoint, distribution.UseHttp, distribution.AccessMode, distribution.IsDefaultStreaming));
    }

    [Fact]
    public void An_empty_endpoint_means_aws_and_the_same_bucket_is_not_added_twice()
    {
        Legacy.Media = new S3Location { Bucket = "both", AccessKeyId = "AK", SecretAccessKey = Secret };
        Legacy.Distribution = new S3Location { Bucket = "both", AccessKeyId = "AK", SecretAccessKey = Secret };
        Migrate();
        var only = Assert.Single(_storages.List());
        Assert.Equal("s3.amazonaws.com", only.Endpoint);
        // Without an archive root the bucket must not become the archive.
        Assert.Null(_storages.Archive);
        Assert.False(only.IsArchive);
    }

    [Fact]
    public void Secrets_are_protected_in_the_table_and_the_legacy_values_are_cleared()
    {
        SetUpLegacy();
        Migrate();

        using (var connection = _db.App.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT group_concat(coalesce(SecretAccessKey, '')) FROM Storage";
            var raw = (string)command.ExecuteScalar()!;
            Assert.DoesNotContain(Secret, raw);
            Assert.Contains("dpapi:", raw);
        }

        Assert.Null(Legacy.ArchiveRoot);
        Assert.False(Legacy.Media.IsConfigured);
        Assert.False(Legacy.Distribution.IsConfigured);
        // Saved: a fresh load of the pipeline setting has nothing left, and no secret text anywhere in app.db's Setting row.
        var reloaded = new JsonSettings<PipelineSettings>(_db.App, "pipeline");
        Assert.Null(reloaded.Value.Storage.ArchiveRoot);
        Assert.False(reloaded.Value.Storage.Media.IsConfigured);
        using var check = _db.App.Open();
        using var select = check.CreateCommand();
        select.CommandText = "SELECT Value FROM Setting WHERE Key = 'pipeline'";
        Assert.DoesNotContain(Secret, (string)select.ExecuteScalar()!);
    }

    [Fact]
    public void Running_twice_changes_nothing()
    {
        SetUpLegacy();
        ArchivedJob("job", archiveDone: true, bucketDone: true);
        Migrate();
        var first = _storages.List().Select(s => s.Id).ToList();
        var fileState = Text("SELECT group_concat(ArchivePath) FROM File");

        // Even if the settings come back (an old file restored), the same places are found, not added again.
        SetUpLegacy();
        Migrate();
        Assert.Equal(first, _storages.List().Select(s => s.Id).ToList());
        Assert.Equal(fileState, Text("SELECT group_concat(ArchivePath) FROM File"));
        Assert.Null(Legacy.ArchiveRoot);

        // And with nothing legacy left it is a plain no-op.
        Migrate();
        Assert.Equal(first, _storages.List().Select(s => s.Id).ToList());
    }

    [Fact]
    public void Nothing_legacy_leaves_the_storage_table_empty()
    {
        Migrate();
        Assert.Empty(_storages.List());
    }

    [Fact]
    public void Archived_files_get_their_old_layout_path_and_the_archive_storage()
    {
        SetUpLegacy();
        var done = ArchivedJob("done", archiveDone: true, bucketDone: false);
        var notDone = ArchivedJob("fresh", archiveDone: false, bucketDone: false, JobState.Pending);
        Migrate();

        var archive = _storages.Archive!;
        Assert.Equal($"{archive.Id}|{done[..2]}/{done}.mkv", Text("SELECT ArchiveStorageId || '|' || ArchivePath FROM File WHERE Sha256 = $s", ("$s", done)));
        Assert.Equal("", Text("SELECT coalesce(ArchivePath, '') FROM File WHERE Sha256 = $s", ("$s", notDone)));
        // Rows only: the folder was never created.
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void An_existing_archive_path_is_kept()
    {
        SetUpLegacy();
        var sha = ArchivedJob("job", archiveDone: true, bucketDone: false);
        _db.Execute("UPDATE File SET ArchiveStorageId = 'x', ArchivePath = 'custom.mkv' WHERE Sha256 = $s", ("$s", sha));
        Migrate();
        Assert.Equal("x|custom.mkv", Text("SELECT ArchiveStorageId || '|' || ArchivePath FROM File WHERE Sha256 = $s", ("$s", sha)));
    }

    [Fact]
    public void Staged_sources_of_unfinished_jobs_point_at_the_distribution_storage()
    {
        SetUpLegacy();
        ArchivedJob("running", archiveDone: true, bucketDone: true);
        ArchivedJob("no-bucket", archiveDone: true, bucketDone: false);
        ArchivedJob("finished", archiveDone: true, bucketDone: true, JobState.Completed);
        Migrate();

        var distribution = _storages.List().Single(s => s.Bucket == "dist");
        Assert.Equal(distribution.Id, Text("SELECT SourceStorageId FROM TranscodeJob WHERE Id = 'running'"));
        Assert.Equal("", Text("SELECT coalesce(SourceStorageId, '') FROM TranscodeJob WHERE Id = 'no-bucket'"));
        Assert.Equal("", Text("SELECT coalesce(SourceStorageId, '') FROM TranscodeJob WHERE Id = 'finished'"));
    }

    [Fact]
    public void When_both_buckets_are_the_same_the_media_storage_holds_the_staged_sources()
    {
        Legacy.ArchiveRoot = _root;
        var location = new S3Location { Bucket = "one", AccessKeyId = "AK", SecretAccessKey = Secret, Endpoint = "s3.example" };
        Legacy.Media = location;
        Legacy.Distribution = new S3Location { Bucket = "one", AccessKeyId = "AK", SecretAccessKey = Secret, Endpoint = "s3.example" };
        ArchivedJob("running", archiveDone: true, bucketDone: true);
        Migrate();
        var media = _storages.DefaultStreaming!;
        Assert.Equal(2, _storages.List().Count);
        Assert.Equal(media.Id, Text("SELECT SourceStorageId FROM TranscodeJob WHERE Id = 'running'"));
    }

    [Fact]
    public void Outputs_without_a_storage_are_filled_with_the_media_storage()
    {
        SetUpLegacy();
        var sha = _db.AddVideo();
        _db.Execute("INSERT INTO TranscodeOutput (Id, Sha256, JobId, Prefix, Manifest, CompletedAt) VALUES ('o1', $s, 'j', 'media/x/', '{}', 1)", ("$s", sha));
        _db.Execute("INSERT INTO TranscodeOutput (Id, Sha256, JobId, StorageId, Prefix, Manifest, CompletedAt) VALUES ('o2', $s, 'j2', 'other', 'media/y/', '{}', 2)", ("$s", sha));
        Migrate();
        Assert.Equal(_storages.DefaultStreaming!.Id, Text("SELECT StorageId FROM TranscodeOutput WHERE Id = 'o1'"));
        Assert.Equal("other", Text("SELECT StorageId FROM TranscodeOutput WHERE Id = 'o2'"));
    }

    [Fact]
    public void Existing_storages_are_reused_not_duplicated()
    {
        var existing = _storages.Add(StorageRecord.New(StorageKind.Local) with { Path = _root.ToUpperInvariant() });
        SetUpLegacy(distribution: false);
        Migrate();
        Assert.Equal(2, _storages.List().Count);
        Assert.Equal(existing.Id, _storages.Archive!.Id);
    }

    [Fact]
    public void Migrated_database_leaves_the_pipeline_usable_for_adding()
    {
        SetUpLegacy();
        Migrate();
        var tasks = new Tasks.TaskCenter();
        var service = new TranscodeService(_db.Database, _pipeline, tasks, new Library.FileRegistry(_db.Database, tasks), _storages);
        Assert.Null(service.AddBlockedReason);
    }
}
