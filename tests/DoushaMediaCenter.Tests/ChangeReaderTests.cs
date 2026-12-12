using System.Text.Json.Nodes;
using DoushaMediaCenter.Sync;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

public sealed class ChangeReaderTests : IDisposable
{
    const string UnsortedLibrary = "00000000-0000-4000-8000-000000000001";

    readonly TestDatabase _db = new();
    readonly ChangeReader _reader;

    public ChangeReaderTests()
    {
        _reader = new ChangeReader(_db.Database);
        Clear();
    }

    public void Dispose() => _db.Dispose();

    void Clear() => _db.Execute("DELETE FROM ChangeLog");

    void AddFile(string sha, long size = 1) =>
        _db.Execute("INSERT INTO File (Sha256, Uid, Size, LastModified, Mime) VALUES ($s, $u, $size, 0, 'video/mp4')",
            ("$s", sha), ("$u", "u-" + sha), ("$size", size));

    long Count(string sql)
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    static RemoteChange FileChange(long seq, string sha, long size, string op = "U") =>
        new(seq, "File", new JsonArray(sha), op,
            op == "D" ? null : new JsonObject
            {
                ["Sha256"] = sha, ["Uid"] = "remote-" + sha, ["Size"] = size, ["LastModified"] = 5L,
                ["Mime"] = "video/mp4", ["OutputId"] = null,
            });

    [Fact]
    public void Read_keeps_only_the_last_change_per_key_with_the_current_row()
    {
        AddFile("aa", 1);
        _db.Execute("UPDATE File SET Size = 2 WHERE Sha256 = 'aa'");
        _db.Execute("UPDATE File SET Size = 3 WHERE Sha256 = 'aa'");
        AddFile("bb", 9);

        var (changes, upTo) = _reader.Read(0);

        Assert.Equal(2, changes.Count);
        var aa = changes.Single(c => c.Key[0]!.GetValue<string>() == "aa");
        Assert.Equal("File", aa.Table);
        Assert.Equal("U", aa.Op);
        Assert.Equal(3, aa.Row!["Size"]!.GetValue<long>());
        Assert.Equal(_reader.LastSeq(), upTo);
        // Ordered by the last change of each key: aa was last touched before bb was inserted.
        Assert.Equal("aa", changes[0].Key[0]!.GetValue<string>());
    }

    [Fact]
    public void Read_reports_a_row_that_no_longer_exists_as_delete()
    {
        AddFile("aa");
        _db.Execute("DELETE FROM File WHERE Sha256 = 'aa'");

        var (changes, _) = _reader.Read(0);

        var change = Assert.Single(changes);
        Assert.Equal("D", change.Op);
        Assert.Null(change.Row);
    }

    [Fact]
    public void Read_reports_a_missing_row_as_delete_even_when_the_log_says_update()
    {
        AddFile("aa");
        // Bypass the triggers' view of the world: remove the row but keep only the insert entry.
        var seq = _reader.LastSeq();
        _db.Execute("DELETE FROM File WHERE Sha256 = 'aa'");
        _db.Execute("DELETE FROM ChangeLog WHERE Seq > $s", ("$s", seq));

        var change = Assert.Single(_reader.Read(0).Changes);
        Assert.Equal("D", change.Op);
        Assert.Null(change.Row);
    }

    [Fact]
    public void Read_reports_composite_keys_and_value_types()
    {
        AddFile("aa");
        _db.Execute("INSERT INTO Item (Id, LibraryId, Kind, Name, DateCreated, DateModified, CommunityRating) " +
                    $"VALUES ('i1', '{UnsortedLibrary}', 'Video', 'N', 1, 2, 7.5)");
        _db.Execute("INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ('i1', 'main', 'aa')");

        var (changes, _) = _reader.Read(0);

        var link = changes.Single(c => c.Table == "ItemFile");
        Assert.Equal(["i1", "main"], link.Key.Select(k => k!.GetValue<string>()));
        var item = changes.Single(c => c.Table == "Item").Row!;
        Assert.Equal(7.5, item["CommunityRating"]!.GetValue<double>());
        Assert.Equal(1, item["DateCreated"]!.GetValue<long>());
        Assert.Null(item["Overview"]);
    }

    [Fact]
    public void Read_respects_the_limit_and_resumes_after_UpToSeq()
    {
        for (var i = 0; i < 5; i++)
            AddFile("f" + i);

        var (first, upTo) = _reader.Read(0, limit: 2);
        Assert.Equal(2, first.Count);
        Assert.True(upTo < _reader.LastSeq());

        var (rest, last) = _reader.Read(upTo);
        Assert.Equal(3, rest.Count);
        Assert.Equal(_reader.LastSeq(), last);
    }

    [Fact]
    public void Read_with_nothing_pending_returns_afterSeq()
    {
        AddFile("aa");
        var seq = _reader.LastSeq();

        var (changes, upTo) = _reader.Read(seq);

        Assert.Empty(changes);
        Assert.Equal(seq, upTo);
    }

    [Fact]
    public void Local_only_columns_are_neither_logged_nor_read()
    {
        AddFile("aa");
        var seq = _reader.LastSeq();

        _db.Execute("UPDATE File SET LocalPath = 'x', ArchiveStorageId = 's', ArchivePath = 'p', Imported = 1 WHERE Sha256 = 'aa'");

        Assert.Equal(seq, _reader.LastSeq());
        var row = _reader.Read(0).Changes.Single().Row!;
        Assert.False(row.ContainsKey("LocalPath"));
        Assert.False(row.ContainsKey("ArchivePath"));
        Assert.False(row.ContainsKey("Imported"));
    }

    [Fact]
    public void Prune_removes_pushed_entries_only()
    {
        AddFile("aa");
        var seq = _reader.LastSeq();
        AddFile("bb");

        _reader.Prune(seq);

        Assert.Equal(1, Count("SELECT count(*) FROM ChangeLog"));
        var change = Assert.Single(_reader.Read(0).Changes);
        Assert.Equal("bb", change.Key[0]!.GetValue<string>());
    }

    [Fact]
    public void LastSeq_never_drops_after_Prune()
    {
        AddFile("aa");
        AddFile("bb");
        var seq = _reader.LastSeq();
        Assert.True(seq > 0);

        _reader.Prune(seq);
        Assert.Equal(0, Count("SELECT count(*) FROM ChangeLog"));
        Assert.Equal(seq, _reader.LastSeq());

        AddFile("cc");
        Assert.True(_reader.LastSeq() > seq);
    }

    [Fact]
    public void Snapshot_pages_each_table()
    {
        for (var i = 0; i < 5; i++)
            AddFile("f" + i);

        var pages = _reader.Snapshot(pageSize: 2).ToList();

        var files = pages.Where(p => p.Table == "File").Select(p => p.Rows.Count).ToList();
        Assert.Equal([2, 2, 1], files);
        var library = Assert.Single(pages, p => p.Table == "Library");
        Assert.Equal("未分类", library.Rows.Single()["Name"]!.GetValue<string>());
        Assert.All(pages, p => Assert.NotEmpty(p.Rows)); // empty tables yield nothing
        Assert.DoesNotContain(pages, p => p.Table == "Item");
    }

    [Fact]
    public void Snapshot_with_an_exact_multiple_has_no_empty_trailing_page()
    {
        for (var i = 0; i < 4; i++)
            AddFile("f" + i);

        var files = _reader.Snapshot(pageSize: 2).Where(p => p.Table == "File").Select(p => p.Rows.Count);
        Assert.Equal([2, 2], files);
    }

    [Fact]
    public void Snapshot_holds_no_lock_between_pages()
    {
        for (var i = 0; i < 5; i++)
            AddFile("f" + i);

        var seen = 0;
        foreach (var page in _reader.Snapshot(pageSize: 2))
        {
            if (page.Table != "File")
                continue;
            seen += page.Rows.Count;
            if (seen == 2)
            {
                // A writer on another connection must not be blocked while the caller sits on a page (journal mode delete).
                var write = Task.Run(() => AddFile("late"));
                Assert.True(write.Wait(TimeSpan.FromSeconds(5)), "write blocked by snapshot");
            }
        }

        Assert.Equal(1, Count("SELECT count(*) FROM File WHERE Sha256 = 'late'"));
        Assert.True(seen >= 5);
    }

    [Fact]
    public void Snapshot_pages_composite_keys_without_gaps_or_duplicates()
    {
        _db.Execute("INSERT INTO Item (Id, LibraryId, Kind, Name, DateCreated, DateModified) " +
                    $"VALUES ('i1', '{UnsortedLibrary}', 'Video', 'N', 1, 2)");
        string[] roles = ["a", "b", "c", "d", "e"];
        foreach (var role in roles)
        {
            AddFile("s-" + role);
            _db.Execute("INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ('i1', $r, $s)", ("$r", role), ("$s", "s-" + role));
        }

        var rows = _reader.Snapshot(pageSize: 2).Where(p => p.Table == "ItemFile").SelectMany(p => p.Rows)
            .Select(r => r["Role"]!.GetValue<string>()).ToList();

        Assert.Equal(roles, rows);
    }

    [Fact]
    public void ApplyRemote_upserts_and_leaves_no_ChangeLog_echo()
    {
        AddFile("local"); // pending local change must survive
        var pending = Count("SELECT count(*) FROM ChangeLog");

        var applied = Apply([FileChange(1, "new", 42)], pushedSeq: _reader.LastSeq());

        Assert.Equal(1, applied);
        Assert.Equal(42, Count("SELECT Size FROM File WHERE Sha256 = 'new'"));
        Assert.Equal("remote-new", ScalarText("SELECT Uid FROM File WHERE Sha256 = 'new'"));
        Assert.Equal(pending, Count("SELECT count(*) FROM ChangeLog"));
    }

    [Fact]
    public void ApplyRemote_updates_an_existing_row_without_echo()
    {
        AddFile("aa", 1);
        var pushed = _reader.LastSeq();
        _reader.Prune(pushed);

        Apply([FileChange(1, "aa", 77)], pushed);

        Assert.Equal(77, Count("SELECT Size FROM File WHERE Sha256 = 'aa'"));
        Assert.Equal(0, Count("SELECT count(*) FROM ChangeLog"));
    }

    [Fact]
    public void ApplyRemote_skips_keys_with_an_unpushed_local_change()
    {
        AddFile("aa", 1);
        var pushed = _reader.LastSeq() - 1; // the insert is not pushed yet

        var applied = Apply([FileChange(1, "aa", 99), FileChange(2, "bb", 5)], pushed);

        Assert.Equal(1, applied);
        Assert.Equal(1, Count("SELECT Size FROM File WHERE Sha256 = 'aa'"));
        Assert.Equal(1, Count("SELECT count(*) FROM File WHERE Sha256 = 'bb'"));
    }

    [Fact]
    public void ApplyRemote_applies_a_key_whose_local_change_was_pushed()
    {
        AddFile("aa", 1);
        var pushed = _reader.LastSeq();

        Assert.Equal(1, Apply([FileChange(1, "aa", 99)], pushed));
        Assert.Equal(99, Count("SELECT Size FROM File WHERE Sha256 = 'aa'"));
    }

    [Fact]
    public void ApplyRemote_skips_a_remote_delete_of_a_locally_changed_row()
    {
        AddFile("aa", 1);

        Assert.Equal(0, Apply([FileChange(1, "aa", 0, "D")], pushedSeq: 0));
        Assert.Equal(1, Count("SELECT count(*) FROM File WHERE Sha256 = 'aa'"));
    }

    [Fact]
    public void ApplyRemote_deletes_rows_without_echo()
    {
        AddFile("aa");
        var pushed = _reader.LastSeq();
        _reader.Prune(pushed);

        Assert.Equal(1, Apply([FileChange(1, "aa", 0, "D")], pushed));

        Assert.Equal(0, Count("SELECT count(*) FROM File"));
        Assert.Equal(0, Count("SELECT count(*) FROM ChangeLog"));
    }

    [Fact]
    public void ApplyRemote_defers_foreign_keys_so_children_may_arrive_first()
    {
        var link = new RemoteChange(1, "ItemFile", new JsonArray("i1", "main"), "U",
            new JsonObject { ["ItemId"] = "i1", ["Role"] = "main", ["Sha256"] = "aa" });
        var item = new RemoteChange(2, "Item", new JsonArray("i1"), "U",
            new JsonObject
            {
                ["Id"] = "i1", ["LibraryId"] = UnsortedLibrary, ["ParentId"] = null, ["Kind"] = "Video", ["Name"] = "N",
                ["SortOrder"] = 0L, ["DateCreated"] = 1L, ["DateModified"] = 2L,
            });

        var applied = Apply([link, item, FileChange(3, "aa", 1)], pushedSeq: 0);

        Assert.Equal(3, applied);
        Assert.Equal(1, Count("SELECT count(*) FROM ItemFile"));
        Assert.Equal(0, Count("SELECT count(*) FROM ChangeLog"));
    }

    [Fact]
    public void ApplyRemote_rolls_back_when_the_foreign_keys_stay_broken()
    {
        var link = new RemoteChange(1, "ItemFile", new JsonArray("i1", "main"), "U",
            new JsonObject { ["ItemId"] = "i1", ["Role"] = "main", ["Sha256"] = "aa" });

        Assert.Throws<SqliteException>(() => Apply([link], pushedSeq: 0));
        Assert.Equal(0, Count("SELECT count(*) FROM ItemFile"));
    }

    [Fact]
    public void ApplyRemote_ignores_unknown_tables_and_wrong_key_shapes()
    {
        var unknown = new RemoteChange(1, "Nope", new JsonArray("x"), "U", new JsonObject { ["a"] = 1L });
        var badKey = new RemoteChange(2, "File", new JsonArray("a", "b"), "U", new JsonObject());

        Assert.Equal(0, Apply([unknown, badKey], 0));
        Assert.Equal(0, Apply([], 0));
    }

    // Remote changes always arrive deserialized from the wire (JsonElement-backed nodes), so tests do the same.
    int Apply(IReadOnlyList<RemoteChange> changes, long pushedSeq)
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var wire = System.Text.Json.JsonSerializer.Deserialize<RemoteChange[]>(System.Text.Json.JsonSerializer.Serialize(changes, options), options)!;
        return _reader.ApplyRemote(wire, pushedSeq);
    }

    string? ScalarText(string sql)
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }
}
