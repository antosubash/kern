using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Playground.Bootstrap;
using Kern.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class StorageValidationAndCliTests
{
    [Fact]
    public void ValidatorAggregatesAllStartupErrorsAtOnce()
    {
        KernStorageOptions options = new()
        {
            Driver = KernStorageDriver.S3,
            MaxUploadBytes = 0,
            DefaultSignedUrlLifetime = TimeSpan.FromHours(2),
            MaxSignedUrlLifetime = TimeSpan.FromHours(1),
            KeyPrefix = "../invalid",
            LocalSignedUrlBaseUri = new Uri("https://user:pass@example.com/storage?token=secret"),
            SigningSecret = "   ",
            S3 = new KernS3StorageOptions
            {
                Bucket = "INVALID_BUCKET!",
                Region = "BAD REGION",
                ServiceUrl = new Uri("https://ak:sk@s3.example.com/?secret=1"),
                AccessKeyId = "only-access-key",
                SecretAccessKey = null,
            },
        };
        options.AllowedContentTypes.Clear();

        IReadOnlyList<string> errors = KernStorageValidator.CollectErrors(options);

        Assert.True(errors.Count >= 8, $"Expected at least 8 aggregated errors, got {errors.Count}.");
        Assert.DoesNotContain(errors, static e => e.Contains("only-access-key", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, static e => e.Contains("pass", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, static e => e.Contains("token=secret", StringComparison.Ordinal));

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernStorageValidator.Validate(options));
        Assert.Equal(errors.Count, ex.Errors.Count);
    }

    [Fact]
    public void ValidatorRejectsLocalDriverWithoutRootPath()
    {
        KernStorageOptions options = new()
        {
            Driver = KernStorageDriver.Local,
            LocalRootPath = "   ",
        };

        IReadOnlyList<string> errors = KernStorageValidator.CollectErrors(options);
        Assert.Contains(errors, static e => e.Contains("LocalRootPath", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StorageInfoAndCheckCommandsWorkAndRedactSecrets()
    {
        static KernOptions CreateOptions(TestConsole console)
        {
            KernOptions options = new()
            {
                AppName = "Storage CLI Test",
                Console = console,
                EnableStaticAssets = false,
            };
            options.Packages.Add(new KernStoragePackage(static storage =>
            {
                storage.KeyPrefix = "cli-test";
                storage.SigningSecret = "super-secret-signing-value";
                storage.UseInMemory();
            }));
            return options;
        }

        using TestConsole console = new();
        int infoExit = await KernApp.RunAsync(["storage:info"], CreateOptions(console), TestContext.Current.CancellationToken);
        Assert.Equal(0, infoExit);
        Assert.Contains("in-memory", console.Output, StringComparison.Ordinal);
        Assert.Contains("cli-test", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-signing-value", console.Output, StringComparison.Ordinal);

        using TestConsole checkConsole = new();
        int checkExit = await KernApp.RunAsync(["storage:check"], CreateOptions(checkConsole), TestContext.Current.CancellationToken);
        Assert.Equal(0, checkExit);
        Assert.Contains("passed connectivity check", checkConsole.Output, StringComparison.Ordinal);

        using TestConsole badArgConsole = new();
        int badExit = await KernApp.RunAsync(["storage:info", "--unknown"], CreateOptions(badArgConsole), TestContext.Current.CancellationToken);
        Assert.Equal(1, badExit);
        Assert.Contains("Unknown option or argument", badArgConsole.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StorageInfoRedactsS3Credentials()
    {
        using TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Storage S3 CLI Test",
            Console = console,
            EnableStaticAssets = false,
        };
        options.Packages.Add(new KernStoragePackage(static storage =>
        {
            storage.UseS3(static s3 =>
            {
                s3.Bucket = "prod-uploads";
                s3.Region = "auto";
                s3.ServiceUrl = new Uri("https://account-id.r2.cloudflarestorage.com");
                s3.AccessKeyId = "AKIA-SECRET-ID";
                s3.SecretAccessKey = "SUPER-SECRET-KEY-VALUE";
                s3.ForcePathStyle = true;
            });
        }));

        int exit = await KernApp.RunAsync(["storage:info"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Contains("prod-uploads", console.Output, StringComparison.Ordinal);
        Assert.Contains("explicit (redacted)", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIA-SECRET-ID", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("SUPER-SECRET-KEY-VALUE", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TelemetryEmitsRedactedActivitiesAndMetricsWithoutKeysOrSecrets()
    {
        ConcurrentQueue<Activity> activities = new();
        ConcurrentQueue<(string Instrument, long Value, Dictionary<string, object?> Tags)> measurements = new();

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => source.Name == KernDiagnostics.StorageName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernDiagnostics.StorageName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            Dictionary<string, object?> tagMap = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                tagMap[tag.Key] = tag.Value;
            }

            measurements.Enqueue((instrument.Name, value, tagMap));
        });
        meterListener.Start();

        ServiceCollection services = new();
        services.AddKernStorage(static storage =>
        {
            storage.SigningSecret = "telemetry-secret-key";
            storage.UseInMemory();
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernStorage storage = provider.GetRequiredService<IKernStorage>();

        const string sensitiveKey = "tenants/user-42/private-ssn-doc.txt";
        await using MemoryStream input = new(Encoding.UTF8.GetBytes("hello telemetry"));
        _ = await storage.PutAsync(sensitiveKey, input, new StoragePutOptions { ContentType = "text/plain" }, TestContext.Current.CancellationToken);
        StorageSignedUrl signed = await storage.CreateSignedDownloadUrlAsync(sensitiveKey, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(activities, static a => a.DisplayName == "kern.storage.put");
        Assert.Contains(activities, static a => a.DisplayName == "kern.storage.sign_download");

        foreach (Activity activity in activities)
        {
            foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
            {
                string val = tag.Value?.ToString() ?? string.Empty;
                Assert.DoesNotContain("user-42", val, StringComparison.Ordinal);
                Assert.DoesNotContain("private-ssn-doc", val, StringComparison.Ordinal);
                Assert.DoesNotContain("telemetry-secret-key", val, StringComparison.Ordinal);
                Assert.DoesNotContain(signed.Url.Query, val, StringComparison.Ordinal);
            }
        }

        Assert.Contains(measurements, static m =>
            m.Instrument == "kern.storage.operations" &&
            Equals(m.Tags["kern.storage.operation"], "put") &&
            Equals(m.Tags["kern.storage.outcome"], "ok"));
        Assert.Contains(measurements, static m =>
            m.Instrument == "kern.storage.bytes" &&
            m.Value == 15);
    }

    [Fact]
    public async Task HealthCheckRedactsProviderExceptionMessages()
    {
        KernStorageHealthCheck healthCheck = new(new FailingStorage());
        HealthCheckResult result = await healthCheck.CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.DoesNotContain("secret-token-xyz", result.Description ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlaygroundStorageApiSupportsUploadMetadataDownloadDeleteAndRejectsBadInput()
    {
        await using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(static builder => builder.UseEnvironment("Development"));
        using HttpClient client = factory.CreateClient();

        // 1. Multipart upload
        using MultipartFormDataContent multipart = new();
        using ByteArrayContent fileContent = new(Encoding.UTF8.GetBytes("playground upload content"));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        multipart.Add(fileContent, "file", "notes.txt");
        multipart.Add(new StringContent("attachments/notes.txt"), "key");

        using HttpResponseMessage uploadResponse = await client.PostAsync(
            new Uri("/api/storage/files", UriKind.Relative),
            multipart,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, uploadResponse.StatusCode);

        using JsonDocument uploadDoc = JsonDocument.Parse(
            await uploadResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("attachments/notes.txt", uploadDoc.RootElement.GetProperty("key").GetString());
        Assert.Equal("text/plain", uploadDoc.RootElement.GetProperty("contentType").GetString());
        Assert.False(string.IsNullOrWhiteSpace(uploadDoc.RootElement.GetProperty("signedDownloadUrl").GetString()));

        // 2. Metadata fetch
        using HttpResponseMessage metaResponse = await client.GetAsync(
            new Uri("/api/storage/metadata/attachments/notes.txt", UriKind.Relative),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, metaResponse.StatusCode);

        // 3. Download
        using HttpResponseMessage downloadResponse = await client.GetAsync(
            new Uri("/api/storage/files/attachments/notes.txt", UriKind.Relative),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, downloadResponse.StatusCode);
        Assert.Equal("text/plain", downloadResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            "playground upload content",
            await downloadResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // 4. Reject disallowed content type
        using StringContent badMime = new("<script>alert(1)</script>", Encoding.UTF8, "text/html");
        using HttpResponseMessage badMimeResponse = await client.PostAsync(
            new Uri("/api/storage/files?key=attachments/xss.html", UriKind.Relative),
            badMime,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badMimeResponse.StatusCode);

        // 5. Reject path traversal
        using StringContent traversal = new("nope", Encoding.UTF8, "text/plain");
        using HttpResponseMessage traversalResponse = await client.PostAsync(
            new Uri("/api/storage/files?key=..%2Fsecret.txt", UriKind.Relative),
            traversal,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, traversalResponse.StatusCode);

        // 6. Delete
        using HttpResponseMessage deleteResponse = await client.DeleteAsync(
            new Uri("/api/storage/files/attachments/notes.txt", UriKind.Relative),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        // 7. Subsequent GET returns 404
        using HttpResponseMessage afterDelete = await client.GetAsync(
            new Uri("/api/storage/files/attachments/notes.txt", UriKind.Relative),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
    }

    private sealed class FailingStorage : IKernStorage
    {
        public string DriverName => "s3";

        public Task<StorageObjectMetadata> PutAsync(string key, Stream content, StoragePutOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageObjectMetadata?> GetMetadataAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageSignedUrl> CreateSignedDownloadUrlAsync(string key, StorageSignedUrlOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageSignedUrl> CreateSignedUploadUrlAsync(string key, StorageSignedUrlOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CheckHealthAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Failed to connect with secret-token-xyz");
    }
}
