using DoushaMediaCenter.Data;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

/// <summary>A private copy of the committed resource.db and app.db in a temp folder, deleted on dispose.</summary>
public sealed class TestDatabase : IDisposable
{
    public TestDatabase()
    {
        Directory = Path.Combine(Path.GetTempPath(), "dmc-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, ResourceDatabase.FileName);
        File.Copy(Locate(ResourceDatabase.FileName), path);
        Database = new ResourceDatabase(path);
        var appPath = Path.Combine(Directory, AppDatabase.FileName);
        File.Copy(Locate(AppDatabase.FileName), appPath);
        App = new AppDatabase(appPath);
    }

    public string Directory { get; }
    public ResourceDatabase Database { get; }
    public AppDatabase App { get; }

    /// <summary>Records a 1920×1080 video with one stereo AAC track.</summary>
    public string AddVideo(string? sha256 = null, int width = 1920, int height = 1080, long bitRate = 8_000_000)
    {
        sha256 ??= Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()) + Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());
        Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, 1000, 0, 'video/x-matroska', 1)", ("$sha", sha256));
        Execute("INSERT INTO MediaInfo (Sha256, Container, Duration, Codec, PixelFormat, Width, Height, FrameRateNum, FrameRateDen, " +
                "IsVariableFrameRate, Interlaced, BitRate) VALUES ($sha, 'matroska,webm', 60000, 'h264', 'yuv420p', $w, $h, 24000, 1001, 0, 0, $b)",
            ("$sha", sha256), ("$w", width), ("$h", height), ("$b", bitRate));
        Execute("INSERT INTO AudioInfo (Sha256, TrackIndex, Codec, SampleRate, Channels, ChannelLayout, BitRate, Duration, IsDefault) " +
                "VALUES ($sha, 0, 'aac', 48000, 2, 'stereo', 128000, 60000, 1)", ("$sha", sha256));
        return sha256;
    }

    /// <summary>Puts the file into a new library: files in none are not uploaded.</summary>
    public ItemRecord AddToLibrary(string sha256)
    {
        var store = new LibraryStore(Database);
        var library = store.CreateLibrary("电影", LibraryCategory.Video);
        return store.CreateItems([(ItemRecord.New(library.Id, null, ItemKind.Video, "片"), sha256)])[0];
    }

    public void Execute(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    internal static string Locate(string fileName = ResourceDatabase.FileName)
    {
        var local = Path.Combine(AppContext.BaseDirectory, "schema", fileName);
        if (File.Exists(local))
            return local;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "DoushaMediaCenter", fileName);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException($"{fileName} not found");
    }
}

/// <summary>Tests that swap <c>TranscodeService.RecycleFile</c> (a static) must not run in parallel.</summary>
[CollectionDefinition(Name)]
public sealed class TranscodeStatics
{
    public const string Name = "TranscodeService statics";
}
