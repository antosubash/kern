using System.Diagnostics;
using Kern.Auth;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AuthTotpBenchmarkTests
{
    [Fact]
    public void TotpAndRecoveryVerification_MeetsLatencyBudget()
    {
        const int warmup = 200;
        const int iterations = 5_000;

        byte[] secret = TotpCrypto.GenerateSecret();
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        string code = TotpCrypto.ComputeCode(secret, TotpCrypto.GetTimeStep(timeProvider.GetUtcNow()));
        string recovery = TotpCrypto.GenerateRecoveryCodes(1)[0];
        string expectedHash = TotpCrypto.HashNormalizedRecoveryCode(recovery);

        for (int i = 0; i < warmup; i++)
        {
            _ = TotpCrypto.TryFindMatchingTimeStep(secret, code, timeProvider.GetUtcNow(), 1, out _);
            _ = TotpCrypto.TryHashRecoveryCode(recovery, out _);
        }

        Stopwatch totpSw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            Assert.True(TotpCrypto.TryFindMatchingTimeStep(secret, code, timeProvider.GetUtcNow(), 1, out _));
        }

        totpSw.Stop();

        Stopwatch recoverySw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            Assert.True(TotpCrypto.TryHashRecoveryCode(recovery, out string hash));
            Assert.Equal(expectedHash, hash);
        }

        recoverySw.Stop();

        double totpUs = (totpSw.Elapsed.TotalMilliseconds * 1000.0) / iterations;
        double recoveryUs = (recoverySw.Elapsed.TotalMilliseconds * 1000.0) / iterations;

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"TOTP verify (±1 window, 3x HMAC-SHA1): {totpUs:F2} us/op | Recovery code normalize+SHA-256: {recoveryUs:F2} us/op");

        Assert.True(totpUs < 250.0, $"Expected TOTP verify < 250 us/op, got {totpUs:F2} us/op.");
        Assert.True(recoveryUs < 100.0, $"Expected recovery code hash < 100 us/op, got {recoveryUs:F2} us/op.");
    }
}
