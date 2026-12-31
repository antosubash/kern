using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Kern.Core;
using Kern.Playground.Routes;
using Kern.Storage;
using Kern.Storage.Drivers;
using Kern.Storage.Uploads;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class UploadValidationAndFlowTests
{
    private static readonly DateTimeOffset _baseNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] _validPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static readonly byte[] _validJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] _validGif = "GIF89a\x01\x00\x01\x00"u8.ToArray();
    private static readonly byte[] _validWebp = "RIFF\x24\x00\x00\x00WEBPVP8 "u8.ToArray();
    private static readonly byte[] _validPdf = "%PDF-1.7\n1 0 obj\n"u8.ToArray();
    private static readonly byte[] _mzExecutable = "MZ\x90\x00\x03\x00"u8.ToArray();

    [Theory]
    [InlineData("image/png", "png")]
    [InlineData("image/jpeg", "jpeg")]
    [InlineData("image/gif", "gif")]
    [InlineData("image/webp", "webp")]
    [InlineData("application/pdf", "pdf")]
    [InlineData("application/json", "json")]
    [InlineData("text/plain", "txt")]
    [InlineData("text/csv", "csv")]
    public void MagicBytes_AcceptValidFormats(string contentType, string kind)
    {
        byte[] sample = kind switch
        {
            "png" => _validPng,
            "jpeg" => _validJpeg,
            "gif" => _validGif,
            "webp" => _validWebp,
            "pdf" => _validPdf,
            "json" => "{\"ok\":true}"u8.ToArray(),
            "txt" => "hello world"u8.ToArray(),
            "csv" => "id,name\n1,kern\n"u8.ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        Assert.True(UploadMagicBytes.TryValidate(sample, contentType, out string? error));
        Assert.Null(error);
    }

    [Fact]
    public void MagicBytes_RejectsSpoofedOrBinarySignatures()
    {
        Assert.False(UploadMagicBytes.TryValidate(_validPng, "application/pdf", out string? pdfErr));
        Assert.NotNull(pdfErr);

        Assert.False(UploadMagicBytes.TryValidate(_validPdf, "image/png", out string? pngErr));
        Assert.NotNull(pngErr);

        Assert.False(UploadMagicBytes.TryValidate(_mzExecutable, "text/plain", out string? txtErr));
        Assert.NotNull(txtErr);

        Assert.False(UploadMagicBytes.TryValidate("hello\0world"u8, "text/csv", out string? csvErr));
        Assert.NotNull(csvErr);

        Assert.False(UploadMagicBytes.TryValidate("not-json"u8, "application/json", out string? jsonErr));
        Assert.NotNull(jsonErr);

        Assert.False(UploadMagicBytes.TryValidate("RIFF\x00\x00\x00\x00AVI "u8, "image/webp", out string? webpErr));
        Assert.NotNull(webpErr);
    }

    [Fact]
    public void ExtensionCompatibility_RejectsMismatchedAndOctetStreamSpoofing()
    {
        Assert.True(UploadMagicBytes.IsExtensionCompatibleWithContentType(".png", "image/png"));
        Assert.True(UploadMagicBytes.IsExtensionCompatibleWithContentType(".JPG", "image/jpeg"));
        Assert.False(UploadMagicBytes.IsExtensionCompatibleWithContentType(".png", "application/pdf"));
        Assert.False(UploadMagicBytes.IsExtensionCompatibleWithContentType(".png", "application/octet-stream"));
        Assert.False(UploadMagicBytes.IsExtensionCompatibleWithContentType(".txt", "application/octet-stream"));
        Assert.True(UploadMagicBytes.IsExtensionCompatibleWithContentType(".bin", "application/octet-stream"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../secret.txt")]
    [InlineData("sub/file.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("..\\evil.png")]
    [InlineData("folder\\evil.png")]
    [InlineData("bad\0name.png")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("noextension")]
    [InlineData("script.html")]
    [InlineData("vector.svg")]
    [InlineData("program.exe")]
    public void ValidateFileName_RejectsTraversalAndDisallowedExtensions(string rawFileName)
    {
        KernUploadPolicy policy = new();
        StorageValidationException ex = Assert.Throws<StorageValidationException>(
            () => KernUploadBinder.ValidateFileName(rawFileName, policy));

        if (rawFileName.Contains("secret", StringComparison.Ordinal) || rawFileName.Contains("passwd", StringComparison.Ordinal))
        {
            Assert.DoesNotContain(rawFileName, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ValidateFileName_RejectsOverlongNames()
    {
        KernUploadPolicy policy = new();
        string longName = new string('a', 260) + ".png";
        _ = Assert.Throws<StorageValidationException>(() => KernUploadBinder.ValidateFileName(longName, policy));
    }

    [Fact]
    public async Task PresignConfirmAndCleanup_HandlesHappyPathMismatchesExpiryAndRedaction()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_baseNow);
        KernStorageOptions options = new()
        {
            MaxUploadBytes = 1024,
            SigningSecret = "unit-test-signing-secret-material-only",
            DefaultSignedUrlLifetime = TimeSpan.FromMinutes(10),
        };
        InMemoryStorage storage = new(options, timeProvider);
        InMemoryPendingUploadStore pendingStore = new(timeProvider);
        KernUploadCoordinator coordinator = new(storage, pendingStore, options, timeProvider);
        KernUploadPolicy policy = KernUploadPolicy.CreateDefault(options);

        // Happy path + Rule 14 redaction on ToString()
        PresignUploadResult presigned = await coordinator.CreatePresignedUploadAsync(
            new PresignUploadRequest("diagram.png", "image/png", _validPng.Length, "tasks/1", OwnerId: "user-1"),
            policy,
            ct);

        string redacted = presigned.ToString();
        Assert.DoesNotContain("sig=", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("?", redacted, StringComparison.Ordinal);

        // Confirm before upload -> missing object
        UploadConfirmationResult missing = await coordinator.ConfirmUploadAsync(presigned.UploadId, policy, "user-1", ct);
        Assert.False(missing.Confirmed);
        Assert.Equal(StatusCodes.Status400BadRequest, missing.StatusCode);

        // Wrong owner -> 404 (do not reveal existence)
        UploadConfirmationResult wrongOwner = await coordinator.ConfirmUploadAsync(presigned.UploadId, policy, "user-2", ct);
        Assert.False(wrongOwner.Confirmed);
        Assert.Equal(StatusCodes.Status404NotFound, wrongOwner.StatusCode);

        // Upload valid bytes and confirm
        await using (MemoryStream pngStream = new(_validPng))
        {
            _ = await storage.PutAsync(
                presigned.ObjectKey,
                pngStream,
                new StoragePutOptions { ContentType = "image/png", ContentLength = _validPng.Length },
                ct);
        }

        UploadConfirmationResult confirmed = await coordinator.ConfirmUploadAsync(presigned.UploadId, policy, "user-1", ct);
        Assert.True(confirmed.Confirmed);
        Assert.Equal(StatusCodes.Status200OK, confirmed.StatusCode);

        // Double confirm -> 409 Conflict
        UploadConfirmationResult doubleConfirm = await coordinator.ConfirmUploadAsync(presigned.UploadId, policy, "user-1", ct);
        Assert.False(doubleConfirm.Confirmed);
        Assert.Equal(StatusCodes.Status409Conflict, doubleConfirm.StatusCode);

        // Size mismatch -> rejected and object deleted
        PresignUploadResult sizePresign = await coordinator.CreatePresignedUploadAsync(
            new PresignUploadRequest("note.txt", "text/plain", 10, "tasks/1"),
            policy,
            ct);
        await using (MemoryStream wrongSize = new("short"u8.ToArray()))
        {
            _ = await storage.PutAsync(sizePresign.ObjectKey, wrongSize, new StoragePutOptions { ContentType = "text/plain" }, ct);
        }

        UploadConfirmationResult sizeMismatch = await coordinator.ConfirmUploadAsync(sizePresign.UploadId, policy, null, ct);
        Assert.False(sizeMismatch.Confirmed);
        Assert.Equal(StatusCodes.Status400BadRequest, sizeMismatch.StatusCode);
        Assert.False(await storage.ExistsAsync(sizePresign.ObjectKey, ct));

        // Content-Type mismatch -> rejected and object deleted
        PresignUploadResult typePresign = await coordinator.CreatePresignedUploadAsync(
            new PresignUploadRequest("doc.pdf", "application/pdf", _validPdf.Length, "tasks/1"),
            policy,
            ct);
        await using (MemoryStream wrongType = new(_validPdf))
        {
            _ = await storage.PutAsync(typePresign.ObjectKey, wrongType, new StoragePutOptions { ContentType = "text/plain" }, ct);
        }

        UploadConfirmationResult typeMismatch = await coordinator.ConfirmUploadAsync(typePresign.UploadId, policy, null, ct);
        Assert.False(typeMismatch.Confirmed);
        Assert.Equal(StatusCodes.Status400BadRequest, typeMismatch.StatusCode);
        Assert.False(await storage.ExistsAsync(typePresign.ObjectKey, ct));

        // Magic-byte mismatch -> rejected and object deleted
        PresignUploadResult magicPresign = await coordinator.CreatePresignedUploadAsync(
            new PresignUploadRequest("fake.pdf", "application/pdf", _validPng.Length, "tasks/1"),
            policy,
            ct);
        await using (MemoryStream fakePdf = new(_validPng))
        {
            _ = await storage.PutAsync(magicPresign.ObjectKey, fakePdf, new StoragePutOptions { ContentType = "application/pdf" }, ct);
        }

        UploadConfirmationResult magicMismatch = await coordinator.ConfirmUploadAsync(magicPresign.UploadId, policy, null, ct);
        Assert.False(magicMismatch.Confirmed);
        Assert.Equal(StatusCodes.Status400BadRequest, magicMismatch.StatusCode);
        Assert.False(await storage.ExistsAsync(magicPresign.ObjectKey, ct));

        // Expired presign + orphan cleanup job removes backing object while preserving confirmed object
        PresignUploadResult orphanPresign = await coordinator.CreatePresignedUploadAsync(
            new PresignUploadRequest("orphan.txt", "text/plain", 6, "tasks/1", ExpiresIn: TimeSpan.FromMinutes(2)),
            policy,
            ct);
        await using (MemoryStream orphanBytes = new("orphan"u8.ToArray()))
        {
            _ = await storage.PutAsync(orphanPresign.ObjectKey, orphanBytes, new StoragePutOptions { ContentType = "text/plain" }, ct);
        }

        timeProvider.Advance(TimeSpan.FromMinutes(3));

        UploadConfirmationResult expiredConfirm = await coordinator.ConfirmUploadAsync(orphanPresign.UploadId, policy, null, ct);
        Assert.False(expiredConfirm.Confirmed);
        Assert.Equal(StatusCodes.Status410Gone, expiredConfirm.StatusCode);
        Assert.False(await storage.ExistsAsync(orphanPresign.ObjectKey, ct));

        // Another unconfirmed orphan swept by OrphanUploadCleanupJobHandler
        PresignUploadResult sweepTarget = await coordinator.CreatePresignedUploadAsync(
            new PresignUploadRequest("sweep.txt", "text/plain", 5, "tasks/1", ExpiresIn: TimeSpan.FromMinutes(2)),
            policy,
            ct);
        await using (MemoryStream sweepBytes = new("sweep"u8.ToArray()))
        {
            _ = await storage.PutAsync(sweepTarget.ObjectKey, sweepBytes, new StoragePutOptions { ContentType = "text/plain" }, ct);
        }

        timeProvider.Advance(TimeSpan.FromMinutes(3));

        OrphanUploadCleanupJobHandler handler = new(coordinator);
        await handler.HandleAsync(new OrphanUploadCleanupJob(50), ct);

        Assert.False(await storage.ExistsAsync(sweepTarget.ObjectKey, ct));
        Assert.True(await storage.ExistsAsync(presigned.ObjectKey, ct));
        Assert.Equal(PendingUploadStatus.Expired, (await pendingStore.GetAsync(sweepTarget.UploadId, ct))?.Status);
    }

    [Fact]
    public async Task Playground_SupportsProxiedMultipartDirectPresignAndBadInputRejection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        // Ensure a task exists
        using HttpResponseMessage createTaskResponse = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Attachment upload test task" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createTaskResponse.StatusCode);
        using System.Text.Json.JsonDocument taskDoc = System.Text.Json.JsonDocument.Parse(
            await createTaskResponse.Content.ReadAsStringAsync(ct));
        int taskId = taskDoc.RootElement.GetProperty("id").GetInt32();

        // 1. Proxied multipart upload happy path
        using MultipartFormDataContent validForm = BuildMultipartForm(
            taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "hello.txt",
            "text/plain",
            "hello attachment"u8.ToArray());
        using HttpResponseMessage uploadResponse = await client.PostAsync(
            new Uri("/api/attachments", UriKind.Relative),
            validForm,
            ct);
        Assert.Equal(HttpStatusCode.Created, uploadResponse.StatusCode);

        // 2. Reject unknown multipart form field (Rule 11)
        using MultipartFormDataContent unknownFieldForm = BuildMultipartForm(
            taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "hello.txt",
            "text/plain",
            "hello attachment"u8.ToArray());
        unknownFieldForm.Add(new StringContent("surprise"), "unexpectedField");
        using HttpResponseMessage unknownFieldResponse = await client.PostAsync(
            new Uri("/api/attachments", UriKind.Relative),
            unknownFieldForm,
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknownFieldResponse.StatusCode);

        // 3. Reject oversized file (> 5 MiB Playground limit)
        byte[] oversized = new byte[(5 * 1024 * 1024) + 16];
        Array.Fill(oversized, (byte)'a');
        using MultipartFormDataContent oversizedForm = BuildMultipartForm(
            taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "huge.txt",
            "text/plain",
            oversized);
        using HttpResponseMessage oversizedResponse = await client.PostAsync(
            new Uri("/api/attachments", UriKind.Relative),
            oversizedForm,
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, oversizedResponse.StatusCode);

        // 4. Reject disallowed MIME / extension / magic-byte mismatch / path traversal
        using MultipartFormDataContent traversalForm = BuildMultipartForm(
            taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "../evil.txt",
            "text/plain",
            "nope"u8.ToArray());
        using HttpResponseMessage traversalResponse = await client.PostAsync(
            new Uri("/api/attachments", UriKind.Relative),
            traversalForm,
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, traversalResponse.StatusCode);

        using MultipartFormDataContent badMagicForm = BuildMultipartForm(
            taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "spoof.pdf",
            "application/pdf",
            _validPng);
        using HttpResponseMessage badMagicResponse = await client.PostAsync(
            new Uri("/api/attachments", UriKind.Relative),
            badMagicForm,
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, badMagicResponse.StatusCode);

        // 5. Reject blank taskId and unknown query param
        using MultipartFormDataContent blankTaskForm = BuildMultipartForm(
            "   ",
            "hello.txt",
            "text/plain",
            "hello"u8.ToArray());
        using HttpResponseMessage blankTaskResponse = await client.PostAsync(
            new Uri("/api/attachments", UriKind.Relative),
            blankTaskForm,
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, blankTaskResponse.StatusCode);

        using HttpResponseMessage unknownQueryResponse = await client.GetAsync(
            new Uri("/api/attachments?unknown=1", UriKind.Relative),
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknownQueryResponse.StatusCode);

        // 6. Direct presign -> PUT -> confirm roundtrip
        using HttpResponseMessage presignResponse = await client.PostAsJsonAsync(
            new Uri("/api/attachments/presign", UriKind.Relative),
            new { taskId, fileName = "logo.png", contentType = "image/png", size = _validPng.Length },
            ct);
        Assert.Equal(HttpStatusCode.OK, presignResponse.StatusCode);
        using System.Text.Json.JsonDocument presignDoc = System.Text.Json.JsonDocument.Parse(
            await presignResponse.Content.ReadAsStringAsync(ct));
        Guid uploadId = presignDoc.RootElement.GetProperty("uploadId").GetGuid();
        string uploadUrl = presignDoc.RootElement.GetProperty("uploadUrl").GetString()!;

        using ByteArrayContent putContent = new(_validPng);
        putContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using HttpResponseMessage putResponse = await client.PutAsync(new Uri(uploadUrl, UriKind.Relative), putContent, ct);
        Assert.Equal(HttpStatusCode.NoContent, putResponse.StatusCode);

        using HttpResponseMessage confirmResponse = await client.PostAsJsonAsync(
            new Uri("/api/attachments/confirm", UriKind.Relative),
            new { uploadId, taskId },
            ct);
        Assert.Equal(HttpStatusCode.Created, confirmResponse.StatusCode);
        using System.Text.Json.JsonDocument confirmDoc = System.Text.Json.JsonDocument.Parse(
            await confirmResponse.Content.ReadAsStringAsync(ct));
        string downloadPath = confirmDoc.RootElement.GetProperty("downloadPath").GetString()!;
        Assert.Equal("direct", confirmDoc.RootElement.GetProperty("uploadMode").GetString());

        using HttpResponseMessage downloadResponse = await client.GetAsync(new Uri(downloadPath, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, downloadResponse.StatusCode);
        Assert.Equal("nosniff", downloadResponse.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(_validPng, await downloadResponse.Content.ReadAsByteArrayAsync(ct));

        // 7. Tampered signature on direct PUT is rejected with 403
        string tamperedUrl = uploadUrl.Replace("sig=", "sig=tampered", StringComparison.Ordinal);
        using ByteArrayContent tamperedBody = new(_validPng);
        tamperedBody.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using HttpResponseMessage tamperedResponse = await client.PutAsync(
            new Uri(tamperedUrl, UriKind.Relative),
            tamperedBody,
            ct);
        Assert.Equal(HttpStatusCode.Forbidden, tamperedResponse.StatusCode);

        // 7b. Replaying the valid signed PUT URL after confirmation is rejected with 409 Conflict
        using ByteArrayContent replayBody = new(_validPng);
        replayBody.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using HttpResponseMessage replayResponse = await client.PutAsync(
            new Uri(uploadUrl, UriKind.Relative),
            replayBody,
            ct);
        Assert.Equal(HttpStatusCode.Conflict, replayResponse.StatusCode);

        // 8. Zero-JS Blazor SSR page renders without <script> tags and rejects missing antiforgery token
        using HttpResponseMessage ssrGet = await client.GetAsync(new Uri("/ssr/attachments", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, ssrGet.StatusCode);
        string ssrHtml = await ssrGet.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("<script", ssrHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("enctype=\"multipart/form-data\"", ssrHtml, StringComparison.Ordinal);
        Assert.Contains("/vendor/kern-ui/kern-ui.css", ssrHtml, StringComparison.Ordinal);

        using MultipartFormDataContent missingCsrfForm = BuildMultipartForm(
            taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "hello.txt",
            "text/plain",
            "hello"u8.ToArray());
        using HttpResponseMessage missingCsrfResponse = await client.PostAsync(
            new Uri("/ssr/attachments", UriKind.Relative),
            missingCsrfForm,
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingCsrfResponse.StatusCode);

        // 9. Inertia GET /attachments renders Attachments component
        using HttpResponseMessage inertiaGet = await client.GetAsync(new Uri("/attachments", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, inertiaGet.StatusCode);
        string inertiaHtml = await inertiaGet.Content.ReadAsStringAsync(ct);
        Assert.Contains("Attachments", inertiaHtml, StringComparison.Ordinal);
    }

    private static MultipartFormDataContent BuildMultipartForm(
        string taskId,
        string fileName,
        string contentType,
        byte[] bytes)
    {
        MultipartFormDataContent form = new();
        form.Add(new StringContent(taskId, Encoding.UTF8), AttachmentRoutes.TaskIdFieldName);
        ByteArrayContent fileContent = new(bytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(fileContent, KernUploadPolicy.DefaultFileFieldName, fileName);
        return form;
    }
}
