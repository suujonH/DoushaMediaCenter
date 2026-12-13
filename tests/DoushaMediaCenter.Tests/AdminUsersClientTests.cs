using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Tests;

public sealed class AdminUsersClientTests
{
    sealed class Fake(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpMethod? Method;
        public string? Url;
        public string? Auth;
        public string? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Method = request.Method;
            Url = request.RequestUri!.AbsoluteUri;
            Auth = request.Headers.Authorization?.ToString();
            Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    static AdminUsersClient Make(Fake fake) =>
        new(new HttpClient(fake), new Uri("https://m.example.com/"), "s3cret");

    [Fact]
    public async Task List_parses_users()
    {
        var fake = new Fake(HttpStatusCode.OK,
            """{"users":[{"id":"a","name":"x","isAdmin":true,"hasPassword":false,"lastLoginAt":1700000000000},{"id":"b","name":"y","isAdmin":false,"hasPassword":true,"lastLoginAt":null}]}""");
        var users = await Make(fake).ListAsync();
        Assert.Equal(HttpMethod.Get, fake.Method);
        Assert.Equal("https://m.example.com/admin/v1/users", fake.Url);
        Assert.Equal("Bearer s3cret", fake.Auth);
        Assert.Equal(2, users.Count);
        Assert.Equal(new AdminUser("a", "x", true, false, 1700000000000), users[0]);
        Assert.Null(users[1].LastLoginAt);
    }

    [Fact]
    public async Task Create_posts_body_and_returns_id()
    {
        var fake = new Fake(HttpStatusCode.OK, """{"id":"u1"}""");
        var id = await Make(fake).CreateAsync("bob", null, true);
        Assert.Equal("u1", id);
        Assert.Equal(HttpMethod.Post, fake.Method);
        Assert.Equal("https://m.example.com/admin/v1/users", fake.Url);
        var json = JsonNode.Parse(fake.Body!)!;
        Assert.Equal("bob", (string?)json["name"]);
        Assert.True((bool?)json["isAdmin"]);
        Assert.Null(json["password"]);
    }

    [Fact]
    public async Task Update_sends_only_given_fields_and_empty_password()
    {
        var fake = new Fake(HttpStatusCode.OK, "{}");
        await Make(fake).UpdateAsync("a b", password: "");
        Assert.Equal(HttpMethod.Put, fake.Method);
        Assert.Equal("https://m.example.com/admin/v1/users/a%20b", fake.Url);
        var json = JsonNode.Parse(fake.Body!)!.AsObject();
        Assert.Equal("", (string?)json["password"]);
        Assert.False(json.ContainsKey("name"));
        Assert.False(json.ContainsKey("isAdmin"));
    }

    [Fact]
    public async Task Delete_uses_delete_method()
    {
        var fake = new Fake(HttpStatusCode.OK, "{}");
        await Make(fake).DeleteAsync("a");
        Assert.Equal(HttpMethod.Delete, fake.Method);
        Assert.Equal("https://m.example.com/admin/v1/users/a", fake.Url);
        Assert.Null(fake.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Error_body_maps_to_exception(HttpStatusCode status)
    {
        var fake = new Fake(status, """{"error":"用户名已存在"}""");
        var e = await Assert.ThrowsAsync<AdminUsersException>(() => Make(fake).DeleteAsync("a"));
        Assert.Equal("用户名已存在", e.Message);
        Assert.Equal((int)status, e.Status);
    }

    [Fact]
    public async Task Non_json_error_falls_back_to_status_and_hides_secret()
    {
        var fake = new Fake(HttpStatusCode.Unauthorized, "nope");
        var e = await Assert.ThrowsAsync<AdminUsersException>(() => Make(fake).ListAsync());
        Assert.Equal(401, e.Status);
        Assert.DoesNotContain("s3cret", e.Message);

        var leaky = new Fake(HttpStatusCode.BadRequest, """{"error":"bad s3cret"}""");
        var e2 = await Assert.ThrowsAsync<AdminUsersException>(() => Make(leaky).ListAsync());
        Assert.Equal("bad ***", e2.Message);
    }
}
