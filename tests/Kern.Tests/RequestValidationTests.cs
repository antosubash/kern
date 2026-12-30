using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kern.Playground.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Kern.Tests;

public sealed class RequestValidationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public RequestValidationTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PostTask_WithValidPayload_ReturnsCreatedTaskAndLocation()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Write tests", notes = "Verify edge cases" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        TaskItem? created = await response.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        Assert.NotNull(created);
        Assert.True(created.Id > 0);
        Assert.Equal("Write tests", created.Title);
        Assert.Equal("Verify edge cases", created.Notes);
        Assert.False(created.Done);
        Assert.Equal($"/api/tasks/{created.Id}", response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task PostTask_WithBlankTitle_ReturnsValidationProblem(string title)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title, notes = "Notes" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        HttpValidationProblemDetails? problem =
            await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>(cancellationToken);
        Assert.NotNull(problem);
        Assert.NotEmpty(problem.Errors);
        Assert.Contains(
            problem.Errors.Keys,
            static key => key.Contains("title", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PostTask_WithTooShortTitle_ReturnsBadRequest()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "a" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostTask_WithTooLongTitle_ReturnsBadRequest()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = new string('x', 121) },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostTask_WithTooLongNotes_ReturnsBadRequest()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Valid title", notes = new string('n', 501) },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostTask_WithWrongJsonType_ReturnsBadRequest()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        using StringContent content = new("{\"title\":12345}", Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/tasks", UriKind.Relative),
            content,
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostTask_WithUnknownJsonField_ReturnsBadRequest()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        using StringContent content = new(
            "{\"title\":\"Valid title\",\"unknownField\":true}",
            Encoding.UTF8,
            "application/json");

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/tasks", UriKind.Relative),
            content,
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostTask_WithMalformedJson_ReturnsBadRequest()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        using StringContent content = new("{\"title\":\"unterminated", Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/tasks", UriKind.Relative),
            content,
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostTask_WithOversizedTitlePayload_ReturnsBadRequest()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = new string('x', 100 * 1024) },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
