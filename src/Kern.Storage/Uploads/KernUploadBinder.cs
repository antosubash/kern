using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Kern.Storage.Uploads;

/// <summary>
/// Strictly binds and validates multipart form uploads against <see cref="KernStorageOptions"/>
/// and <see cref="KernUploadPolicy"/>, rejecting unknown fields, path traversal, oversized files,
/// disallowed MIME/extension pairs, and magic-byte mismatches without leaking raw client paths (Rules 11, 14 &amp; 20).
/// </summary>
public static class KernUploadBinder
{
    private const int _maxFileNameLength = 255;

    public static (string SafeFileName, string Extension) ValidateFileName(string? rawFileName, KernUploadPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (string.IsNullOrWhiteSpace(rawFileName))
        {
            throw new StorageValidationException("File name must not be blank.");
        }

        if (rawFileName.Length > _maxFileNameLength)
        {
            throw new StorageValidationException($"File name length must not exceed {_maxFileNameLength} characters.");
        }

        if (rawFileName.Contains('/', StringComparison.Ordinal) ||
            rawFileName.Contains('\\', StringComparison.Ordinal) ||
            rawFileName.Contains('\0', StringComparison.Ordinal))
        {
            throw new StorageValidationException("File name contains forbidden path characters.");
        }

        string trimmed = rawFileName.Trim();
        if (string.Equals(trimmed, ".", StringComparison.Ordinal) ||
            string.Equals(trimmed, "..", StringComparison.Ordinal))
        {
            throw new StorageValidationException("File name contains an invalid or unsafe path segment.");
        }

        string safeFileName = KernStorageValidator.ValidateAndNormalizeKey(trimmed);

        string extension = Path.GetExtension(safeFileName);
        if (string.IsNullOrEmpty(extension))
        {
            throw new StorageValidationException("File name must include an allowed extension.");
        }

        if (!policy.AllowedExtensions.Contains(extension))
        {
            throw new StorageValidationException($"File extension '{extension}' is not allowed by upload policy.");
        }

#pragma warning disable CA1308 // File extensions are normalized lowercase for deterministic policy checks.
        return (safeFileName, extension.ToLowerInvariant());
#pragma warning restore CA1308
    }

    public static string BuildSafeObjectKey(string safeFileName, Guid uploadId, string? keyPrefix = null)
    {
        string idSegment = uploadId.ToString("N");
        string relative = string.IsNullOrWhiteSpace(keyPrefix)
            ? $"uploads/{idSegment}/{safeFileName}"
            : $"{keyPrefix.Trim('/')}/{idSegment}/{safeFileName}";

        return KernStorageValidator.ValidateAndNormalizeKey(relative);
    }

    public static string ValidateUploadContentType(
        string? contentType,
        KernStorageOptions storageOptions,
        KernUploadPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentNullException.ThrowIfNull(policy);

        string normalized = KernStorageValidator.ValidateContentType(contentType, storageOptions);
        if (!policy.AllowedContentTypes.Contains(normalized))
        {
            throw new StorageValidationException($"Content-Type '{normalized}' is not allowed by upload policy.");
        }

        return normalized;
    }

    public static async Task<UploadBindingResult> BindAndValidateMultipartAsync(
        HttpRequest request,
        KernStorageOptions storageOptions,
        KernUploadPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentNullException.ThrowIfNull(policy);

        Dictionary<string, List<string>> errors = new(StringComparer.Ordinal);
        if (!request.HasFormContentType)
        {
            AddError(errors, "form", "Request content type must be multipart/form-data.");
            return Failed(errors);
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(cancellationToken);
        }
        catch (InvalidDataException)
        {
            AddError(errors, "form", "Multipart form payload is malformed or exceeds server limits.");
            return Failed(errors);
        }
        catch (BadHttpRequestException)
        {
            AddError(errors, "form", "Multipart form payload could not be parsed.");
            return Failed(errors);
        }

        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach ((string fieldName, StringValues values) in form)
        {
            if (policy.AllowAntiforgeryTokenField &&
                string.Equals(fieldName, KernUploadPolicy.AntiforgeryTokenFieldName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!policy.AllowedFormFields.Contains(fieldName))
            {
                AddError(errors, fieldName, $"Unknown form field '{fieldName}' is not allowed.");
                continue;
            }

            if (values.Count != 1)
            {
                AddError(errors, fieldName, $"Form field '{fieldName}' must appear exactly once.");
                continue;
            }

            string value = values[0] ?? string.Empty;
            if (value.Length > policy.MaxFieldLength)
            {
                AddError(errors, fieldName, $"Form field '{fieldName}' length must not exceed {policy.MaxFieldLength} characters.");
                continue;
            }

            fields[fieldName] = value;
        }

        int maxFiles = Math.Clamp(policy.MaxFiles, 1, KernUploadPolicy.MaxAllowedFiles);
        if (policy.RequireAtLeastOneFile && form.Files.Count == 0)
        {
            AddError(errors, KernUploadPolicy.DefaultFileFieldName, "At least one file is required.");
        }
        else if (form.Files.Count > maxFiles)
        {
            AddError(errors, KernUploadPolicy.DefaultFileFieldName, $"At most {maxFiles} file(s) may be uploaded per request.");
        }

        long maxFileBytes = Math.Min(policy.MaxFileBytes, storageOptions.MaxUploadBytes);
        List<ValidatedUploadFile> files = [];

        foreach (IFormFile file in form.Files)
        {
            if (!policy.AllowedFileFields.Contains(file.Name))
            {
                AddError(errors, file.Name, $"Unknown file field '{file.Name}' is not allowed.");
                continue;
            }

            ValidatedUploadFile? validated = await ValidateSingleFileAsync(
                file,
                storageOptions,
                policy,
                maxFileBytes,
                errors,
                cancellationToken);

            if (validated is not null)
            {
                files.Add(validated);
            }
        }

        if (errors.Count > 0)
        {
            return Failed(errors);
        }

        return new UploadBindingResult(
            IsValid: true,
            Files: files,
            Fields: fields,
            Errors: UploadBindingResult.EmptyErrors);
    }

    public static IResult ToValidationProblem(UploadBindingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return TypedResults.ValidationProblem(result.Errors);
    }

    private static async Task<ValidatedUploadFile?> ValidateSingleFileAsync(
        IFormFile file,
        KernStorageOptions storageOptions,
        KernUploadPolicy policy,
        long maxFileBytes,
        Dictionary<string, List<string>> errors,
        CancellationToken cancellationToken)
    {
        bool fileValid = true;
        string safeFileName = string.Empty;
        string extension = string.Empty;
        string contentType = string.Empty;

        try
        {
            (safeFileName, extension) = ValidateFileName(file.FileName, policy);
        }
        catch (StorageValidationException ex)
        {
            AddError(errors, file.Name, ex.Message);
            fileValid = false;
        }

        if (!policy.AllowEmptyFiles && file.Length <= 0)
        {
            AddError(errors, file.Name, "Uploaded file must not be empty.");
            fileValid = false;
        }
        else if (file.Length > maxFileBytes)
        {
            AddError(errors, file.Name, $"Uploaded file exceeds the maximum allowed size of {maxFileBytes} bytes.");
            fileValid = false;
        }

        try
        {
            contentType = ValidateUploadContentType(file.ContentType, storageOptions, policy);
        }
        catch (StorageValidationException ex)
        {
            AddError(errors, file.Name, ex.Message);
            fileValid = false;
        }

        if (fileValid && !UploadMagicBytes.IsExtensionCompatibleWithContentType(extension, contentType))
        {
            AddError(errors, file.Name, $"File extension '{extension}' does not match Content-Type '{contentType}'.");
            fileValid = false;
        }

        if (fileValid && policy.VerifyMagicBytes)
        {
            await using Stream peekStream = file.OpenReadStream();
            (bool magicOk, string? magicError) = await UploadMagicBytes.ValidateStreamPrefixAsync(
                peekStream,
                contentType,
                cancellationToken);
            if (!magicOk)
            {
                AddError(errors, file.Name, magicError ?? "File content does not match the declared media type.");
                fileValid = false;
            }
        }

        return fileValid
            ? new ValidatedUploadFile(file.Name, file, safeFileName, extension, contentType, file.Length)
            : null;
    }

    private static UploadBindingResult Failed(Dictionary<string, List<string>> errors)
    {
        Dictionary<string, string[]> materialized = new(errors.Count, StringComparer.Ordinal);
        foreach ((string key, List<string> messages) in errors)
        {
            materialized[key] = [.. messages];
        }

        return new UploadBindingResult(
            IsValid: false,
            Files: UploadBindingResult.EmptyFiles,
            Fields: UploadBindingResult.EmptyFields,
            Errors: materialized);
    }

    private static void AddError(Dictionary<string, List<string>> errors, string key, string message)
    {
        string normalizedKey = string.IsNullOrWhiteSpace(key) ? "form" : key;
        if (!errors.TryGetValue(normalizedKey, out List<string>? list))
        {
            list = [];
            errors[normalizedKey] = list;
        }

        list.Add(message);
    }
}
