using System.Text.Json.Serialization;

namespace Kern.Verify.Specs;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class VerifySpecDocument
{
    public string Feature { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public IReadOnlyList<VerifySpecStep> Steps { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class VerifySpecStep
{
    public string Type { get; init; } = string.Empty;

    public string? Method { get; init; }

    public string? Path { get; init; }

    public string? Persona { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public string? Body { get; init; }

    public string? ContentType { get; init; }

    public int? ExpectStatus { get; init; }

    public string? ExpectContentType { get; init; }

    public IReadOnlyDictionary<string, string>? ExpectHeaders { get; init; }

    public string? ExpectBodyContains { get; init; }

    public IReadOnlyDictionary<string, string>? ExpectJsonEquals { get; init; }

    public string? ExpectInertiaComponent { get; init; }

    public string? Command { get; init; }

    public IReadOnlyList<string>? Args { get; init; }

    public int? ExpectExitCode { get; init; }

    public string? ExpectOutputContains { get; init; }
}

public sealed record LoadedVerifySpec(string SourcePath, VerifySpecDocument Document);
