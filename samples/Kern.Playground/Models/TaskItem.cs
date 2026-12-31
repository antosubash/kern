using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Kern.Core;
using Kern.Inertia;

namespace Kern.Playground.Models;

[KernProps]
public sealed record TaskItem(
    int Id,
    string Title,
    string Notes,
    bool Done,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore] string? OwnerId = null);

public sealed class CreateTaskRequest
{
    [Required(ErrorMessage = "Title is required.")]
    [StringLength(120, MinimumLength = 2, ErrorMessage = "Title must be between 2 and 120 characters.")]
    public string Title { get; set; } = string.Empty;

    [StringLength(500, ErrorMessage = "Notes cannot exceed 500 characters.")]
    public string? Notes { get; set; }
}

public sealed class PatchTaskRequest
{
    [Required(ErrorMessage = "Title is required.")]
    [StringLength(120, MinimumLength = 2, ErrorMessage = "Title must be between 2 and 120 characters.")]
    public Sometimes<string> Title { get; set; }

    [StringLength(500, ErrorMessage = "Notes cannot exceed 500 characters.")]
    public Sometimes<string?> Notes { get; set; }

    public Sometimes<bool> Done { get; set; }
}
