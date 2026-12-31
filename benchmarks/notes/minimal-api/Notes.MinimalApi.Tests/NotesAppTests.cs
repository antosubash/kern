using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Notes.MinimalApi.Data;
using Npgsql;
using Xunit;

namespace Notes.MinimalApi.Tests;

public sealed class NotesAppFixture : IAsyncLifetime
{
    private string? _adminConnection;
    private string? _dbName;
    private string? _previousConnection;

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        string host = Environment.GetEnvironmentVariable("PG_HOST") ?? "127.0.0.1";
        string port = Environment.GetEnvironmentVariable("PG_PORT") ?? "5432";
        string user = Environment.GetEnvironmentVariable("PG_USER") ?? "postgres";
        string password = Environment.GetEnvironmentVariable("PG_PASSWORD") ?? "postgres";
        string database = Environment.GetEnvironmentVariable("PG_DATABASE") ?? "postgres";

        _adminConnection = $"Host={host};Port={port};Username={user};Password={password};Database={database};Pooling=false";
        _dbName = $"notes_min_test_{Guid.NewGuid():N}";
        string testConnection = $"Host={host};Port={port};Username={user};Password={password};Database={_dbName}";

        await using (NpgsqlConnection conn = new(_adminConnection))
        {
            await conn.OpenAsync();
            await using NpgsqlCommand cmd = conn.CreateCommand();
            cmd.CommandText = $"""CREATE DATABASE "{_dbName}";""";
            await cmd.ExecuteNonQueryAsync();
        }

        DbContextOptions<NotesDbContext> options = new DbContextOptionsBuilder<NotesDbContext>()
            .UseNpgsql(testConnection)
            .Options;
        await using (NotesDbContext db = new(options))
        {
            await db.Database.MigrateAsync();
        }

        _previousConnection = Environment.GetEnvironmentVariable("ConnectionStrings__Notes");
        Environment.SetEnvironmentVariable("ConnectionStrings__Notes", testConnection);

        Factory = new WebApplicationFactory<Program>();
    }

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }

        Environment.SetEnvironmentVariable("ConnectionStrings__Notes", _previousConnection);

        if (_adminConnection is not null && _dbName is not null)
        {
            await using NpgsqlConnection conn = new(_adminConnection);
            await conn.OpenAsync();
            await using NpgsqlCommand cmd = conn.CreateCommand();
            cmd.CommandText = $"""DROP DATABASE IF EXISTS "{_dbName}" WITH (FORCE);""";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public HttpClient CreateClient(bool allowCookies = true) =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = allowCookies,
        });
}

public sealed class NotesAppTests(NotesAppFixture fixture) : IClassFixture<NotesAppFixture>
{
    private const string Password = "correct-horse-battery";

    [Fact]
    public async Task HealthReturnsOkWithoutDatabase()
    {
        using HttpClient client = fixture.CreateClient();
        using HttpResponseMessage response = await client.GetAsync("/api/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RegisterLoginMeLogoutAndReplay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = fixture.CreateClient();
        string email = $"Ada-{Guid.NewGuid():N}@Example.COM";

        using HttpResponseMessage reg = await client.PostAsJsonAsync(
            "/api/register",
            new { name = "Ada", email, password = Password },
            ct);
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        using JsonDocument regDoc = JsonDocument.Parse(await reg.Content.ReadAsStringAsync(ct));
        Assert.Equal(email.ToLowerInvariant(), regDoc.RootElement.GetProperty("email").GetString());

        using HttpResponseMessage dup = await client.PostAsJsonAsync(
            "/api/register",
            new { name = "Dup", email = email.ToLowerInvariant(), password = Password },
            ct);
        Assert.True(dup.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me", ct)).StatusCode);

        using HttpResponseMessage login = await client.PostAsJsonAsync(
            "/api/login",
            new { email = email.ToUpperInvariant(), password = Password },
            ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/me", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/logout", null, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me", ct)).StatusCode);
    }

    [Fact]
    public async Task NotesCrudIsolationPartialPatchAndValidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (HttpClient alice, _) = await SignInAsync("Alice", ct);
        (HttpClient bob, _) = await SignInAsync("Bob", ct);
        using HttpClient _a = alice;
        using HttpClient _b = bob;

        using HttpResponseMessage create = await alice.PostAsJsonAsync(
            "/api/notes",
            new { title = "  First note  ", visibility = "public" },
            ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using JsonDocument created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        long id = created.RootElement.GetProperty("id").GetInt64();
        Assert.Equal("First note", created.RootElement.GetProperty("title").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/notes/{id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/notes/{id}", ct)).StatusCode);

        using StringContent patchBody = new("""{"body":"updated"}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage patch = await alice.PatchAsync($"/api/notes/{id}", patchBody, ct);
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        using JsonDocument patched = JsonDocument.Parse(await patch.Content.ReadAsStringAsync(ct));
        Assert.Equal("First note", patched.RootElement.GetProperty("title").GetString());
        Assert.Equal("updated", patched.RootElement.GetProperty("body").GetString());

        using StringContent unknownField = new("""{"title":"x","extra":1}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage bad = await alice.PostAsync("/api/notes", unknownField, ct);
        Assert.True(bad.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity);

        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/notes/{id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync($"/api/notes/{id}", ct)).StatusCode);
    }

    [Fact]
    public async Task BearerTokenAndHtmlEscaping()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (HttpClient cookieClient, _) = await SignInAsync("<i>Ann</i>", ct);
        using HttpClient _c = cookieClient;

        using HttpResponseMessage issued = await cookieClient.PostAsJsonAsync("/api/tokens", new { name = "cli" }, ct);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        using JsonDocument tokenDoc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync(ct));
        string token = tokenDoc.RootElement.GetProperty("token").GetString()!;

        using HttpClient bearerClient = fixture.CreateClient(allowCookies: false);
        bearerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using HttpResponseMessage created = await bearerClient.PostAsJsonAsync(
            "/api/notes",
            new { title = "<b>bold</b>", visibility = "public" },
            ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using HttpClient anon = fixture.CreateClient(allowCookies: false);
        string html = await anon.GetStringAsync("/", ct);
        Assert.Contains("<title>Notes</title>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;bold&lt;/b&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;i&gt;Ann&lt;/i&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>bold</b>", html, StringComparison.Ordinal);
    }

    private async Task<(HttpClient Client, string Email)> SignInAsync(string name, CancellationToken ct)
    {
        HttpClient client = fixture.CreateClient();
        string email = $"u-{Guid.NewGuid():N}@example.com";
        HttpResponseMessage reg = await client.PostAsJsonAsync("/api/register", new { name, email, password = Password }, ct);
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        HttpResponseMessage login = await client.PostAsJsonAsync("/api/login", new { email, password = Password }, ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (client, email);
    }
}
