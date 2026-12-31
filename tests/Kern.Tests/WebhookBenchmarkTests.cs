using System.Diagnostics;
using System.Globalization;
using System.Text;
using Kern.Core.Webhooks;

namespace Kern.Tests;

public sealed class WebhookBenchmarkTests
{
    private const int _warmupIterations = 1_000;
    private const int _measuredIterations = 20_000;

    [Fact]
    public void HmacSigningAndVerification_ThroughputIsMeasured()
    {
        const string secret = "whsec_benchmark_signing_key_for_kern_webhooks";
        const long timestamp = 1_798_678_800;
        byte[] payload = Encoding.UTF8.GetBytes("""{"eventType":"task.completed","taskId":42,"title":"Ship webhooks","completed":true}""");
        string[] secrets = [secret];

        string sigHex = WebhookSignature.ComputeSignatureHex(secret, timestamp, payload);
        string header = WebhookSignature.FormatTimestampedHeader(timestamp, sigHex);
        string[] candidateSigs = [sigHex];

        for (int i = 0; i < _warmupIterations; i++)
        {
            _ = WebhookSignature.ComputeSignatureHex(secret, timestamp, payload);
            _ = WebhookSignature.VerifyAny(secrets, timestamp, payload, candidateSigs, out _);
        }

        Stopwatch signWatch = Stopwatch.StartNew();
        for (int i = 0; i < _measuredIterations; i++)
        {
            _ = WebhookSignature.ComputeSignatureHex(secret, timestamp, payload);
        }

        signWatch.Stop();

        Stopwatch verifyWatch = Stopwatch.StartNew();
        bool lastResult = false;
        for (int i = 0; i < _measuredIterations; i++)
        {
            _ = WebhookSignature.TryParseTimestampedHeader(header, out long parsedTs, out IReadOnlyList<string> parsedSigs, out _);
            lastResult = WebhookSignature.VerifyAny(secrets, parsedTs, payload, parsedSigs, out _);
        }

        verifyWatch.Stop();
        Assert.True(lastResult);

        double signOps = _measuredIterations / Math.Max(signWatch.Elapsed.TotalSeconds, double.Epsilon);
        double verifyOps = _measuredIterations / Math.Max(verifyWatch.Elapsed.TotalSeconds, double.Epsilon);
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Webhook HMAC-SHA256 sign: {_measuredIterations} ops in {signWatch.Elapsed.TotalMilliseconds:F2} ms ({signOps:F0} ops/s)"));
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Webhook HMAC-SHA256 parse+verify: {_measuredIterations} ops in {verifyWatch.Elapsed.TotalMilliseconds:F2} ms ({verifyOps:F0} ops/s)"));
    }
}
