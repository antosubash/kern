using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Kern.Core.Pagination;

/// <summary>
/// Tamper-evident, encrypted pagination cursor codec backed by ASP.NET Core <see cref="IDataProtectionProvider"/>.
/// Raw database keys and sort values are never exposed in URLs, responses, or error messages.
/// </summary>
public sealed class DataProtectionCursorCodec : IKernCursorCodec
{
    public const int CurrentVersion = 1;
    private const string _invalidCursorMessage = "Cursor is invalid or has been tampered with.";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4,
    };

    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly string _rootPurpose;
    private readonly int _maxCursorLength;

    public DataProtectionCursorCodec(
        IDataProtectionProvider dataProtectionProvider,
        IOptions<KernPaginationOptions>? options = null)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);

        KernPaginationOptions effective = options?.Value ?? new KernPaginationOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(effective.CursorPurpose);
        ArgumentOutOfRangeException.ThrowIfLessThan(effective.MaxCursorLength, 16);

        _dataProtectionProvider = dataProtectionProvider;
        _rootPurpose = effective.CursorPurpose;
        _maxCursorLength = effective.MaxCursorLength;
    }

    public string Encode(CursorPayload payload, string purpose)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload.Sort);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload.Id);
        ArgumentNullException.ThrowIfNull(payload.Value);

        if (payload.Version != CurrentVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"Unsupported cursor payload version {payload.Version}.");
        }

        if (payload.Direction is not (SortDirection.Ascending or SortDirection.Descending))
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "Cursor sort direction is invalid.");
        }

        IDataProtector protector = _dataProtectionProvider.CreateProtector(_rootPurpose, purpose);
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, _jsonOptions);
        byte[] protectedBytes = protector.Protect(plaintext);
        return WebEncoders.Base64UrlEncode(protectedBytes);
    }

    public bool TryDecode(
        string cursor,
        string expectedPurpose,
        out CursorPayload? payload,
        out string? error)
    {
        payload = null;
        error = _invalidCursorMessage;

        if (string.IsNullOrWhiteSpace(cursor) || string.IsNullOrWhiteSpace(expectedPurpose))
        {
            return false;
        }

        if (cursor.Length > _maxCursorLength)
        {
            error = "Cursor exceeds the maximum allowed length.";
            return false;
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = WebEncoders.Base64UrlDecode(cursor);
        }
        catch (FormatException)
        {
            return false;
        }

        if (protectedBytes.Length == 0)
        {
            return false;
        }

        byte[] plaintext;
        try
        {
            IDataProtector protector = _dataProtectionProvider.CreateProtector(_rootPurpose, expectedPurpose);
            plaintext = protector.Unprotect(protectedBytes);
        }
        catch (CryptographicException)
        {
            return false;
        }

        CursorPayload? decoded;
        try
        {
            decoded = JsonSerializer.Deserialize<CursorPayload>(plaintext, _jsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (decoded is null ||
            decoded.Version != CurrentVersion ||
            string.IsNullOrWhiteSpace(decoded.Sort) ||
            string.IsNullOrWhiteSpace(decoded.Id) ||
            decoded.Value is null ||
            decoded.Direction is not (SortDirection.Ascending or SortDirection.Descending))
        {
            return false;
        }

        payload = decoded;
        error = null;
        return true;
    }
}

/// <summary>
/// Dependency injection registration helpers for Kern pagination services.
/// </summary>
public static class KernPaginationExtensions
{
    /// <summary>
    /// Registers <see cref="IKernCursorCodec"/> backed by ASP.NET Core Data Protection.
    /// Multi-node deployments share the configured Data Protection key ring (for example via <c>Kern.Auth</c>).
    /// </summary>
    public static IServiceCollection AddKernPagination(
        this IServiceCollection services,
        Action<KernPaginationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddDataProtection();
        services.AddOptions<KernPaginationOptions>()
            .Validate(
                static opts => !string.IsNullOrWhiteSpace(opts.CursorPurpose) && opts.MaxCursorLength >= 16,
                "KernPaginationOptions requires a non-empty CursorPurpose and MaxCursorLength >= 16.")
            .ValidateOnStart();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddSingleton<IKernCursorCodec, DataProtectionCursorCodec>();
        return services;
    }
}
