using Kern.Storage.Uploads;

namespace Kern.Tests;

public sealed class UploadValidationBenchmarkTests
{
    private static readonly byte[] _pngSample = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static readonly byte[] _pdfSample = "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\n"u8.ToArray();

    [Fact]
    public async Task UploadValidationAndMagicBytes_Benchmark()
    {
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();
        KernUploadPolicy policy = new();

        HotPathBenchmarkMetrics.BenchmarkResult fileNameResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Upload ValidateFileName + Extension",
            warmup,
            iterations,
            _ =>
            {
                (string safeName, string ext) = KernUploadBinder.ValidateFileName("quarterly-report-2026.pdf", policy);
                Assert.Equal("quarterly-report-2026.pdf", safeName);
                Assert.Equal(".pdf", ext);
                return ValueTask.CompletedTask;
            });

        HotPathBenchmarkMetrics.BenchmarkResult pngMagicResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Upload MagicBytes [image/png]",
            warmup,
            iterations,
            _ =>
            {
                Assert.True(UploadMagicBytes.TryValidate(_pngSample, "image/png", out string? _));
                return ValueTask.CompletedTask;
            });

        HotPathBenchmarkMetrics.BenchmarkResult pdfMagicResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Upload MagicBytes [application/pdf]",
            warmup,
            iterations,
            _ =>
            {
                Assert.True(UploadMagicBytes.TryValidate(_pdfSample, "application/pdf", out string? _));
                return ValueTask.CompletedTask;
            });

        HotPathBenchmarkMetrics.WriteResult(fileNameResult);
        HotPathBenchmarkMetrics.WriteResult(pngMagicResult);
        HotPathBenchmarkMetrics.WriteResult(pdfMagicResult);
    }
}
