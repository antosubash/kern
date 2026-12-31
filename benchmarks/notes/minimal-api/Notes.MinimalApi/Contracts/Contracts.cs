using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Notes.MinimalApi.Contracts;

public sealed record UserResponse(long Id, string Name, string Email);

public sealed record NoteResponse(long Id, string Title, string Body, string Visibility, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record AuthorResponse(long Id, string Name);

public sealed record PublicNoteResponse(long Id, string Title, string Body, AuthorResponse Author, DateTime CreatedAt);

public sealed record PageResponse<T>(IReadOnlyList<T> Data, int Page, int PerPage, bool HasMore);

public sealed record TokenResponse(string Token);

public sealed record HealthResponse(string Status);

public sealed record RegisterRequest
{
    [Required, TrimmedLength(1, 100)]
    public string? Name { get; init; }

    [Required, EmailAddress, StringLength(254)]
    public string? Email { get; init; }

    [Required, StringLength(128, MinimumLength = 8)]
    public string? Password { get; init; }
}

public sealed record LoginRequest
{
    [Required]
    public string? Email { get; init; }

    [Required]
    public string? Password { get; init; }
}

public sealed record CreateTokenRequest
{
    [Required, TrimmedLength(1, 100)]
    public string? Name { get; init; }
}

public sealed record CreateNoteRequest
{
    [Required, TrimmedLength(1, NoteRules.TitleMax)]
    public string? Title { get; init; }

    [StringLength(NoteRules.BodyMax)]
    public string? Body { get; init; }

    [AllowedValues(NoteRules.Public, NoteRules.Private, null)]
    public string? Visibility { get; init; }
}

/// <summary>
/// PATCH body. <see cref="Optional{T}"/> tells "omitted" apart from an explicit <c>null</c>, while the strict
/// serializer still refuses unknown fields and wrong types.
/// </summary>
public sealed record PatchNoteRequest : IValidatableObject
{
    public Optional<string?> Title { get; init; }
    public Optional<string?> Body { get; init; }
    public Optional<string?> Visibility { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Title.HasValue && !NoteRules.IsValidTitle(Title.Value))
        {
            yield return new ValidationResult($"The title must be 1-{NoteRules.TitleMax} characters.", [nameof(Title)]);
        }

        if (Body.HasValue && (Body.Value is null || Body.Value.Length > NoteRules.BodyMax))
        {
            yield return new ValidationResult($"The body must be a string of at most {NoteRules.BodyMax} characters.", [nameof(Body)]);
        }

        if (Visibility.HasValue && Visibility.Value is not (NoteRules.Public or NoteRules.Private))
        {
            yield return new ValidationResult("The visibility must be 'public' or 'private'.", [nameof(Visibility)]);
        }
    }
}

public static class NoteRules
{
    public const int TitleMax = 200;
    public const int BodyMax = 10_000;
    public const string Public = "public";
    public const string Private = "private";

    public static bool IsValidTitle(string? title) => title?.Trim().Length is >= 1 and <= TitleMax;
}

/// <summary>String length measured after trimming, because surrounding whitespace is stripped before storage.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class TrimmedLengthAttribute(int minimum, int maximum) : ValidationAttribute(
    $"The field {{0}} must be between {minimum} and {maximum} characters.")
{
    public int Minimum { get; } = minimum;
    public int Maximum { get; } = maximum;

    public override bool IsValid(object? value) =>
        value is null || (value is string s && s.Trim().Length >= Minimum && s.Trim().Length <= Maximum);
}

[JsonConverter(typeof(OptionalJsonConverterFactory))]
public readonly record struct Optional<T>(T Value)
{
    public bool HasValue { get; } = true;
}

public sealed class OptionalJsonConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) =>
        typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(Optional<>);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(OptionalJsonConverter<>).MakeGenericType(typeToConvert.GetGenericArguments()[0]))!;

    private sealed class OptionalJsonConverter<T> : JsonConverter<Optional<T>>
    {
        public override bool HandleNull => true;

        public override Optional<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            new(JsonSerializer.Deserialize<T>(ref reader, options)!);

        public override void Write(Utf8JsonWriter writer, Optional<T> value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value.Value, options);
    }
}
