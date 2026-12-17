using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using Microsoft.Data.Sqlite;
using System.Runtime.Versioning;

namespace DoushaMediaCenter.Storages;

/// <summary>
/// Rows of the Storage table in app.db. Secrets are stored protected (<see cref="Secrets.Protect"/>) and returned in
/// plain text; they are never logged. Every write raises <see cref="Changed"/> (on the writing thread).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StorageStore(AppDatabase database)
{
    private const string Columns =
        "Id, Kind, Name, Path, Bucket, Endpoint, Region, UseHttp, SkipTlsVerify, ForcePathStyle, AccessKeyId, SecretAccessKey, " +
        "SessionToken, IsArchive, IsDefaultStreaming, AccessMode, Delivery, HmacTtlSeconds, CacheControl, SortOrder, CreatedAt";

    public event Action? Changed;

    /// <summary>Where files go whose library sets no location of its own (设置 › 存储).</summary>
    public Func<LibraryLocations> Defaults { get; set; } = () => new();

    public IReadOnlyList<StorageRecord> List() => Query($"SELECT {Columns} FROM Storage ORDER BY SortOrder, CreatedAt");

    public StorageRecord? Get(string id) =>
        Query($"SELECT {Columns} FROM Storage WHERE Id = $id", ("$id", id)).FirstOrDefault();

    public StorageRecord? Archive =>
        Query($"SELECT {Columns} FROM Storage WHERE IsArchive = 1").FirstOrDefault();

    /// <summary>
    /// Holds the pictures of the libraries without an image location of their own; the backend also looks here for outputs
    /// without a storage. The first storage with external access gets the role and keeps it while it can stream, unless
    /// the user picks another one.
    /// </summary>
    public StorageRecord? ImageStorage =>
        Query($"SELECT {Columns} FROM Storage WHERE IsDefaultStreaming = 1").FirstOrDefault(s => s.CanStream);

    public StorageRecord Add(StorageRecord record)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var order = Scalar(connection, transaction, "SELECT coalesce(max(SortOrder), -1) + 1 FROM Storage");
        var hasArchive = Scalar(connection, transaction, "SELECT count(*) FROM Storage WHERE IsArchive = 1") > 0;
        var added = record with
        {
            Name = string.IsNullOrWhiteSpace(record.Name) ? DefaultName(record) : record.Name.Trim(),
            SortOrder = (int)order,
            CreatedAt = DateTimeOffset.UtcNow,
            // The first storage becomes the archive automatically.
            IsArchive = !hasArchive,
            IsDefaultStreaming = false,
        };
        using (var command = Command(connection, transaction,
                   $"INSERT INTO Storage ({Columns}) VALUES ($id, $kind, $name, $path, $bucket, $endpoint, $region, $useHttp, $skipTls, " +
                   "$pathStyle, $accessKey, $secret, $token, $isArchive, $isDefault, $mode, $delivery, $ttl, $cache, $order, $created)",
                   Values(added, includeKeys: true)))
            command.ExecuteNonQuery();
        transaction.Commit();
        EnsureImageStorage();
        Changed?.Invoke();
        return Get(added.Id)!;
    }

    public void Update(StorageRecord record)
    {
        var name = string.IsNullOrWhiteSpace(record.Name) ? DefaultName(record) : record.Name.Trim();
        Execute(
            "UPDATE Storage SET Kind = $kind, Name = $name, Path = $path, Bucket = $bucket, Endpoint = $endpoint, Region = $region, " +
            "UseHttp = $useHttp, SkipTlsVerify = $skipTls, ForcePathStyle = $pathStyle, AccessKeyId = $accessKey, " +
            "SecretAccessKey = $secret, SessionToken = $token, IsArchive = $isArchive, IsDefaultStreaming = $isDefault, " +
            "AccessMode = $mode, Delivery = $delivery, HmacTtlSeconds = $ttl, CacheControl = $cache, SortOrder = $order WHERE Id = $id",
            Values(record with { Name = name }, includeKeys: false));
    }

    /// <summary>The only edit a user may make to a saved storage; nothing else is written.</summary>
    public void Rename(string id, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("名称不能为空");
        Execute("UPDATE Storage SET Name = $name WHERE Id = $id", ("$id", id), ("$name", name.Trim()));
    }

    public void Delete(string id) => Execute("DELETE FROM Storage WHERE Id = $id", ("$id", id));

    public void SetArchive(string id)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var clear = Command(connection, transaction, "UPDATE Storage SET IsArchive = 0 WHERE IsArchive = 1"))
            clear.ExecuteNonQuery();
        int count;
        using (var set = Command(connection, transaction, "UPDATE Storage SET IsArchive = 1 WHERE Id = $id", ("$id", id)))
            count = set.ExecuteNonQuery();
        if (count == 0)
            throw new InvalidOperationException("存储不存在");
        transaction.Commit();
        Changed?.Invoke();
    }

    /// <summary>Gives the role to some storage when none has it; called after every write and once at startup.</summary>
    public void EnsureImageStorage()
    {
        if (ImageStorage == null && List().FirstOrDefault(s => s.CanStream) is { } first)
            AssignImageStorage(first.Id);
    }

    public void SetImageStorage(string id)
    {
        var target = Get(id) ?? throw new InvalidOperationException("存储不存在");
        if (!target.CanStream)
            throw new InvalidOperationException("只能选择已开启外部访问的 R2 或 S3 存储");
        AssignImageStorage(id);
        Changed?.Invoke();
    }

    private void AssignImageStorage(string id)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var clear = Command(connection, transaction, "UPDATE Storage SET IsDefaultStreaming = 0 WHERE IsDefaultStreaming = 1"))
            clear.ExecuteNonQuery();
        using (var set = Command(connection, transaction, "UPDATE Storage SET IsDefaultStreaming = 1 WHERE Id = $id", ("$id", id)))
            set.ExecuteNonQuery();
        transaction.Commit();
    }

    public void SetAccess(string id, AccessMode mode, Delivery? delivery, int? hmacTtlSeconds, string? cacheControl)
    {
        if (mode == AccessMode.None)
            Execute("UPDATE Storage SET AccessMode = 'None', Delivery = NULL, HmacTtlSeconds = $ttl, CacheControl = $cache, " +
                    "IsDefaultStreaming = 0 WHERE Id = $id",
                ("$id", id), ("$ttl", hmacTtlSeconds), ("$cache", cacheControl));
        else
            Execute("UPDATE Storage SET AccessMode = $mode, Delivery = $delivery, HmacTtlSeconds = $ttl, CacheControl = $cache WHERE Id = $id",
                ("$id", id), ("$mode", mode.ToString()), ("$delivery", delivery?.ToString()), ("$ttl", hmacTtlSeconds), ("$cache", cacheControl));
    }

    public static string DefaultName(StorageRecord record)
    {
        if (record.Kind != StorageKind.Local)
            return record.Bucket?.Trim() ?? "";
        var path = (record.Path ?? "").Trim();
        var trimmed = path.TrimEnd('\\', '/');
        if (trimmed.Length == 0)
            return path;
        var last = trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];
        // A drive root such as "E:" has no folder name: use the whole path.
        return last.Length == 0 || last.EndsWith(':') ? path : last;
    }

    private static (string Name, object? Value)[] Values(StorageRecord r, bool includeKeys)
    {
        var values = new List<(string, object?)>
        {
            ("$id", r.Id), ("$kind", r.Kind.ToString()), ("$name", r.Name), ("$path", r.Path), ("$bucket", r.Bucket),
            ("$endpoint", r.Endpoint), ("$region", r.Region), ("$useHttp", r.UseHttp ? 1 : 0), ("$skipTls", r.SkipTlsVerify ? 1 : 0),
            ("$pathStyle", r.ForcePathStyle ? 1 : 0), ("$accessKey", r.AccessKeyId),
            ("$secret", Secrets.Protect(r.SecretAccessKey)), ("$token", Secrets.Protect(r.SessionToken)),
            ("$isArchive", r.IsArchive ? 1 : 0), ("$isDefault", r.IsDefaultStreaming && r.CanStream ? 1 : 0),
            ("$mode", r.AccessMode.ToString()), ("$delivery", r.AccessMode == AccessMode.None ? null : r.Delivery?.ToString()),
            ("$ttl", r.HmacTtlSeconds), ("$cache", r.CacheControl), ("$order", r.SortOrder),
        };
        if (includeKeys)
            values.Add(("$created", r.CreatedAt.ToUnixTimeMilliseconds()));
        return values.ToArray();
    }

    private int Execute(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, sql, values);
        var count = command.ExecuteNonQuery();
        if (count > 0)
        {
            EnsureImageStorage();
            Changed?.Invoke();
        }
        return count;
    }

    private static long Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = Command(connection, transaction, sql);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private List<StorageRecord> Query(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, sql, values);
        using var reader = command.ExecuteReader();
        var list = new List<StorageRecord>();
        while (reader.Read())
            list.Add(new StorageRecord(
                reader.GetString(0), Enum.Parse<StorageKind>(reader.GetString(1)), reader.GetString(2), Text(reader, 3), Text(reader, 4),
                Text(reader, 5), Text(reader, 6), reader.GetInt32(7) != 0, reader.GetInt32(8) != 0, reader.GetInt32(9) != 0,
                Text(reader, 10), Secrets.Unprotect(Text(reader, 11)), Secrets.Unprotect(Text(reader, 12)),
                reader.GetInt32(13) != 0, reader.GetInt32(14) != 0, Enum.Parse<AccessMode>(reader.GetString(15)),
                Text(reader, 16) is { } delivery ? Enum.Parse<Delivery>(delivery) : null,
                reader.IsDBNull(17) ? null : reader.GetInt32(17), Text(reader, 18), reader.GetInt32(19),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(20))));
        return list;
    }

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
}
