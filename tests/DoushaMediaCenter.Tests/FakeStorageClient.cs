using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Tests;

/// <summary>
/// An in-memory object storage: key to bytes. Records every call as "Method key" and can be told to throw
/// (<see cref="ThrowOn"/>, by method name) or to hold a put until <see cref="Gate"/> is released.
/// </summary>
public sealed class FakeStorageClient : IStorageClient
{
    private readonly Dictionary<string, byte[]> _objects = [];
    private readonly Lock _gate = new();

    public List<string> Calls { get; } = [];
    public HashSet<string> ThrowOn { get; } = [];
    public Dictionary<string, string> ContentTypes { get; } = [];

    /// <summary>While set, <see cref="PutFileAsync"/> waits for it (and honours cancellation).</summary>
    public volatile TaskCompletionSource? Gate;
    public volatile bool Waiting;
    public volatile bool Canceled;

    public IReadOnlyList<string> Keys
    {
        get
        {
            lock (_gate)
                return _objects.Keys.Order().ToList();
        }
    }

    public bool Has(string key)
    {
        lock (_gate)
            return _objects.ContainsKey(key);
    }

    public byte[]? Content(string key)
    {
        lock (_gate)
            return _objects.GetValueOrDefault(key);
    }

    public void Seed(string key, byte[] content)
    {
        lock (_gate)
            _objects[key] = content;
    }

    public int CallCount(string method)
    {
        lock (_gate)
            return Calls.Count(c => c.StartsWith(method + " ", StringComparison.Ordinal) || c == method);
    }

    private void Record(string method, string? key = null)
    {
        lock (_gate)
            Calls.Add(key == null ? method : $"{method} {key}");
        if (ThrowOn.Contains(method))
            throw new IOException($"fake {method} failed");
    }

    public Task<long?> GetSizeAsync(string key, CancellationToken ct)
    {
        Record(nameof(GetSizeAsync), key);
        lock (_gate)
            return Task.FromResult<long?>(_objects.TryGetValue(key, out var bytes) ? bytes.Length : null);
    }

    public async Task PutFileAsync(string path, string key, string sha256, Action<long, long, string> progress, CancellationToken ct)
    {
        Record(nameof(PutFileAsync), key);
        if (Gate is { } gate)
        {
            Waiting = true;
            try
            {
                await gate.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Canceled = true;
                throw;
            }
        }
        var bytes = await File.ReadAllBytesAsync(path, ct);
        progress(bytes.Length, bytes.Length, "fake");
        lock (_gate)
            _objects[key] = bytes;
    }

    public Task GetFileAsync(string key, string path, Action<long, long> progress, CancellationToken ct)
    {
        Record(nameof(GetFileAsync), key);
        byte[] bytes;
        lock (_gate)
            bytes = _objects.TryGetValue(key, out var found) ? found : throw new FileNotFoundException(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        progress(bytes.Length, bytes.Length);
        return Task.CompletedTask;
    }

    public Task MoveAsync(string fromKey, string toKey, CancellationToken ct)
    {
        Record(nameof(MoveAsync), $"{fromKey} -> {toKey}");
        lock (_gate)
        {
            if (!_objects.Remove(fromKey, out var bytes))
                throw new FileNotFoundException(fromKey);
            _objects[toKey] = bytes;
        }
        return Task.CompletedTask;
    }

    public Task PutBytesAsync(string key, byte[] data, string contentType, string? cacheControl, CancellationToken ct)
    {
        Record(nameof(PutBytesAsync), key);
        lock (_gate)
        {
            _objects[key] = data;
            ContentTypes[key] = contentType;
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        Record(nameof(DeleteAsync), key);
        lock (_gate)
            _objects.Remove(key);
        return Task.CompletedTask;
    }

    public Task DeletePrefixAsync(string prefix, CancellationToken ct)
    {
        Record(nameof(DeletePrefixAsync), prefix);
        lock (_gate)
            foreach (var key in _objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _objects.Remove(key);
        return Task.CompletedTask;
    }

    public Task<bool> IsEmptyAsync(CancellationToken ct)
    {
        Record(nameof(IsEmptyAsync));
        lock (_gate)
            return Task.FromResult(_objects.Count == 0);
    }

    public Task<string?> TestAsync(CancellationToken ct)
    {
        Record(nameof(TestAsync));
        return Task.FromResult<string?>(null);
    }

    public string? LocalPathOf(string key) => null;

    public string PresignGet(string key, TimeSpan lifetime)
    {
        Record(nameof(PresignGet), key);
        return $"fake://{key}";
    }

    public void Dispose()
    {
    }
}

/// <summary>Storage rows and clients for tests: a local archive in a temp folder and a fake S3 as the streaming storage.</summary>
public sealed class TestStorages
{
    public TestStorages(TestDatabase db)
    {
        Store = new StorageStore(db.App);
        ArchiveRoot = Path.Combine(db.Directory, "nas");
        Directory.CreateDirectory(ArchiveRoot);
        // As the app does: the default locations follow the storages.
        Store.Defaults = () => Settings.DefaultLocations;
        Store.Changed += () => StreamingTarget.FillDefaults(Store, Settings);
    }

    public StorageStore Store { get; }
    public StorageSettings Settings { get; } = new();
    public string ArchiveRoot { get; }

    /// <summary>The one fake client behind every non-local storage.</summary>
    public FakeStorageClient Fake { get; } = new();

    /// <summary>For <c>TranscodeService.StorageFactory</c>: real folder client for Local, the shared fake for the rest.</summary>
    public IStorageClient Create(StorageRecord record) =>
        record.Kind == StorageKind.Local ? new LocalFolderStorage(record.Path!) : new NonDisposing(Fake);

    public StorageRecord AddLocalArchive() =>
        Store.Add(StorageRecord.New(StorageKind.Local) with { Path = ArchiveRoot });

    /// <summary>A fake S3 with external access on; <paramref name="makeDefault"/> sets it as the default streaming storage.</summary>
    public StorageRecord AddStreaming(bool makeDefault = true, string bucket = "media")
    {
        var record = Store.Add(StorageRecord.New(StorageKind.S3) with
        {
            Bucket = bucket, Endpoint = "s3.example", Region = "us-east-1", AccessKeyId = "AK", SecretAccessKey = "SK",
            AccessMode = AccessMode.Backend, Delivery = Delivery.Hmac,
        });
        if (makeDefault)
            Store.SetImageStorage(record.Id);
        return Store.Get(record.Id)!;
    }

    /// <summary>Hands out the shared fake without letting <c>using</c> blocks dispose it.</summary>
    private sealed class NonDisposing(FakeStorageClient inner) : IStorageClient
    {
        public Task<long?> GetSizeAsync(string key, CancellationToken ct) => inner.GetSizeAsync(key, ct);
        public Task PutFileAsync(string path, string key, string sha256, Action<long, long, string> progress, CancellationToken ct) =>
            inner.PutFileAsync(path, key, sha256, progress, ct);
        public Task GetFileAsync(string key, string path, Action<long, long> progress, CancellationToken ct) =>
            inner.GetFileAsync(key, path, progress, ct);
        public Task MoveAsync(string fromKey, string toKey, CancellationToken ct) => inner.MoveAsync(fromKey, toKey, ct);
        public Task PutBytesAsync(string key, byte[] data, string contentType, string? cacheControl, CancellationToken ct) =>
            inner.PutBytesAsync(key, data, contentType, cacheControl, ct);
        public Task DeleteAsync(string key, CancellationToken ct) => inner.DeleteAsync(key, ct);
        public Task DeletePrefixAsync(string prefix, CancellationToken ct) => inner.DeletePrefixAsync(prefix, ct);
        public Task<bool> IsEmptyAsync(CancellationToken ct) => inner.IsEmptyAsync(ct);
        public Task<string?> TestAsync(CancellationToken ct) => inner.TestAsync(ct);
        public string? LocalPathOf(string key) => inner.LocalPathOf(key);
        public string PresignGet(string key, TimeSpan lifetime) => inner.PresignGet(key, lifetime);

        public void Dispose()
        {
        }
    }
}
