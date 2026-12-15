using System.Diagnostics;
using System.Net;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Tests;

/// <summary>Runs the real server on loopback when lib/metatube-server.exe is present; asks no site on the internet.</summary>
public sealed class MetaTubeServerTests : IDisposable
{
    // Spaces on purpose: they must not turn the database path into a PostgreSQL address.
    private readonly string _data = Path.Combine(Path.GetTempPath(), $"dmc meta tube {Guid.NewGuid():N}");
    private static readonly string Exe = Path.Combine(AppContext.BaseDirectory, MetaTubeServer.FileName);

    public void Dispose()
    {
        if (Directory.Exists(_data))
            Directory.Delete(_data, recursive: true);
    }

    [Fact]
    public async Task StartsOnFirstUseAndStopsWithTheApp()
    {
        if (!File.Exists(Exe))
            return;
        using var http = new HttpClient();
        var server = new MetaTubeServer(Exe, _data);
        var client = new MetaTubeClient(http, () => new ScrapeSettings { MetaTubeToken = "for another server" }, server);
        Assert.True(client.UsesLocal);
        Assert.Null(server.ProcessId);

        // The built-in site list is the one of this server.
        Assert.Equal((await client.ListMovieProvidersAsync()).Order(StringComparer.Ordinal), MetaTubeSites.All.Select(s => s.Name).Order(StringComparer.Ordinal));
        var listed = await http.GetStringAsync(server.Url + "/v1/providers");
        Assert.All(MetaTubeSites.All, s => Assert.Contains($"\"{s.Name}\":\"https://{s.Host}/", listed.Replace("\": \"", "\":\"")));
        var pid = server.ProcessId!.Value;
        var url = server.Url!;
        Assert.StartsWith("http://127.0.0.1:", url);
        Assert.StartsWith(url, client.ImageUrl("primary", "X", "1"));
        Assert.True(File.Exists(Path.Combine(_data, "metatube.db")));

        // Others on this computer need the token.
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(url + "/v1/db/version")).StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, url + "/v1/db/version");
        request.Headers.Authorization = new("Bearer", server.Token);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(request)).StatusCode);

        // Started again at the same address after it died.
        using (var process = Process.GetProcessById(pid))
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
        Assert.NotEmpty(await client.ListMovieProvidersAsync());
        Assert.Equal(url, server.Url);
        var second = server.ProcessId!.Value;
        Assert.NotEqual(pid, second);

        server.Dispose();
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(second));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.EnsureStartedAsync(default));
    }

    [Fact]
    public async Task ASetServerIsUsedInsteadOfTheLocalOne()
    {
        var server = new MetaTubeServer(Environment.ProcessPath!, _data);
        var client = new MetaTubeClient(new HttpClient(), () => new ScrapeSettings { MetaTubeUrl = "http://nas:8080/" }, server);
        Assert.False(client.UsesLocal);
        Assert.Equal("http://nas:8080/v1/images/primary/X/1", client.ImageUrl("primary", "X", "1"));
        Assert.Null(server.ProcessId);

        var none = new MetaTubeClient(new HttpClient(), () => new ScrapeSettings(), new MetaTubeServer(Path.Combine(_data, "none.exe"), _data));
        Assert.False(none.HasServer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => none.ListMovieProvidersAsync());
    }
}
