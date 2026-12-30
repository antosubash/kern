using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Kern.Storage;
using Kern.Storage.Drivers;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public abstract class StorageContractTestsBase : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    protected FakeTimeProvider TimeProvider { get; } = new(
        DateTimeOffset.FromUnixTimeSeconds(System.TimeProvider.System.GetUtcNow().ToUnixTimeSeconds()));

    protected abstract string ExpectedDriverName { get; }

    protected abstract IKernStorage CreateStorage(KernStorageOptions options);

    protected void TrackDisposable(IDisposable disposable) => _disposables.Add(disposable);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        foreach (IDisposable disposable in _disposables)
        {
            disposable.Dispose();
        }
    }

    [Fact]
    public async Task PutGetExistsMetadataAndDeleteRoundTripSucceeds()
    {
        IKernStorage storage = CreateStorage(new KernStorageOptions { KeyPrefix = "app-tenant" });
        Assert.Equal(ExpectedDriverName, storage.DriverName);

        byte[] payload = Encoding.UTF8.GetBytes("hello multi-node kern storage");
        await using MemoryStream input = new(payload);

        StorageObjectMetadata putMeta = await storage.PutAsync(
            "docs/2026/welcome.txt",
            input,
            new StoragePutOptions
            {
                ContentType = "text/plain; charset=utf-8",
                CustomMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["owner"] = "team-core",
                    ["purpose"] = "contract-test",
                },
            },
            TestContext.Current.CancellationToken);

        Assert.Equal("docs/2026/welcome.txt", putMeta.Key);
        Assert.Equal(payload.LongLength, putMeta.Size);
        Assert.Equal("text/plain", putMeta.ContentType);
        Assert.False(string.IsNullOrWhiteSpace(putMeta.ETag));
        Assert.Equal("team-core", putMeta.CustomMetadata["owner"]);

        Assert.True(await storage.ExistsAsync("docs/2026/welcome.txt", TestContext.Current.CancellationToken));
        Assert.False(await storage.ExistsAsync("docs/2026/missing.txt", TestContext.Current.CancellationToken));

        StorageObjectMetadata? fetchedMeta = await storage.GetMetadataAsync(
            "docs/2026/welcome.txt",
            TestContext.Current.CancellationToken);
        Assert.NotNull(fetchedMeta);
        Assert.Equal(payload.LongLength, fetchedMeta.Size);
        Assert.Equal("text/plain", fetchedMeta.ContentType);
        Assert.Equal("team-core", fetchedMeta.CustomMetadata["owner"]);

        await using StorageObject? fetched = await storage.GetAsync(
            "docs/2026/welcome.txt",
            TestContext.Current.CancellationToken);
        Assert.NotNull(fetched);
        using StreamReader reader = new(fetched.Content, Encoding.UTF8);
        Assert.Equal("hello multi-node kern storage", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));

        Assert.Null(await storage.GetAsync("docs/2026/missing.txt", TestContext.Current.CancellationToken));
        Assert.Null(await storage.GetMetadataAsync("docs/2026/missing.txt", TestContext.Current.CancellationToken));

        Assert.True(await storage.DeleteAsync("docs/2026/welcome.txt", TestContext.Current.CancellationToken));
        Assert.False(await storage.DeleteAsync("docs/2026/welcome.txt", TestContext.Current.CancellationToken));
        Assert.False(await storage.ExistsAsync("docs/2026/welcome.txt", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutFromNonSeekableStreamEnforcesSizeLimitAndStoresContent()
    {
        IKernStorage storage = CreateStorage(new KernStorageOptions { MaxUploadBytes = 16 });

        byte[] okPayload = Encoding.UTF8.GetBytes("1234567890abcdef");
        await using NonSeekableStream okStream = new(okPayload);
        StorageObjectMetadata meta = await storage.PutAsync(
            "stream/ok.bin",
            okStream,
            new StoragePutOptions { ContentType = "application/octet-stream" },
            TestContext.Current.CancellationToken);
        Assert.Equal(16, meta.Size);

        byte[] tooLargePayload = new byte[17];
        await using NonSeekableStream tooLargeStream = new(tooLargePayload);
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.PutAsync(
                "stream/too-large.bin",
                tooLargeStream,
                new StoragePutOptions { ContentType = "application/octet-stream" },
                TestContext.Current.CancellationToken));

        Assert.False(await storage.ExistsAsync("stream/too-large.bin", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutRejectsOversizedSeekableStreamAndDeclaredLength()
    {
        IKernStorage storage = CreateStorage(new KernStorageOptions { MaxUploadBytes = 10 });

        await using MemoryStream tooBig = new(new byte[11]);
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.PutAsync("oversized/seekable.bin", tooBig, cancellationToken: TestContext.Current.CancellationToken));

        await using MemoryStream small = new(new byte[4]);
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.PutAsync(
                "oversized/declared.bin",
                small,
                new StoragePutOptions { ContentLength = 11 },
                TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../secret.txt")]
    [InlineData("uploads/../../etc/passwd")]
    [InlineData("uploads/./file.txt")]
    [InlineData("/leading/slash.txt")]
    [InlineData("trailing/slash/")]
    [InlineData("double//slash.txt")]
    [InlineData(@"windows\backslash.txt")]
    [InlineData("null\0byte.txt")]
    [InlineData("bad\nnewline.txt")]
    [InlineData("bad?query=1")]
    public async Task OperationsRejectUnsafeOrInvalidKeys(string badKey)
    {
        IKernStorage storage = CreateStorage(new KernStorageOptions());
        await using MemoryStream stream = new([1, 2, 3]);

        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.PutAsync(badKey, stream, cancellationToken: TestContext.Current.CancellationToken));
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.GetAsync(badKey, TestContext.Current.CancellationToken));
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.ExistsAsync(badKey, TestContext.Current.CancellationToken));
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.GetMetadataAsync(badKey, TestContext.Current.CancellationToken));
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.DeleteAsync(badKey, TestContext.Current.CancellationToken));
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.CreateSignedDownloadUrlAsync(badKey, cancellationToken: TestContext.Current.CancellationToken));
        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.CreateSignedUploadUrlAsync(badKey, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("image/svg+xml")]
    [InlineData("application/javascript")]
    [InlineData("not-a-mime-type")]
    [InlineData("text/plain\r\nX-Injected: true")]
    public async Task PutRejectsDisallowedOrMalformedContentTypes(string badContentType)
    {
        IKernStorage storage = CreateStorage(new KernStorageOptions());
        await using MemoryStream stream = new([1, 2, 3]);

        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.PutAsync(
                "uploads/file.dat",
                stream,
                new StoragePutOptions { ContentType = badContentType },
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SignedDownloadAndUploadUrlsRespectLifetimeAndRedactToString()
    {
        IKernStorage storage = CreateStorage(new KernStorageOptions
        {
            DefaultSignedUrlLifetime = TimeSpan.FromMinutes(10),
            MaxSignedUrlLifetime = TimeSpan.FromHours(1),
        });

        StorageSignedUrl downloadUrl = await storage.CreateSignedDownloadUrlAsync(
            "reports/q2.pdf",
            new StorageSignedUrlOptions
            {
                ExpiresIn = TimeSpan.FromMinutes(5),
                DownloadFileName = "q2-report.pdf",
            },
            TestContext.Current.CancellationToken);

        Assert.Equal("GET", downloadUrl.Method);
        Assert.Equal(TimeProvider.GetUtcNow().AddMinutes(5), downloadUrl.ExpiresAt);
        Assert.True(downloadUrl.Url.IsAbsoluteUri);
        Assert.False(string.IsNullOrEmpty(downloadUrl.Url.Query));
        Assert.DoesNotContain(downloadUrl.Url.Query, downloadUrl.ToString(), StringComparison.Ordinal);

        StorageSignedUrl uploadUrl = await storage.CreateSignedUploadUrlAsync(
            "reports/q3.pdf",
            new StorageSignedUrlOptions
            {
                ExpiresIn = TimeSpan.FromMinutes(15),
                ContentType = "application/pdf",
            },
            TestContext.Current.CancellationToken);

        Assert.Equal("PUT", uploadUrl.Method);
        Assert.Equal(TimeProvider.GetUtcNow().AddMinutes(15), uploadUrl.ExpiresAt);
        Assert.True(uploadUrl.Url.IsAbsoluteUri);

        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.CreateSignedDownloadUrlAsync(
                "reports/q2.pdf",
                new StorageSignedUrlOptions { ExpiresIn = TimeSpan.Zero },
                TestContext.Current.CancellationToken));

        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.CreateSignedDownloadUrlAsync(
                "reports/q2.pdf",
                new StorageSignedUrlOptions { ExpiresIn = TimeSpan.FromHours(2) },
                TestContext.Current.CancellationToken));

        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.CreateSignedDownloadUrlAsync(
                "reports/q2.pdf",
                new StorageSignedUrlOptions { DownloadFileName = "bad\r\nheader.pdf" },
                TestContext.Current.CancellationToken));

        _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
            storage.CreateSignedUploadUrlAsync(
                "reports/q3.html",
                new StorageSignedUrlOptions { ContentType = "text/html" },
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckHealthSucceeds()
    {
        IKernStorage storage = CreateStorage(new KernStorageOptions());
        await storage.CheckHealthAsync(TestContext.Current.CancellationToken);
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(remaining, count);
            Buffer.BlockCopy(data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public sealed class InMemoryStorageContractTests : StorageContractTestsBase
{
    protected override string ExpectedDriverName => "in-memory";

    protected override IKernStorage CreateStorage(KernStorageOptions options) =>
        new InMemoryStorage(options, TimeProvider);

    [Fact]
    public async Task SignedUrlVerifiesBeforeExpirationAndFailsAfterExpiration()
    {
        KernStorageOptions options = new() { SigningSecret = "test-signing-secret" };
        InMemoryStorage storage = new(options, TimeProvider);

        StorageSignedUrl signed = await storage.CreateSignedDownloadUrlAsync(
            "docs/readme.txt",
            new StorageSignedUrlOptions { ExpiresIn = TimeSpan.FromMinutes(5) },
            TestContext.Current.CancellationToken);

        Assert.True(KernStorageValidator.VerifySignedUrl(
            signed.Url,
            "docs/readme.txt",
            "GET",
            "test-signing-secret",
            TimeProvider.GetUtcNow()));

        Assert.False(KernStorageValidator.VerifySignedUrl(
            signed.Url,
            "docs/other.txt",
            "GET",
            "test-signing-secret",
            TimeProvider.GetUtcNow()));

        TimeProvider.Advance(TimeSpan.FromMinutes(6));
        Assert.False(KernStorageValidator.VerifySignedUrl(
            signed.Url,
            "docs/readme.txt",
            "GET",
            "test-signing-secret",
            TimeProvider.GetUtcNow()));
    }
}

public sealed class LocalFileStorageContractTests : StorageContractTestsBase
{
    private readonly List<string> _tempDirs = [];

    protected override string ExpectedDriverName => "local";

    protected override IKernStorage CreateStorage(KernStorageOptions options)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-storage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);
        options.UseLocal(tempDir);
        return new LocalFileStorage(options, TimeProvider);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
        {
            return;
        }

        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public async Task LocalFileStorageRejectsSymlinkEscape()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-storage-symlink-{Guid.NewGuid():N}");
        string outsideFile = Path.Combine(Path.GetTempPath(), $"kern-outside-{Guid.NewGuid():N}.txt");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);

        try
        {
            await File.WriteAllTextAsync(outsideFile, "outside secret", TestContext.Current.CancellationToken);
            string objectsDir = Path.Combine(tempDir, "objects");
            Directory.CreateDirectory(objectsDir);
            string linkPath = Path.Combine(objectsDir, "escape.txt");
            _ = File.CreateSymbolicLink(linkPath, outsideFile);

            KernStorageOptions options = new();
            options.UseLocal(tempDir);
            LocalFileStorage storage = new(options, TimeProvider);

            _ = await Assert.ThrowsAsync<StorageValidationException>(() =>
                storage.GetAsync("escape.txt", TestContext.Current.CancellationToken));
        }
        finally
        {
            if (File.Exists(outsideFile))
            {
                File.Delete(outsideFile);
            }
        }
    }
}

public sealed class S3StorageContractTests : StorageContractTestsBase
{
    protected override string ExpectedDriverName => "s3";

    protected override IKernStorage CreateStorage(KernStorageOptions options)
    {
        options.UseS3(static s3 =>
        {
            s3.Bucket = "kern-test-bucket";
            s3.Region = "us-east-1";
            s3.ServiceUrl = new Uri("https://s3.local.test");
            s3.ForcePathStyle = true;
        });

        FakeAmazonS3Client fakeClient = new(TimeProvider);
        S3Storage storage = new(options, fakeClient, ownsClient: true, TimeProvider);
        TrackDisposable(storage);
        return storage;
    }

    private sealed class FakeAmazonS3Client(TimeProvider timeProvider)
        : AmazonS3Client(
            new BasicAWSCredentials("test-access-key", "test-secret-key"),
            new AmazonS3Config { RegionEndpoint = RegionEndpoint.USEast1 })
    {
        private readonly ConcurrentDictionary<string, FakeObject> _objects = new(StringComparer.Ordinal);

        public override async Task<PutObjectResponse> PutObjectAsync(
            PutObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            using MemoryStream buffer = new();
            await request.InputStream.CopyToAsync(buffer, cancellationToken);
            byte[] data = buffer.ToArray();
            string etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(data))}\"";

            Dictionary<string, string> meta = new(StringComparer.OrdinalIgnoreCase);
            foreach (string key in request.Metadata.Keys)
            {
                meta[key] = request.Metadata[key];
            }

            _objects[$"{request.BucketName}/{request.Key}"] = new FakeObject(
                data,
                request.ContentType ?? "application/octet-stream",
                etag,
                timeProvider.GetUtcNow().UtcDateTime,
                meta);

            return new PutObjectResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                ETag = etag,
            };
        }

        public override Task<GetObjectResponse> GetObjectAsync(
            GetObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!_objects.TryGetValue($"{request.BucketName}/{request.Key}", out FakeObject? obj))
            {
                throw new AmazonS3Exception("Not found")
                {
                    StatusCode = HttpStatusCode.NotFound,
                    ErrorCode = "NoSuchKey",
                };
            }

            GetObjectResponse response = new()
            {
                HttpStatusCode = HttpStatusCode.OK,
                BucketName = request.BucketName,
                Key = request.Key,
                ETag = obj.ETag,
                LastModified = obj.LastModified,
                ResponseStream = new MemoryStream(obj.Data, writable: false),
            };
            response.Headers.ContentType = obj.ContentType;
            response.Headers.ContentLength = obj.Data.LongLength;
            foreach ((string key, string value) in obj.Metadata)
            {
                response.Metadata[key] = value;
            }

            return Task.FromResult(response);
        }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            GetObjectMetadataRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!_objects.TryGetValue($"{request.BucketName}/{request.Key}", out FakeObject? obj))
            {
                throw new AmazonS3Exception("Not found")
                {
                    StatusCode = HttpStatusCode.NotFound,
                    ErrorCode = "NotFound",
                };
            }

            GetObjectMetadataResponse response = new()
            {
                HttpStatusCode = HttpStatusCode.OK,
                ETag = obj.ETag,
                LastModified = obj.LastModified,
            };
            response.Headers.ContentType = obj.ContentType;
            response.Headers.ContentLength = obj.Data.LongLength;
            foreach ((string key, string value) in obj.Metadata)
            {
                response.Metadata[key] = value;
            }

            return Task.FromResult(response);
        }

        public override Task<DeleteObjectResponse> DeleteObjectAsync(
            DeleteObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            _ = _objects.TryRemove($"{request.BucketName}/{request.Key}", out _);
            return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
        }

        public override Task<ListObjectsV2Response> ListObjectsV2Async(
            ListObjectsV2Request request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ListObjectsV2Response
            {
                HttpStatusCode = HttpStatusCode.OK,
                Name = request.BucketName,
            });
        }

        private sealed record FakeObject(
            byte[] Data,
            string ContentType,
            string ETag,
            DateTime LastModified,
            Dictionary<string, string> Metadata);
    }
}
