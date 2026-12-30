using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kern.Core.UI;

/// <summary>
/// Builds standardized HTTP <c>409 Conflict</c> ProblemDetails responses for optimistic-concurrency
/// and state-conflict UX across Kern applications and packages (Rule 16).
/// </summary>
public static class KernConflictProblem
{
    public static ProblemHttpResult Create(
        string detail,
        string title = "Conflict",
        string? instance = null,
        string? resource = null,
        long? expectedVersion = null,
        long? actualVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        Dictionary<string, object?> extensions = new(StringComparer.Ordinal)
        {
            ["code"] = KernUiConventions.ConflictErrorCode,
            ["retryable"] = true,
        };

        if (!string.IsNullOrWhiteSpace(resource))
        {
            extensions["resource"] = resource;
        }

        if (expectedVersion.HasValue)
        {
            extensions["expectedVersion"] = expectedVersion.Value;
        }

        if (actualVersion.HasValue)
        {
            extensions["actualVersion"] = actualVersion.Value;
        }

        return TypedResults.Problem(
            detail: detail,
            instance: instance,
            statusCode: KernUiConventions.ConflictStatusCode,
            title: title,
            type: KernUiConventions.ConflictErrorType,
            extensions: extensions);
    }
}
