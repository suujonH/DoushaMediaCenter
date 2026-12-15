using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DoushaMedia.Shared;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Scraping;

/// <summary>
/// The MetaTube server that ships next to the app (metatube-server.exe). Started on first use, reachable from this
/// computer only (loopback, free port, random token), and gone with the app however the app ends.
/// </summary>
public sealed class MetaTubeServer(string exe, string dataDirectory) : IDisposable
{
    public const string FileName = "metatube-server.exe";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private Process? _process;
    private volatile string? _url;
    private bool _disposed;

    public bool IsAvailable => File.Exists(exe);

    /// <summary>The address once started (it stays the same when the server has to be started again).</summary>
    public string? Url => _url;

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    internal int? ProcessId
    {
        get
        {
            lock (_lock)
                return _process is { HasExited: false } p ? p.Id : null;
        }
    }

    /// <summary>Starts the server unless it runs, waits until it answers, and returns its address.</summary>
    public async Task<string> EnsureStartedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_url is { } running && ProcessId != null)
                return running;
            return await StartAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(dataDirectory);
        var port = _url != null ? new Uri(_url).Port : FreePort();
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            // A relative DSN: the server takes one with two spaces (as a path may have) for a PostgreSQL address.
            WorkingDirectory = dataDirectory,
            ArgumentList = { "-bind", "127.0.0.1", "-port", port.ToString(), "-dsn", "metatube.db" },
        };
        info.Environment["TOKEN"] = Token;  // not on the command line, which other programs can read
        info.Environment["GIN_MODE"] = "release";

        var errors = new Queue<string>();
        var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;
            lock (errors)
            {
                errors.Enqueue(e.Data);
                if (errors.Count > 5)
                    errors.Dequeue();
            }
        };
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopProcess();
            try
            {
                process.Start();
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                process.Dispose();
                throw new InvalidOperationException("无法启动 MetaTube：" + e.Message, e);
            }
            _process = process;
            ChildProcess.Tie(process);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var url = $"http://127.0.0.1:{port}";
        var ready = false;
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
            for (var watch = Stopwatch.StartNew(); watch.Elapsed < StartTimeout;)
            {
                if (ProcessId != process.Id)
                {
                    string detail;
                    lock (errors)
                        detail = string.Join(" ", errors);
                    throw new InvalidOperationException("MetaTube 启动后退出了" + (detail.Length > 0 ? "：" + detail : ""));
                }
                try
                {
                    using var reply = await http.GetAsync(url + "/v1/modules", ct).ConfigureAwait(false);
                    if (reply.IsSuccessStatusCode)
                    {
                        ready = true;
                        break;
                    }
                }
                catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
                {
                    // Not listening yet.
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            if (!ready)
                throw new InvalidOperationException("MetaTube 启动超时");
        }
        finally
        {
            if (!ready)
            {
                lock (_lock)
                    StopProcess();
            }
        }
        _url = url;
        Log.Info("Scrape", $"MetaTube started on {url}");
        return url;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Caller holds the lock.</summary>
    private void StopProcess()
    {
        if (_process is not { } process)
            return;
        _process = null;
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(2000);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warning("Scrape", $"Could not stop MetaTube: {e.Message}");
        }
        process.Dispose();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            StopProcess();
        }
    }
}
