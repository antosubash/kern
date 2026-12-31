using System.ComponentModel.DataAnnotations;
using Kern.Core;
using Kern.Notes.Data;
using Kern.Notes.Validation;

namespace Kern.Notes.Models;

// Unknown JSON fields are refused globally by Kern (JsonUnmappedMemberHandling.Disallow); validation
// runs through ASP.NET Core AddValidation() and returns 400 ValidationProblemDetails keyed by field name.
public sealed class RegisterRequest
{
    [Required]
    [TrimmedLength(1, 100)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [StringLength(254)]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = true)]
    [StringLength(128, MinimumLength = 8)]
    public string Password { get; set; } = string.Empty;
}

public sealed class LoginRequest
{
    [Required]
    public string Email { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;
}

public sealed class CreateTokenRequest
{
    [Required]
    [TrimmedLength(1, 100)]
    public string Name { get; set; } = string.Empty;
}

public sealed class CreateNoteRequest
{
    [Required]
    [TrimmedLength(1, 200)]
    public string Title { get; set; } = string.Empty;

    // Optional, but an explicit null is refused rather than silently coerced to "".
    [Required(AllowEmptyStrings = true)]
    [StringLength(10_000)]
    public string Body { get; set; } = string.Empty;

    [Required]
    [AllowedValues(NoteVisibility.Public, NoteVisibility.Private)]
    public string Visibility { get; set; } = NoteVisibility.Private;
}

public sealed class PatchNoteRequest
{
    [Required]
    [TrimmedLength(1, 200)]
    public Sometimes<string> Title { get; set; }

    [Required(AllowEmptyStrings = true)]
    [StringLength(10_000)]
    public Sometimes<string> Body { get; set; }

    [Required]
    [AllowedValues(NoteVisibility.Public, NoteVisibility.Private)]
    public Sometimes<string> Visibility { get; set; }
}
