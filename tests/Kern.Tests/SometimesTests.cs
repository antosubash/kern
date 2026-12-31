using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core;
using Kern.Playground.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Validation;

namespace Kern.Tests;

public sealed class SometimesTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public SometimesTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public void StructSemantics_DistinguishAbsentNullAndDefaultValues()
    {
        Sometimes<int> absentInt = default;
        Sometimes<int> noneInt = Sometimes<int>.None;
        Sometimes<int> factoryNoneInt = Sometimes.None<int>();
        Sometimes<int> zeroInt = 0;
        Sometimes<int> fromValueInt = Sometimes<int>.FromValue(0);
        Sometimes<int> factoryOfInt = Sometimes.Of(42);

        Assert.False(absentInt.IsPresent);
        Assert.Equal(0, absentInt.Value);
        Assert.False(absentInt.TryGetValue(out int _));
        Assert.Equal(99, absentInt.ValueOr(99));
        Assert.Equal("None", absentInt.ToString());
        Assert.Equal(absentInt, noneInt);
        Assert.Equal(absentInt, factoryNoneInt);
        Assert.True(absentInt == noneInt);
        Assert.False(absentInt != noneInt);
        Assert.Equal(absentInt.GetHashCode(), noneInt.GetHashCode());

        Assert.True(zeroInt.IsPresent);
        Assert.Equal(0, zeroInt.Value);
        Assert.True(zeroInt.TryGetValue(out int actualZero));
        Assert.Equal(0, actualZero);
        Assert.Equal(0, zeroInt.ValueOr(99));
        Assert.Equal("0", zeroInt.ToString());
        Assert.NotEqual(absentInt, zeroInt);
        Assert.True(absentInt != zeroInt);
        Assert.Equal(zeroInt, fromValueInt);
        Assert.Equal(zeroInt.GetHashCode(), fromValueInt.GetHashCode());

        Assert.True(factoryOfInt.IsPresent);
        Assert.Equal(42, factoryOfInt.Value);
        Assert.Equal("42", factoryOfInt.ToString());

        Sometimes<string?> absentString = default;
        Sometimes<string?> explicitNull = new(null);
        Assert.False(absentString.IsPresent);
        Assert.True(explicitNull.IsPresent);
        Assert.Null(explicitNull.Value);
        Assert.NotEqual(absentString, explicitNull);
        Assert.Equal("null", explicitNull.ToString());

        ISometimes untypedAbsent = absentString;
        ISometimes untypedNull = explicitNull;
        ISometimes untypedPresent = factoryOfInt;
        Assert.False(untypedAbsent.IsPresent);
        Assert.Null(untypedAbsent.UntypedValue);
        Assert.Equal(typeof(string), untypedAbsent.ValueType);
        Assert.True(untypedNull.IsPresent);
        Assert.Null(untypedNull.UntypedValue);
        Assert.True(untypedPresent.IsPresent);
        Assert.Equal(42, untypedPresent.UntypedValue);
        Assert.Equal(typeof(int), untypedPresent.ValueType);
    }

    [Fact]
    public void JsonSerialization_OmitsAbsentFieldsAndPreservesExplicitNull()
    {
        JsonSerializerOptions options = CreateStrictJsonOptions();

        SamplePatchDto dto = new()
        {
            Title = Sometimes.Of("Updated"),
            Notes = new Sometimes<string?>(null),
            Done = Sometimes<bool>.None,
            Count = Sometimes<int>.None,
            OptionalCount = new Sometimes<int?>(null),
        };

        string json = JsonSerializer.Serialize(dto, options);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Assert.Equal("Updated", root.GetProperty("title").GetString());
        Assert.True(root.TryGetProperty("notes", out JsonElement notesElement));
        Assert.Equal(JsonValueKind.Null, notesElement.ValueKind);
        Assert.True(root.TryGetProperty("optionalCount", out JsonElement optionalCountElement));
        Assert.Equal(JsonValueKind.Null, optionalCountElement.ValueKind);
        Assert.False(root.TryGetProperty("done", out _));
        Assert.False(root.TryGetProperty("count", out _));

        SamplePatchDto? roundTripped = JsonSerializer.Deserialize<SamplePatchDto>(json, options);
        Assert.NotNull(roundTripped);
        Assert.True(roundTripped.Title.IsPresent);
        Assert.Equal("Updated", roundTripped.Title.Value);
        Assert.True(roundTripped.Notes.IsPresent);
        Assert.Null(roundTripped.Notes.Value);
        Assert.True(roundTripped.OptionalCount.IsPresent);
        Assert.Null(roundTripped.OptionalCount.Value);
        Assert.False(roundTripped.Done.IsPresent);
        Assert.False(roundTripped.Count.IsPresent);

        Assert.Equal("null", JsonSerializer.Serialize(Sometimes<int>.None, options));
        Assert.Equal("7", JsonSerializer.Serialize(Sometimes.Of(7), options));
    }

    [Theory]
    [InlineData("""{"count":null}""")]
    [InlineData("""{"done":null}""")]
    [InlineData("""{"count":"not-a-number"}""")]
    [InlineData("""{"done":"yes"}""")]
    [InlineData("""{"title":123}""")]
    [InlineData("""{"unknown":true}""")]
    [InlineData("""{"nested":{"name":"ok","extra":1}}""")]
    public void JsonDeserialization_RejectsInvalidNullWrongTypeAndUnknownFields(string payload)
    {
        JsonSerializerOptions options = CreateStrictJsonOptions();
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SamplePatchDto>(payload, options));
    }

    [Fact]
    public async Task PatchTask_DistinguishesOmittedExplicitNullAndProvidedValues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = await CreateAuthenticatedOwnerClientAsync(cancellationToken);

        using HttpResponseMessage createResponse = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Original title", notes = "Original notes" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        TaskItem? created = await createResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        Assert.NotNull(created);

        // Empty PATCH skips [Required] and [StringLength] and preserves every field.
        using (StringContent emptyContent = new("{}", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage emptyResponse = await client.PatchAsync(
            new Uri($"/api/tasks/{created.Id}", UriKind.Relative),
            emptyContent,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, emptyResponse.StatusCode);
            TaskItem? unchanged = await emptyResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
            Assert.NotNull(unchanged);
            Assert.Equal("Original title", unchanged.Title);
            Assert.Equal("Original notes", unchanged.Notes);
            Assert.False(unchanged.Done);
        }

        // Update only done; title and notes remain untouched.
        using (StringContent doneContent = new("""{"done":true}""", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage doneResponse = await client.PatchAsync(
            new Uri($"/api/tasks/{created.Id}", UriKind.Relative),
            doneContent,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, doneResponse.StatusCode);
            TaskItem? afterDone = await doneResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
            Assert.NotNull(afterDone);
            Assert.Equal("Original title", afterDone.Title);
            Assert.Equal("Original notes", afterDone.Notes);
            Assert.True(afterDone.Done);
        }

        // Explicitly clear notes with null and rename title; done remains true.
        using (StringContent clearContent = new(
            """{"title":"  Renamed title  ","notes":null}""",
            Encoding.UTF8,
            "application/json"))
        using (HttpResponseMessage clearResponse = await client.PatchAsync(
            new Uri($"/api/tasks/{created.Id}", UriKind.Relative),
            clearContent,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, clearResponse.StatusCode);
            TaskItem? afterClear = await clearResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
            Assert.NotNull(afterClear);
            Assert.Equal("Renamed title", afterClear.Title);
            Assert.Equal(string.Empty, afterClear.Notes);
            Assert.True(afterClear.Done);
        }
    }

    [Theory]
    [InlineData("""{"title":null}""", "Title")]
    [InlineData("""{"title":""}""", "Title")]
    [InlineData("""{"title":"   "}""", "Title")]
    [InlineData("""{"title":"x"}""", "Title")]
    public async Task PatchTask_WhenPresentTitleIsInvalid_ReturnsValidationProblem(
        string payload,
        string expectedErrorKey)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = await CreateAuthenticatedOwnerClientAsync(cancellationToken);
        int taskId = await CreateSeedTaskAsync(client, cancellationToken);

        using StringContent content = new(payload, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PatchAsync(
            new Uri($"/api/tasks/{taskId}", UriKind.Relative),
            content,
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        HttpValidationProblemDetails? problem =
            await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>(cancellationToken);
        Assert.NotNull(problem);
        Assert.Contains(
            problem.Errors.Keys,
            key => key.Contains(expectedErrorKey, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PatchTask_WithTooLongTitleOrNotes_ReturnsValidationProblem()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = await CreateAuthenticatedOwnerClientAsync(cancellationToken);
        int taskId = await CreateSeedTaskAsync(client, cancellationToken);

        using (StringContent longTitle = new(
            JsonSerializer.Serialize(new { title = new string('t', 121) }),
            Encoding.UTF8,
            "application/json"))
        using (HttpResponseMessage titleResponse = await client.PatchAsync(
            new Uri($"/api/tasks/{taskId}", UriKind.Relative),
            longTitle,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, titleResponse.StatusCode);
        }

        using (StringContent longNotes = new(
            JsonSerializer.Serialize(new { notes = new string('n', 501) }),
            Encoding.UTF8,
            "application/json"))
        using (HttpResponseMessage notesResponse = await client.PatchAsync(
            new Uri($"/api/tasks/{taskId}", UriKind.Relative),
            longNotes,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, notesResponse.StatusCode);
        }
    }

    [Theory]
    [InlineData("""{"done":null}""")]
    [InlineData("""{"done":"not-a-bool"}""")]
    [InlineData("""{"title":42}""")]
    [InlineData("""{"done":true,"unknownField":1}""")]
    [InlineData("{\"title\":\"unterminated")]
    public async Task PatchTask_WithInvalidJsonTypesNullValueTypeOrUnknownField_ReturnsBadRequest(string payload)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = await CreateAuthenticatedOwnerClientAsync(cancellationToken);
        int taskId = await CreateSeedTaskAsync(client, cancellationToken);

        using StringContent content = new(payload, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PatchAsync(
            new Uri($"/api/tasks/{taskId}", UriKind.Relative),
            content,
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PatchTask_WithMissingId_ReturnsNotFound()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = await CreateAuthenticatedOwnerClientAsync(cancellationToken);

        using StringContent content = new("""{"done":true}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PatchAsync(
            new Uri("/api/tasks/999999", UriKind.Relative),
            content,
            cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task NestedSometimesDto_ValidatesOnlyWhenPresent()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = static services => services.AddValidation(),
        };
        options.Routes.Api = static api =>
            api.MapPatch("/nested", static (SamplePatchDto dto) => TypedResults.Ok(dto));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);
        using HttpClient client = app.GetTestClient();

        using (StringContent omitted = new("{}", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage omittedResponse = await client.PatchAsync(
            new Uri("/api/nested", UriKind.Relative),
            omitted,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, omittedResponse.StatusCode);
        }

        using (StringContent valid = new("""{"nested":{"name":"Valid"}}""", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage validResponse = await client.PatchAsync(
            new Uri("/api/nested", UriKind.Relative),
            valid,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
        }

        using (StringContent invalid = new("""{"nested":{"name":""}}""", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage invalidResponse = await client.PatchAsync(
            new Uri("/api/nested", UriKind.Relative),
            invalid,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
            HttpValidationProblemDetails? problem =
                await invalidResponse.Content.ReadFromJsonAsync<HttpValidationProblemDetails>(cancellationToken);
            Assert.NotNull(problem);
            Assert.Contains(
                problem.Errors.Keys,
                static key => key.Contains("Name", StringComparison.OrdinalIgnoreCase));
        }

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task SometimesValidatableInfoResolver_SkipsAbsentNestedAndRecordAttributes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = static services => services.AddValidation(),
        };
        options.Routes.Api = static api =>
            api.MapPatch("/record", static (SamplePatchRecord dto) => TypedResults.Ok(dto));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);
        using HttpClient client = app.GetTestClient();

        using (StringContent omitted = new("{}", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage omittedResponse = await client.PatchAsync(
            new Uri("/api/record", UriKind.Relative),
            omitted,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, omittedResponse.StatusCode);
        }

        using (StringContent invalid = new("""{"title":"a"}""", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage invalidResponse = await client.PatchAsync(
            new Uri("/api/record", UriKind.Relative),
            invalid,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        }

        // Direct resolver check ensures Install is idempotent.
        ValidationOptions validationOptions = app.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<ValidationOptions>>()
            .Value;
        SometimesValidatableInfoResolver.Install(validationOptions);
        Assert.Single(validationOptions.Resolvers);
        Assert.IsType<SometimesValidatableInfoResolver>(validationOptions.Resolvers[0]);

        await app.StopAsync(cancellationToken);
    }

    private async Task<HttpClient> CreateAuthenticatedOwnerClientAsync(CancellationToken cancellationToken)
    {
        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false,
        });

        string? configuredSeed = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD");
        string demoPassword = string.IsNullOrWhiteSpace(configuredSeed) ? "kern-demo-pass" : configuredSeed;

        using HttpResponseMessage loginResponse = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email = "demo@kern.dev", password = demoPassword },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        return client;
    }

    private static async Task<int> CreateSeedTaskAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Seed task for patch tests", notes = "Initial notes" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        TaskItem? created = await response.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        Assert.NotNull(created);
        return created.Id;
    }

    private static JsonSerializerOptions CreateStrictJsonOptions()
    {
        JsonSerializerOptions options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        SometimesJsonConverterFactory.Configure(options);
        return options;
    }
}

internal sealed class NestedPatchDto
{
    [Required(ErrorMessage = "Name is required.")]
    public string Name { get; set; } = string.Empty;
}

internal sealed class SamplePatchDto
{
    public Sometimes<string> Title { get; set; }

    public Sometimes<string?> Notes { get; set; }

    public Sometimes<bool> Done { get; set; }

    public Sometimes<int> Count { get; set; }

    public Sometimes<int?> OptionalCount { get; set; }

    public Sometimes<NestedPatchDto?> Nested { get; set; }
}

internal sealed record SamplePatchRecord(
    [property: Required]
    [property: StringLength(50, MinimumLength = 2)]
    Sometimes<string> Title);
