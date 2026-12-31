namespace Kern.Notes.Models;

// Property names are emitted as snake_case by the app-wide JsonNamingPolicy.SnakeCaseLower in AppOptions.
public sealed record UserResponse(long Id, string Name, string Email);

public sealed record NoteResponse(
    long Id,
    string Title,
    string Body,
    string Visibility,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AuthorResponse(long Id, string Name);

public sealed record PublicNoteResponse(
    long Id,
    string Title,
    string Body,
    AuthorResponse Author,
    DateTimeOffset CreatedAt);

public sealed record PageResponse<T>(IReadOnlyList<T> Data, int Page, int PerPage, bool HasMore);

public sealed record TokenResponse(string Token);

public sealed record HealthResponse(string Status);
