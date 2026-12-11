using DoushaMediaCenter.Logging;
using Xunit;

namespace DoushaMediaCenter.Tests;

public class LogPersistenceTests
{
    private static LogEntry Entry(int i) => new(DateTimeOffset.Now, LogLevel.Info, "Test", $"line {i}");

    private static List<(string Level, string Message, string Session)> Rows(TestDatabase db)
    {
        using var connection = db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Level, Message, Session FROM Log ORDER BY Id";
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return rows;
    }

    [Fact]
    public void EntriesBeforeAttachAreWrittenWithSession()
    {
        using var db = new TestDatabase();
        var writer = new LogWriter("session-a");
        writer.Enqueue(Entry(1));
        writer.Enqueue(Entry(2));
        writer.Attach(db.Database);
        writer.Enqueue(Entry(3));
        Assert.True(writer.Flush(TimeSpan.FromSeconds(10)));
        var rows = Rows(db);
        Assert.Equal(["line 1", "line 2", "line 3"], rows.Select(r => r.Message));
        Assert.All(rows, r => Assert.Equal("session-a", r.Session));
        Assert.All(rows, r => Assert.Equal("Info", r.Level));
    }

    [Fact]
    public void DatabaseKeepsEverythingBeyondTheDisplayLimit()
    {
        using var db = new TestDatabase();
        var writer = new LogWriter("session-b");
        writer.Attach(db.Database);
        for (var i = 0; i < 1200; i++)
            writer.Enqueue(Entry(i));
        Assert.True(writer.Flush(TimeSpan.FromSeconds(20)));
        Assert.Equal(1200, Rows(db).Count);
    }

    [Fact]
    public void DisplayTrimsToTheLimit()
    {
        var saved = Log.Entries.ToList();
        try
        {
            Log.Entries.Clear();
            for (var i = 0; i < 50; i++)
                Log.Entries.Add(Entry(i));
            Log.MaxEntries = 10;
            Log.Trim();
            Assert.Equal(10, Log.Entries.Count);
            Assert.Equal("line 49", Log.Entries[^1].Message);
        }
        finally
        {
            Log.Entries.Clear();
            foreach (var e in saved)
                Log.Entries.Add(e);
            Log.MaxEntries = 1000;
        }
    }
}
