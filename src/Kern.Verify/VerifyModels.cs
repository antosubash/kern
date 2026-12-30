using System.Text.Json.Serialization;

namespace Kern.Verify;

[JsonConverter(typeof(JsonStringEnumConverter<VerifyCategory>))]
public enum VerifyCategory
{
    Framework,
    AuthMatrix,
    Feature,
    Http,
    Browser,
    Spec,
}

[JsonConverter(typeof(JsonStringEnumConverter<VerifyStatus>))]
public enum VerifyStatus
{
    Passed,
    Failed,
    Skipped,
}

public sealed record VerifyEvidenceItem(string Key, string Value);

public sealed record VerifyAuthMatrixCellResult(
    string Method,
    string Pattern,
    string RequestPath,
    string Persona,
    string Expected,
    int? ActualStatus,
    bool Passed,
    string Reason);

public sealed record VerifyOutcome(
    VerifyStatus Status,
    string Message,
    IReadOnlyList<VerifyEvidenceItem> Evidence,
    IReadOnlyList<VerifyAuthMatrixCellResult>? MatrixCells = null)
{
    public static VerifyOutcome Pass(
        string message,
        IReadOnlyList<VerifyEvidenceItem>? evidence = null,
        IReadOnlyList<VerifyAuthMatrixCellResult>? matrixCells = null) =>
        new(
            VerifyStatus.Passed,
            VerifySecretRedactor.RedactText(message),
            RedactEvidence(evidence),
            matrixCells);

    public static VerifyOutcome Fail(
        string message,
        IReadOnlyList<VerifyEvidenceItem>? evidence = null,
        IReadOnlyList<VerifyAuthMatrixCellResult>? matrixCells = null) =>
        new(
            VerifyStatus.Failed,
            VerifySecretRedactor.RedactText(message),
            RedactEvidence(evidence),
            matrixCells);

    public static VerifyOutcome Skip(
        string message,
        IReadOnlyList<VerifyEvidenceItem>? evidence = null) =>
        new(
            VerifyStatus.Skipped,
            VerifySecretRedactor.RedactText(message),
            RedactEvidence(evidence));

    private static IReadOnlyList<VerifyEvidenceItem> RedactEvidence(IReadOnlyList<VerifyEvidenceItem>? evidence)
    {
        if (evidence is null || evidence.Count == 0)
        {
            return [];
        }

        return [.. evidence.Select(static item => new VerifyEvidenceItem(
            item.Key,
            VerifySecretRedactor.RedactValue(item.Key, item.Value)))];
    }
}

public sealed record VerifyCheckReport(
    string Feature,
    string Name,
    string Description,
    VerifyCategory Category,
    VerifyStatus Status,
    double DurationMs,
    string Message,
    IReadOnlyList<VerifyEvidenceItem> Evidence,
    IReadOnlyList<VerifyAuthMatrixCellResult>? MatrixCells = null);

public sealed record VerifySummary(
    int Total,
    int Passed,
    int Failed,
    int Skipped,
    double DurationMs);

public sealed record VerifyReport(
    int SchemaVersion,
    bool Passed,
    DateTimeOffset TimestampUtc,
    string Target,
    VerifySummary Summary,
    IReadOnlyList<VerifyCheckReport> Checks);

public sealed record VerifyRunOptions
{
    public IReadOnlyList<string> Features { get; init; } = [];

    public VerifyCategory? Category { get; init; }

    public Uri? BaseUrl { get; init; }

    public bool SkipBrowser { get; init; }

    public bool RequireBrowser { get; init; }
}
