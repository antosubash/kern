using System.Text;

namespace Kern.Core.Exports;

/// <summary>
/// Compile-time allowlisted column descriptor for CSV exports.
/// Avoids reflection over entity properties so sensitive fields cannot leak accidentally (Rule 14).
/// </summary>
public sealed class KernExportColumn<T>
{
    public KernExportColumn(string header, Func<T, string?> selector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        ArgumentNullException.ThrowIfNull(selector);

        Header = header;
        Selector = selector;
    }

    public string Header { get; }

    public Func<T, string?> Selector { get; }
}

/// <summary>
/// Configuration options for streaming CSV exports.
/// </summary>
public sealed class KernCsvExportOptions
{
    /// <summary>
    /// When <c>true</c> (default), emits a header row using <see cref="KernExportColumn{T}.Header"/>.
    /// </summary>
    public bool IncludeHeader { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, prepends a UTF-8 BOM for Microsoft Excel compatibility. Defaults to <c>false</c>.
    /// </summary>
    public bool IncludeUtf8Bom { get; set; }

    /// <summary>
    /// When <c>true</c> (default), neutralizes spreadsheet formula-injection prefixes
    /// (<c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, <c>\t</c>, <c>\r</c>) by prefixing a single quote.
    /// </summary>
    public bool NeutralizeFormulas { get; set; } = true;

    /// <summary>
    /// Number of rows buffered before flushing to the underlying output stream. Defaults to 256.
    /// </summary>
    public int FlushEveryRows { get; set; } = 256;
}

/// <summary>
/// RFC 4180 CSV cell formatting with default spreadsheet formula-injection neutralization and strict filename validation.
/// </summary>
public static class KernCsvFormatter
{
    public const int MaxFileNameLength = 180;

    public static string ValidateFileName(string fileName, string paramName = "fileName")
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > MaxFileNameLength)
        {
            throw new ArgumentException($"Export filename must be between 1 and {MaxFileNameLength} characters.", paramName);
        }

        string trimmed = fileName.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || c == '/' || c == '\\' || c == '"' || c == ';')
            {
                throw new ArgumentException("Export filename contains disallowed path or header characters.", paramName);
            }
        }

        return trimmed;
    }

    public static void AppendCell(StringBuilder sb, string? rawValue, bool neutralizeFormulas)
    {
        ArgumentNullException.ThrowIfNull(sb);

        if (string.IsNullOrEmpty(rawValue))
        {
            return;
        }

        bool needsFormulaPrefix = neutralizeFormulas && IsFormulaPrefix(rawValue[0]);
        bool needsQuotes = needsFormulaPrefix || NeedsQuoting(rawValue);

        if (!needsQuotes)
        {
            sb.Append(rawValue);
            return;
        }

        sb.Append('"');
        if (needsFormulaPrefix)
        {
            sb.Append('\'');
        }

        for (int i = 0; i < rawValue.Length; i++)
        {
            char c = rawValue[i];
            if (c == '"')
            {
                sb.Append("\"\"");
            }
            else
            {
                sb.Append(c);
            }
        }

        sb.Append('"');
    }

    public static void WriteCell(TextWriter writer, string? rawValue, bool neutralizeFormulas)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (string.IsNullOrEmpty(rawValue))
        {
            return;
        }

        bool needsFormulaPrefix = neutralizeFormulas && IsFormulaPrefix(rawValue[0]);
        bool needsQuotes = needsFormulaPrefix || NeedsQuoting(rawValue);

        if (!needsQuotes)
        {
            writer.Write(rawValue);
            return;
        }

        writer.Write('"');
        if (needsFormulaPrefix)
        {
            writer.Write('\'');
        }

        for (int i = 0; i < rawValue.Length; i++)
        {
            char c = rawValue[i];
            if (c == '"')
            {
                writer.Write("\"\"");
            }
            else
            {
                writer.Write(c);
            }
        }

        writer.Write('"');
    }

    private static bool IsFormulaPrefix(char firstChar) =>
        firstChar is '=' or '+' or '-' or '@' or '\t' or '\r';

    private static bool NeedsQuoting(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is ',' or '"' or '\r' or '\n')
            {
                return true;
            }
        }

        return false;
    }
}
