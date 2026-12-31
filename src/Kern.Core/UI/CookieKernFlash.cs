using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Kern.Core.UI;

/// <summary>
/// Scoped service for queueing and consuming stateless, multi-node one-time flash messages
/// across HTTP redirects (Rule 9).
/// </summary>
public interface IKernFlash
{
    void Add(string level, string text);

    void Success(string text);

    void Info(string text);

    void Warning(string text);

    void Error(string text);

    IReadOnlyList<KernFlashMessage> Peek();

    IReadOnlyList<KernFlashMessage> Consume();
}

/// <summary>
/// Stateless, multi-node <see cref="IKernFlash"/> backed by a Data Protection–encrypted,
/// <c>HttpOnly</c>, <c>SameSite=Lax</c> cookie (<c>__Kern.Flash</c>) so messages survive redirects
/// across any web node without sticky sessions or database round-trips (Rules 9, 11 &amp; 14).
/// </summary>
public sealed class CookieKernFlash : IKernFlash
{
    internal const string DataProtectionPurpose = "Kern.UI.Flash.v1";

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IDataProtector _protector;
    private readonly KernFlashOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly bool _isDevelopment;

    private readonly List<KernFlashMessage> _outgoing = [];
    private IReadOnlyList<KernFlashMessage>? _incomingCache;
    private bool _consumed;

    public CookieKernFlash(
        IHttpContextAccessor httpContextAccessor,
        IDataProtectionProvider dataProtectionProvider,
        KernFlashOptions options,
        TimeProvider? timeProvider = null,
        IHostEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        ArgumentNullException.ThrowIfNull(options);

        _httpContextAccessor = httpContextAccessor;
        _protector = dataProtectionProvider.CreateProtector(DataProtectionPurpose);
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _isDevelopment = environment?.IsDevelopment() ?? false;
    }

    public void Add(string level, string text)
    {
        KernFlashMessage validated = KernFlashValidation.ValidateMessage(level, text, _options);

        if (_outgoing.Count >= _options.MaxMessages)
        {
            throw new InvalidOperationException(
                $"Cannot queue more than {_options.MaxMessages} flash messages per request.");
        }

        _outgoing.Add(validated);
        WriteOutgoingCookie();
    }

    public void Success(string text) => Add(KernFlashLevel.Success, text);

    public void Info(string text) => Add(KernFlashLevel.Info, text);

    public void Warning(string text) => Add(KernFlashLevel.Warning, text);

    public void Error(string text) => Add(KernFlashLevel.Error, text);

    public IReadOnlyList<KernFlashMessage> Peek()
    {
        if (_consumed)
        {
            return [];
        }

        return ReadIncomingCookie(deleteIfInvalid: true);
    }

    public IReadOnlyList<KernFlashMessage> Consume()
    {
        if (_consumed)
        {
            return [];
        }

        IReadOnlyList<KernFlashMessage> messages = ReadIncomingCookie(deleteIfInvalid: true);
        _consumed = true;

        if (_outgoing.Count == 0 && messages.Count > 0)
        {
            DeleteCookie();
        }

        return messages;
    }

    private IReadOnlyList<KernFlashMessage> ReadIncomingCookie(bool deleteIfInvalid)
    {
        if (_incomingCache is not null)
        {
            return _incomingCache;
        }

        HttpContext? context = _httpContextAccessor.HttpContext;
        if (context is null ||
            !context.Request.Cookies.TryGetValue(_options.CookieName, out string? rawCookie) ||
            string.IsNullOrWhiteSpace(rawCookie))
        {
            _incomingCache = [];
            return _incomingCache;
        }

        if (Encoding.UTF8.GetByteCount(rawCookie) > _options.MaxCookieBytes * 2)
        {
            if (deleteIfInvalid)
            {
                DeleteCookie();
            }

            _incomingCache = [];
            return _incomingCache;
        }

        try
        {
            string unprotected = _protector.Unprotect(rawCookie);
            FlashCookiePayload? payload = JsonSerializer.Deserialize<FlashCookiePayload>(unprotected, _jsonOptions);
            long nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();

            if (payload is null || payload.Exp < nowUnix || payload.M is null || payload.M.Count == 0)
            {
                if (deleteIfInvalid)
                {
                    DeleteCookie();
                }

                _incomingCache = [];
                return _incomingCache;
            }

            List<KernFlashMessage> validated = new(Math.Min(payload.M.Count, _options.MaxMessages));
            foreach (FlashCookieEntry entry in payload.M)
            {
                if (validated.Count >= _options.MaxMessages)
                {
                    break;
                }

                if (entry is null || !KernFlashLevel.IsValid(entry.L) || string.IsNullOrWhiteSpace(entry.T))
                {
                    continue;
                }

                string trimmed = entry.T.Trim();
                if (trimmed.Length > _options.MaxMessageLength || trimmed.Any(char.IsControl))
                {
                    continue;
                }

                validated.Add(new KernFlashMessage(entry.L, trimmed));
            }

            _incomingCache = validated;
            return _incomingCache;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            if (deleteIfInvalid)
            {
                DeleteCookie();
            }

            _incomingCache = [];
            return _incomingCache;
        }
    }

    private void WriteOutgoingCookie()
    {
        HttpContext? context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return;
        }

        long expUnix = (_timeProvider.GetUtcNow() + _options.CookieLifetime).ToUnixTimeSeconds();
        FlashCookiePayload payload = new(
            expUnix,
            [.. _outgoing.Select(static m => new FlashCookieEntry(m.Level, m.Text))]);

        string json = JsonSerializer.Serialize(payload, _jsonOptions);
        string protectedValue = _protector.Protect(json);

        if (Encoding.UTF8.GetByteCount(protectedValue) > _options.MaxCookieBytes)
        {
            _outgoing.RemoveAt(_outgoing.Count - 1);
            throw new InvalidOperationException(
                $"Serialized flash cookie exceeds maximum size of {_options.MaxCookieBytes} bytes.");
        }

        RemoveOutgoingCookieHeader(context);
        context.Response.Cookies.Append(_options.CookieName, protectedValue, BuildCookieOptions(context));
    }

    private void DeleteCookie()
    {
        HttpContext? context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return;
        }

        RemoveOutgoingCookieHeader(context);
        context.Response.Cookies.Delete(_options.CookieName, BuildCookieOptions(context));
    }

    private void RemoveOutgoingCookieHeader(HttpContext context)
    {
        Microsoft.Extensions.Primitives.StringValues existing = context.Response.Headers.SetCookie;
        if (existing.Count == 0)
        {
            return;
        }

        string prefix = $"{_options.CookieName}=";
        List<string> kept = new(existing.Count);
        bool removed = false;
        foreach (string? value in existing)
        {
            if (value is not null && value.StartsWith(prefix, StringComparison.Ordinal))
            {
                removed = true;
                continue;
            }

            if (value is not null)
            {
                kept.Add(value);
            }
        }

        if (removed)
        {
            context.Response.Headers.SetCookie = new Microsoft.Extensions.Primitives.StringValues([.. kept]);
        }
    }

    private CookieOptions BuildCookieOptions(HttpContext context) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = !_isDevelopment && context.Request.IsHttps,
        Path = "/",
        IsEssential = true,
        MaxAge = _options.CookieLifetime,
    };

    private sealed record FlashCookiePayload(long Exp, List<FlashCookieEntry> M);

    private sealed record FlashCookieEntry(string L, string T);
}
