using DoushaMediaCenter.Storages;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

/// <summary>The Storage table in app.db: protected secrets, archive and default-streaming rules, names.</summary>
public sealed class StorageStoreTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly StorageStore _store;

    public StorageStoreTests() => _store = new StorageStore(_db.App);

    public void Dispose() => _db.Dispose();

    private StorageRecord Local(string path) => _store.Add(StorageRecord.New(StorageKind.Local) with { Path = path });

    private StorageRecord S3(string bucket, AccessMode mode = AccessMode.Backend, string secret = "secret-1", string? token = null) =>
        _store.Add(StorageRecord.New(StorageKind.S3) with
        {
            Bucket = bucket, Endpoint = "s3.example", AccessKeyId = "AK", SecretAccessKey = secret, SessionToken = token,
            AccessMode = mode, Delivery = mode == AccessMode.None ? null : Delivery.Hmac,
        });

    private string Raw(string id, string column)
    {
        using var connection = _db.App.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {column} FROM Storage WHERE Id = $id";
        command.Parameters.AddWithValue("$id", id);
        return (string)command.ExecuteScalar()!;
    }

    [Fact]
    public void Secrets_are_stored_protected_and_read_back_in_plain_text()
    {
        var added = S3("media", secret: "super-secret-key", token: "session-token-xyz");

        var rawSecret = Raw(added.Id, "SecretAccessKey");
        var rawToken = Raw(added.Id, "SessionToken");
        Assert.StartsWith("dpapi:", rawSecret);
        Assert.StartsWith("dpapi:", rawToken);
        Assert.DoesNotContain("super-secret-key", rawSecret);
        Assert.DoesNotContain("session-token-xyz", rawToken);

        var back = _store.Get(added.Id)!;
        Assert.Equal("super-secret-key", back.SecretAccessKey);
        Assert.Equal("session-token-xyz", back.SessionToken);
        Assert.Equal("AK", back.AccessKeyId);

        // An update protects again; it never leaves plain text in the table.
        _store.Update(back with { SecretAccessKey = "rotated" });
        Assert.StartsWith("dpapi:", Raw(added.Id, "SecretAccessKey"));
        Assert.Equal("rotated", _store.Get(added.Id)!.SecretAccessKey);
    }

    [Fact]
    public void The_first_storage_becomes_the_archive_and_later_ones_do_not()
    {
        Assert.Null(_store.Archive);
        var first = Local(Path.Combine(_db.Directory, "nas"));
        var second = S3("media");
        Assert.True(_store.Get(first.Id)!.IsArchive);
        Assert.False(_store.Get(second.Id)!.IsArchive);
        Assert.Equal(first.Id, _store.Archive!.Id);
    }

    [Fact]
    public void Add_ignores_role_flags_of_the_record_and_names_it_by_default()
    {
        Local(Path.Combine(_db.Directory, "first"));
        S3("second"); // already holds the pictures
        var added = _store.Add(StorageRecord.New(StorageKind.S3) with
        {
            Bucket = "bkt", Endpoint = "e", IsArchive = true, IsDefaultStreaming = true, AccessMode = AccessMode.Backend,
        });
        Assert.False(added.IsArchive);
        Assert.False(added.IsDefaultStreaming);
        Assert.Equal("bkt", added.Name);
        Assert.Equal(2, added.SortOrder);
        Assert.Equal(["first", "second", "bkt"], _store.List().Select(s => s.Name));
    }

    [Fact]
    public void Set_archive_moves_the_flag_and_keeps_exactly_one()
    {
        var a = Local(Path.Combine(_db.Directory, "a"));
        var b = S3("b");
        _store.SetArchive(b.Id);
        Assert.Equal(b.Id, _store.Archive!.Id);
        Assert.Equal(1, _store.List().Count(s => s.IsArchive));
        Assert.False(_store.Get(a.Id)!.IsArchive);
        Assert.Throws<InvalidOperationException>(() => _store.SetArchive("missing"));
        // The failed call rolled back: the archive is still there.
        Assert.Equal(b.Id, _store.Archive!.Id);
    }

    [Fact]
    public void The_database_allows_only_one_archive_and_one_default_streaming_storage()
    {
        var a = S3("a");
        var b = S3("b");
        Assert.Equal(a.Id, _store.ImageStorage!.Id);
        using var connection = _db.App.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Storage SET IsDefaultStreaming = 1 WHERE Id = $id";
        command.Parameters.AddWithValue("$id", b.Id);
        Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
    }

    [Fact]
    public void The_image_storage_is_the_first_with_external_access_and_is_kept()
    {
        var local = Local(Path.Combine(_db.Directory, "nas"));
        var closed = S3("closed", AccessMode.None);
        Assert.Null(_store.ImageStorage);
        var open = S3("open");
        var later = S3("later");
        Assert.Equal(open.Id, _store.ImageStorage!.Id);

        var e = Assert.Throws<InvalidOperationException>(() => _store.SetImageStorage(local.Id));
        Assert.Equal("只能选择已开启外部访问的 R2 或 S3 存储", e.Message);
        Assert.Throws<InvalidOperationException>(() => _store.SetImageStorage(closed.Id));
        // An earlier storage opened up afterwards does not take the pictures over; losing the holder does.
        _store.SetAccess(closed.Id, AccessMode.Backend, Delivery.Hmac, null, null);
        Assert.Equal(open.Id, _store.ImageStorage!.Id);
        _store.SetAccess(closed.Id, AccessMode.None, null, null, null);
        _store.Delete(open.Id);
        Assert.Equal(later.Id, _store.ImageStorage!.Id);
    }

    [Fact]
    public void Turning_external_access_off_clears_the_default_streaming_role_and_the_delivery()
    {
        var s3 = S3("open");
        _store.SetImageStorage(s3.Id);
        _store.SetAccess(s3.Id, AccessMode.Backend, Delivery.Proxy, null, "public, max-age=1");
        var proxied = _store.Get(s3.Id)!;
        Assert.Equal((AccessMode.Backend, Delivery.Proxy, "public, max-age=1"), (proxied.AccessMode, proxied.Delivery, proxied.CacheControl));
        Assert.True(proxied.IsDefaultStreaming);

        _store.SetAccess(s3.Id, AccessMode.None, Delivery.Hmac, 3600, null);
        var off = _store.Get(s3.Id)!;
        Assert.Equal(AccessMode.None, off.AccessMode);
        Assert.Null(off.Delivery);
        Assert.False(off.IsDefaultStreaming);
        Assert.Null(_store.ImageStorage);
    }

    [Fact]
    public void Hmac_lifetime_is_kept()
    {
        var s3 = S3("open");
        _store.SetAccess(s3.Id, AccessMode.Worker, Delivery.Hmac, 6 * 3600, null);
        Assert.Equal((6 * 3600, AccessMode.Worker), (_store.Get(s3.Id)!.HmacTtlSeconds, _store.Get(s3.Id)!.AccessMode));
    }

    [Fact]
    public void Update_changes_everything_but_id_and_creation_time()
    {
        var added = S3("old");
        _store.Update(added with { Bucket = "new", Name = "改名", Region = "eu-west-1", UseHttp = true, ForcePathStyle = false, CreatedAt = DateTimeOffset.UnixEpoch });
        var back = _store.Get(added.Id)!;
        Assert.Equal(("new", "改名", "eu-west-1", true, false), (back.Bucket, back.Name, back.Region, back.UseHttp, back.ForcePathStyle));
        Assert.Equal(added.CreatedAt.ToUnixTimeMilliseconds(), back.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void Delete_removes_the_row_and_the_last_storage_can_go()
    {
        var only = Local(Path.Combine(_db.Directory, "nas"));
        _store.Delete(only.Id);
        Assert.Empty(_store.List());
        Assert.Null(_store.Archive);
        // The next one added becomes the archive again.
        Assert.True(Local(Path.Combine(_db.Directory, "nas2")).IsArchive);
    }

    [Fact]
    public void Every_write_raises_changed()
    {
        var count = 0;
        _store.Changed += () => count++;
        var s3 = S3("a");
        _store.SetArchive(s3.Id);
        _store.SetImageStorage(s3.Id);
        _store.SetAccess(s3.Id, AccessMode.Backend, Delivery.Hmac, 3600, null);
        _store.Update(s3 with { Name = "x" });
        _store.Delete(s3.Id);
        Assert.Equal(6, count);
    }

    [Theory]
    [InlineData("s3.us-east-005.backblazeb2.com", "media(Backblazeb2)")]
    [InlineData("s3.amazonaws.com", "media(Amazonaws)")]
    [InlineData("s3.example.com.cn:9000", "media(Example)")]
    [InlineData("192.168.1.5:9000", "media(192.168.1.5)")]
    [InlineData("nas:9000", "media(nas)")]
    public void An_S3_location_names_the_bucket_and_the_provider(string endpoint, string expected) =>
        Assert.Equal(expected, (StorageRecord.New(StorageKind.S3) with { Bucket = "media", Endpoint = endpoint }).Location);

    [Fact]
    public void Rename_changes_only_the_name()
    {
        var before = _store.Get(S3("media", secret: "keep-me").Id)!;
        var changes = 0;
        _store.Changed += () => changes++;
        _store.Rename(before.Id, "  家里的桶 ");
        Assert.Equal(before with { Name = "家里的桶" }, _store.Get(before.Id));
        Assert.Throws<InvalidOperationException>(() => _store.Rename(before.Id, " "));
        Assert.Equal(1, changes);
    }

    [Theory]
    [InlineData(StorageKind.Local, @"\\nas\MediaArchive", "MediaArchive")]
    [InlineData(StorageKind.Local, @"E:\Media\Archive\", "Archive")]
    [InlineData(StorageKind.Local, "/mnt/nas/media", "media")]
    [InlineData(StorageKind.Local, @"E:\", @"E:\")]
    [InlineData(StorageKind.S3, "ignored", "my-bucket")]
    public void Default_names_follow_the_location(StorageKind kind, string path, string expected)
    {
        var record = StorageRecord.New(kind) with { Path = path, Bucket = "my-bucket" };
        Assert.Equal(expected, StorageStore.DefaultName(record));
    }

    [Fact]
    public void Record_helpers_describe_the_storage()
    {
        var s3 = StorageRecord.New(StorageKind.S3) with { Endpoint = "s3.example", UseHttp = true, Path = " /pre/fix/ " };
        Assert.Equal("http://s3.example", s3.ServiceUrl);
        Assert.Equal("pre/fix", s3.ArchivePrefix);
        Assert.Equal("us-east-1", s3.EffectiveRegion);
        Assert.False(s3.CanStream);
        Assert.True((s3 with { AccessMode = AccessMode.Backend }).CanStream);
        Assert.Equal("archive", (s3 with { Path = null }).ArchivePrefix);
        Assert.Equal("", (StorageRecord.New(StorageKind.Local) with { Path = "x" }).ArchivePrefix);
        Assert.False((StorageRecord.New(StorageKind.Local) with { AccessMode = AccessMode.Backend }).CanStream);
        Assert.Equal("archive/未分类/u.mkv", ArchiveAccess.FullKey(s3 with { Path = null }, "未分类/u.mkv"));
        Assert.Equal("未分类/u.mkv", ArchiveAccess.FullKey(StorageRecord.New(StorageKind.Local), "未分类/u.mkv"));
    }
}
