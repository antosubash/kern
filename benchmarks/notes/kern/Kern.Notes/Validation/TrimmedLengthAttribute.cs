using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace Kern.Notes.Validation;

/// <summary>
/// Validates the length of a string after trimming surrounding whitespace, so "   " counts as empty
/// and padding cannot push an otherwise valid value over the limit.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class TrimmedLengthAttribute : ValidationAttribute
{
    public TrimmedLengthAttribute(int minimumLength, int maximumLength)
    {
        MinimumLength = minimumLength;
        MaximumLength = maximumLength;
        ErrorMessage = "The {0} field must be between {1} and {2} characters.";
    }

    public int MinimumLength { get; }

    public int MaximumLength { get; }

    public override bool IsValid(object? value)
    {
        if (value is null)
        {
            return true;
        }

        if (value is not string text)
        {
            return false;
        }

        int length = text.AsSpan().Trim().Length;
        return length >= MinimumLength && length <= MaximumLength;
    }

    public override string FormatErrorMessage(string name) =>
        string.Format(CultureInfo.InvariantCulture, ErrorMessageString, name, MinimumLength, MaximumLength);
}
