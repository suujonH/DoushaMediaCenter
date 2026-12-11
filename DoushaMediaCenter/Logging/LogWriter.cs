using System.Threading.Channels;
using DoushaMediaCenter.Data;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Logging;

/// <summary>
/// Persists every log entry to the Log table of resource.db, without limit. Enqueue never blocks; a single background
/// task inserts in batches inside transactions. Entries queued before <see cref="Attach"/> wait in the channel.
/// </summary>
public sealed class LogWriter
{
    private const int BatchSize = 500;

    private readonly Channel<LogEntry> _queue = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource<ResourceDatabase?> _database = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;

    public LogWriter(string session)
    {
        Session = session;
        _worker = Task.Run(RunAsync);
    }

    /// <summary>Identifies this run of the app in the Log table.</summary>
    public string Session { get; }

    public void Enqueue(LogEntry entry) => _queue.Writer.TryWrite(entry);

    /// <summary>Starts writing to <paramref name="database"/>; everything queued so far is written first.</summary>
    public void Attach(ResourceDatabase database) => _database.TrySetResult(database);

    /// <summary>Stops accepting entries and waits (up to <paramref name="timeout"/>) until the queue is written.</summary>
    public bool Flush(TimeSpan timeout)
    {
        _queue.Writer.TryComplete();
        _database.TrySetResult(null); // never attached: nothing to write to
        return _worker.Wait(timeout);
    }

    private async Task RunAsync()
    {
        var database = await _database.Task.ConfigureAwait(false);
        if (database == null)
            return;
        SqliteConnection? connection = null;
        var batch = new List<LogEntry>(BatchSize);
        try
        {
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (batch.Count < BatchSize && _queue.Reader.TryRead(out var entry))
                    batch.Add(entry);
                try
                {
                    connection ??= database.Open();
                    Insert(connection, batch);
                }
                catch (Exception e)
                {
                    // Not logged through Log: that would feed the failing writer. The batch is dropped.
                    System.Diagnostics.Debug.WriteLine($"Log write failed: {e.Message}");
                    connection?.Dispose();
                    connection = null;
                }
                batch.Clear();
            }
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private void Insert(SqliteConnection connection, List<LogEntry> batch)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO Log (Time, Level, Source, Message, Session) VALUES ($time, $level, $source, $message, $session)";
        var time = command.Parameters.Add("$time", SqliteType.Integer);
        var level = command.Parameters.Add("$level", SqliteType.Text);
        var source = command.Parameters.Add("$source", SqliteType.Text);
        var message = command.Parameters.Add("$message", SqliteType.Text);
        command.Parameters.AddWithValue("$session", Session);
        foreach (var entry in batch)
        {
            time.Value = entry.Time.ToUnixTimeMilliseconds();
            level.Value = entry.Level.ToString();
            source.Value = entry.Source;
            message.Value = entry.Message;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
