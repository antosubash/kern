using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Data.Testing;
using Kern.Realtime;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AuthPasskeyVerificationTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _rpId = "example.com";
    private const string _origin = "https://example.com";
    private static readonly string[] _transports = ["internal"];

    [Fact]
    public async Task PasskeyManager_FullRegistrationAssertionReplayOriginSignCountSignatureAndRule15()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string admin = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        await using KernPostgresTestDatabase db = await KernPostgresTestDatabase.CreateAsync(admin, cancellationToken: ct);

        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        RecordingRevoker revoker = new();

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<IKernRealtimeRevoker>(revoker);
        services.AddLogging();
        services.AddKernAuth(auth =>
        {
            auth.PostgresConnectionString = db.ConnectionString;
            auth.PasskeyServerDomain = _rpId;
        });
        services.AddSingleton<IPasskeyStore>(new PostgresPasskeyStore(db.ConnectionString, timeProvider, useClientClock: true));
        services.AddSingleton<IPasskeyChallengeStore>(new PostgresPasskeyChallengeStore(db.ConnectionString, timeProvider, useClientClock: true));
        services.AddSingleton<IAuthSessionStore>(new PostgresAuthSessionStore(db.ConnectionString, timeProvider, useClientClock: true));

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernPasskeyManager passkeys = sp.GetRequiredService<IKernPasskeyManager>();
        IAuthSessionStore sessionStore = sp.GetRequiredService<IAuthSessionStore>();
        await sessionStore.EnsureSchemaAsync(ct);

        Guid currentSession = Guid.CreateVersion7();
        Guid otherSession = Guid.CreateVersion7();
        await sessionStore.CreateAsync(currentSession, "hash-cur", "alice", [1, 2], timeProvider.GetUtcNow().AddHours(1), ct);
        await sessionStore.CreateAsync(otherSession, "hash-oth", "alice", [1, 2], timeProvider.GetUtcNow().AddHours(1), ct);

        DefaultHttpContext httpContext = CreateHttpContext(_rpId, _origin);

        // 1. Begin registration and build real ES256 WebAuthn attestation response.
        PasskeyOptionsResult regOptions = await passkeys.BeginRegistrationAsync(
            httpContext,
            "alice",
            "alice@example.com",
            "Alice",
            ct);

        using ECDsa keyPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] credentialId = RandomNumberGenerator.GetBytes(32);
        string regChallenge = ReadChallenge(regOptions.OptionsJson);

        // Rule 14: challenge handle and actual WebAuthn challenge payload must be redacted in ToString().
        Assert.DoesNotContain(regOptions.ChallengeHandle, regOptions.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(regChallenge, regOptions.ToString(), StringComparison.Ordinal);

        string regCredentialJson = BuildAttestationJson(keyPair, credentialId, _rpId, _origin, regChallenge, signCount: 0);

        // 2. Wrong origin must fail.
        PasskeyOptionsResult wrongOriginOpts = await passkeys.BeginRegistrationAsync(httpContext, "alice", "alice@example.com", "Alice", ct);
        string wrongOriginJson = BuildAttestationJson(keyPair, credentialId, _rpId, "https://evil.example", ReadChallenge(wrongOriginOpts.OptionsJson), signCount: 0);
        PasskeyRegistrationOutcome wrongOriginOutcome = await passkeys.CompleteRegistrationAsync(
            httpContext, "alice", wrongOriginOpts.ChallengeHandle, wrongOriginJson, "Key", currentSession, ct);
        Assert.False(wrongOriginOutcome.Succeeded);

        // 3. Valid registration succeeds and revokes OTHER sessions (Rule 15).
        PasskeyRegistrationOutcome regOk = await passkeys.CompleteRegistrationAsync(
            httpContext, "alice", regOptions.ChallengeHandle, regCredentialJson, "Security Key", currentSession, ct);
        Assert.True(regOk.Succeeded);
        Assert.NotNull(regOk.Passkey);
        Assert.Equal("Security Key", regOk.Passkey.Name);
        Assert.NotNull(await sessionStore.GetActiveByKeyHashAsync("hash-cur", ct));
        Assert.Null(await sessionStore.GetActiveByKeyHashAsync("hash-oth", ct));
        Assert.Contains(otherSession.ToString("D"), revoker.RevokedSessions);

        // 4. Replaying the same registration challenge handle fails.
        PasskeyRegistrationOutcome regReplay = await passkeys.CompleteRegistrationAsync(
            httpContext, "alice", regOptions.ChallengeHandle, regCredentialJson, "Replay", currentSession, ct);
        Assert.False(regReplay.Succeeded);

        // 5. Valid assertion increments signCount from 0 -> 2.
        PasskeyOptionsResult assertOpts1 = await passkeys.BeginAssertionAsync(httpContext, "alice", ct);
        string assertJson1 = BuildAssertionJson(keyPair, credentialId, _rpId, _origin, ReadChallenge(assertOpts1.OptionsJson), signCount: 2);
        PasskeyAssertionOutcome assertOk1 = await passkeys.CompleteAssertionAsync(
            httpContext, assertOpts1.ChallengeHandle, assertJson1, "alice", ct);
        Assert.True(assertOk1.Succeeded);
        Assert.Equal("alice", assertOk1.UserId);

        // 6. Replaying assertion challenge handle fails.
        PasskeyAssertionOutcome assertReplay = await passkeys.CompleteAssertionAsync(
            httpContext, assertOpts1.ChallengeHandle, assertJson1, "alice", ct);
        Assert.False(assertReplay.Succeeded);

        // 7. SignCount regression / clone detection (2 -> 1 and 2 -> 2 both rejected).
        PasskeyOptionsResult assertOptsStale = await passkeys.BeginAssertionAsync(httpContext, "alice", ct);
        string assertJsonStale = BuildAssertionJson(keyPair, credentialId, _rpId, _origin, ReadChallenge(assertOptsStale.OptionsJson), signCount: 1);
        Assert.False((await passkeys.CompleteAssertionAsync(httpContext, assertOptsStale.ChallengeHandle, assertJsonStale, "alice", ct)).Succeeded);

        PasskeyOptionsResult assertOptsEqual = await passkeys.BeginAssertionAsync(httpContext, "alice", ct);
        string assertJsonEqual = BuildAssertionJson(keyPair, credentialId, _rpId, _origin, ReadChallenge(assertOptsEqual.OptionsJson), signCount: 2);
        Assert.False((await passkeys.CompleteAssertionAsync(httpContext, assertOptsEqual.ChallengeHandle, assertJsonEqual, "alice", ct)).Succeeded);

        // 8. Invalid signature (signed by wrong key) fails.
        using ECDsa attackerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        PasskeyOptionsResult assertOptsBadSig = await passkeys.BeginAssertionAsync(httpContext, "alice", ct);
        string assertJsonBadSig = BuildAssertionJson(attackerKey, credentialId, _rpId, _origin, ReadChallenge(assertOptsBadSig.OptionsJson), signCount: 5);
        Assert.False((await passkeys.CompleteAssertionAsync(httpContext, assertOptsBadSig.ChallengeHandle, assertJsonBadSig, "alice", ct)).Succeeded);

        // 9. Wrong origin assertion fails.
        PasskeyOptionsResult assertOptsBadOrigin = await passkeys.BeginAssertionAsync(httpContext, "alice", ct);
        string assertJsonBadOrigin = BuildAssertionJson(keyPair, credentialId, _rpId, "https://phishing.example", ReadChallenge(assertOptsBadOrigin.OptionsJson), signCount: 5);
        Assert.False((await passkeys.CompleteAssertionAsync(httpContext, assertOptsBadOrigin.ChallengeHandle, assertJsonBadOrigin, "alice", ct)).Succeeded);

        // 10. Higher signCount succeeds (2 -> 5).
        PasskeyOptionsResult assertOpts2 = await passkeys.BeginAssertionAsync(httpContext, "alice", ct);
        string assertJson2 = BuildAssertionJson(keyPair, credentialId, _rpId, _origin, ReadChallenge(assertOpts2.OptionsJson), signCount: 5);
        Assert.True((await passkeys.CompleteAssertionAsync(httpContext, assertOpts2.ChallengeHandle, assertJson2, "alice", ct)).Succeeded);

        // 11. Removing passkey revokes all OTHER sessions (Rule 15).
        Guid thirdSession = Guid.CreateVersion7();
        await sessionStore.CreateAsync(thirdSession, "hash-3", "alice", [1, 2], timeProvider.GetUtcNow().AddHours(1), ct);
        Assert.True(await passkeys.RemoveAsync("alice", credentialId, currentSession, ct));
        Assert.NotNull(await sessionStore.GetActiveByKeyHashAsync("hash-cur", ct));
        Assert.Null(await sessionStore.GetActiveByKeyHashAsync("hash-3", ct));
        Assert.Contains(thirdSession.ToString("D"), revoker.RevokedSessions);
    }

    private static DefaultHttpContext CreateHttpContext(string host, string origin)
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString(host);
        ctx.Request.Headers.Origin = origin;
        return ctx;
    }

    private static string ReadChallenge(string optionsJson)
    {
        using JsonDocument doc = JsonDocument.Parse(optionsJson);
        return doc.RootElement.GetProperty("challenge").GetString()!;
    }

    private static string BuildAttestationJson(
        ECDsa keyPair,
        byte[] credentialId,
        string rpId,
        string origin,
        string challenge,
        uint signCount)
    {
        byte[] clientDataBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = "webauthn.create",
            challenge,
            origin,
            crossOrigin = false,
        }));

        byte[] coseKey = EncodeCoseEc2PublicKey(keyPair.ExportParameters(includePrivateParameters: false));
        byte[] authData = BuildAuthenticatorData(rpId, flags: 0x45, signCount, credentialId, coseKey);
        byte[] attestationObject = EncodeNoneAttestationObject(authData);
        string id = Base64Url.EncodeToString(credentialId);

        return JsonSerializer.Serialize(new
        {
            id,
            rawId = id,
            type = "public-key",
            response = new
            {
                clientDataJSON = Base64Url.EncodeToString(clientDataBytes),
                attestationObject = Base64Url.EncodeToString(attestationObject),
                transports = _transports,
            },
            clientExtensionResults = new { },
        });
    }

    private static string BuildAssertionJson(
        ECDsa keyPair,
        byte[] credentialId,
        string rpId,
        string origin,
        string challenge,
        uint signCount)
    {
        byte[] clientDataBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = "webauthn.get",
            challenge,
            origin,
            crossOrigin = false,
        }));

        byte[] authData = BuildAuthenticatorData(rpId, flags: 0x05, signCount, credentialId: null, coseKey: null);
        byte[] clientDataHash = SHA256.HashData(clientDataBytes);
        byte[] signedData = new byte[authData.Length + clientDataHash.Length];
        Buffer.BlockCopy(authData, 0, signedData, 0, authData.Length);
        Buffer.BlockCopy(clientDataHash, 0, signedData, authData.Length, clientDataHash.Length);

        byte[] signature = keyPair.SignData(signedData, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        string id = Base64Url.EncodeToString(credentialId);

        return JsonSerializer.Serialize(new
        {
            id,
            rawId = id,
            type = "public-key",
            response = new
            {
                clientDataJSON = Base64Url.EncodeToString(clientDataBytes),
                authenticatorData = Base64Url.EncodeToString(authData),
                signature = Base64Url.EncodeToString(signature),
            },
            clientExtensionResults = new { },
        });
    }

    private static byte[] BuildAuthenticatorData(
        string rpId,
        byte flags,
        uint signCount,
        byte[]? credentialId,
        byte[]? coseKey)
    {
        byte[] rpIdHash = SHA256.HashData(Encoding.UTF8.GetBytes(rpId));
        using MemoryStream stream = new();
        stream.Write(rpIdHash);
        stream.WriteByte(flags);
        Span<byte> countBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(countBytes, signCount);
        stream.Write(countBytes);

        if (credentialId is not null && coseKey is not null)
        {
            stream.Write(new byte[16]); // AAGUID
            Span<byte> idLen = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(idLen, (ushort)credentialId.Length);
            stream.Write(idLen);
            stream.Write(credentialId);
            stream.Write(coseKey);
        }

        return stream.ToArray();
    }

    private static byte[] EncodeCoseEc2PublicKey(ECParameters parameters)
    {
        using MemoryStream ms = new();
        ms.WriteByte(0xA5); // map(5)
        WriteCborInt(ms, 1); WriteCborInt(ms, 2);     // kty: EC2
        WriteCborInt(ms, 3); WriteCborInt(ms, -7);    // alg: ES256
        WriteCborInt(ms, -1); WriteCborInt(ms, 1);    // crv: P-256
        WriteCborInt(ms, -2); WriteCborBytes(ms, parameters.Q.X!);
        WriteCborInt(ms, -3); WriteCborBytes(ms, parameters.Q.Y!);
        return ms.ToArray();
    }

    private static byte[] EncodeNoneAttestationObject(byte[] authData)
    {
        using MemoryStream ms = new();
        ms.WriteByte(0xA3); // map(3)
        WriteCborText(ms, "fmt"); WriteCborText(ms, "none");
        WriteCborText(ms, "attStmt"); ms.WriteByte(0xA0); // map(0)
        WriteCborText(ms, "authData"); WriteCborBytes(ms, authData);
        return ms.ToArray();
    }

    private static void WriteCborInt(Stream s, int value)
    {
        if (value >= 0)
        {
            WriteCborHeader(s, major: 0, (ulong)value);
        }
        else
        {
            WriteCborHeader(s, major: 1, (ulong)(-1 - value));
        }
    }

    private static void WriteCborBytes(Stream s, byte[] data)
    {
        WriteCborHeader(s, major: 2, (ulong)data.Length);
        s.Write(data);
    }

    private static void WriteCborText(Stream s, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        WriteCborHeader(s, major: 3, (ulong)utf8.Length);
        s.Write(utf8);
    }

    private static void WriteCborHeader(Stream s, byte major, ulong value)
    {
        byte prefix = (byte)(major << 5);
        if (value < 24)
        {
            s.WriteByte((byte)(prefix | value));
        }
        else if (value <= byte.MaxValue)
        {
            s.WriteByte((byte)(prefix | 24));
            s.WriteByte((byte)value);
        }
        else
        {
            s.WriteByte((byte)(prefix | 25));
            Span<byte> len = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)value);
            s.Write(len);
        }
    }

    private sealed class RecordingRevoker : IKernRealtimeRevoker
    {
        public List<string> RevokedSessions { get; } = [];
        public Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            RevokedSessions.Add(sessionId);
            return Task.CompletedTask;
        }
        public Task RevokeUserAsync(string userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
