using System.Globalization;

namespace Kern.Core.Pagination;

/// <summary>
/// Canonical decoded payload stored inside an opaque, tamper-evident pagination cursor.
/// </summary>
public sealed record CursorPayload(
    int Version,
    string Sort,
    SortDirection Direction,
    bool IsBackward,
    string Value,
    string Id);

/// <summary>
/// Encodes and decodes opaque, tamper-evident pagination cursors scoped to an explicit purpose string.
/// </summary>
public interface IKernCursorCodec
{
    string Encode(CursorPayload payload, string purpose);

    bool TryDecode(
        string cursor,
        string expectedPurpose,
        out CursorPayload? payload,
        out string? error);
}

/// <summary>
/// Shared invariant string conversion helpers for keyset cursor sort values and tie-breaker IDs.
/// </summary>
public static class KernCursorKeyConverter
{
    public static string Format<T>(T value)
    {
        return value switch
        {
            null => throw new InvalidOperationException("Cursor key values cannot be null."),
            int intValue => intValue.ToString(CultureInfo.InvariantCulture),
            long longValue => longValue.ToString(CultureInfo.InvariantCulture),
            short shortValue => shortValue.ToString(CultureInfo.InvariantCulture),
            byte byteValue => byteValue.ToString(CultureInfo.InvariantCulture),
            bool boolValue => boolValue ? "1" : "0",
            Guid guidValue => guidValue.ToString("D", CultureInfo.InvariantCulture),
            DateTimeOffset dtoValue => dtoValue.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            DateTime dtValue => DateTime.SpecifyKind(dtValue, dtValue.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dtValue.Kind)
                .ToUniversalTime()
                .ToString("O", CultureInfo.InvariantCulture),
            DateOnly dateOnly => dateOnly.ToString("O", CultureInfo.InvariantCulture),
            TimeOnly timeOnly => timeOnly.ToString("O", CultureInfo.InvariantCulture),
            decimal decimalValue => decimalValue.ToString("G29", CultureInfo.InvariantCulture),
            double doubleValue when double.IsFinite(doubleValue) => doubleValue.ToString("R", CultureInfo.InvariantCulture),
            string text => text,
            _ => throw new NotSupportedException($"Cursor key type '{typeof(T).Name}' is not supported."),
        };
    }

    public static bool TryParse<T>(string raw, out T value)
    {
        ArgumentNullException.ThrowIfNull(raw);

        Type targetType = typeof(T);
        if (targetType == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
        {
            value = (T)(object)intVal;
            return true;
        }

        if (targetType == typeof(long) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longVal))
        {
            value = (T)(object)longVal;
            return true;
        }

        if (targetType == typeof(short) && short.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out short shortVal))
        {
            value = (T)(object)shortVal;
            return true;
        }

        if (targetType == typeof(byte) && byte.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte byteVal))
        {
            value = (T)(object)byteVal;
            return true;
        }

        if (targetType == typeof(bool))
        {
            if (string.Equals(raw, "1", StringComparison.Ordinal))
            {
                value = (T)(object)true;
                return true;
            }

            if (string.Equals(raw, "0", StringComparison.Ordinal))
            {
                value = (T)(object)false;
                return true;
            }
        }

        if (targetType == typeof(Guid) && Guid.TryParseExact(raw, "D", out Guid guidVal))
        {
            value = (T)(object)guidVal;
            return true;
        }

        if (targetType == typeof(DateTimeOffset) &&
            DateTimeOffset.TryParseExact(raw, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dtoVal))
        {
            value = (T)(object)dtoVal.ToUniversalTime();
            return true;
        }

        if (targetType == typeof(DateTime) &&
            DateTime.TryParseExact(raw, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dtVal))
        {
            value = (T)(object)dtVal.ToUniversalTime();
            return true;
        }

        if (targetType == typeof(DateOnly) &&
            DateOnly.TryParseExact(raw, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly dateOnly))
        {
            value = (T)(object)dateOnly;
            return true;
        }

        if (targetType == typeof(TimeOnly) &&
            TimeOnly.TryParseExact(raw, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly timeOnly))
        {
            value = (T)(object)timeOnly;
            return true;
        }

        if (targetType == typeof(decimal) &&
            decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal decimalVal))
        {
            value = (T)(object)decimalVal;
            return true;
        }

        if (targetType == typeof(double) &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleVal) &&
            double.IsFinite(doubleVal))
        {
            value = (T)(object)doubleVal;
            return true;
        }

        if (targetType == typeof(string))
        {
            value = (T)(object)raw;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>
    /// Validates that a cursor string decodes for <paramref name="expectedPurpose"/> and matches
    /// the requested sort field and direction.
    /// </summary>
    public static bool TryValidateCursor(
        IKernCursorCodec cursorCodec,
        string? cursor,
        string expectedPurpose,
        string? expectedSort,
        SortDirection expectedDirection,
        out CursorPayload? payload,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(cursorCodec);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPurpose);

        if (cursor is null)
        {
            payload = null;
            error = null;
            return true;
        }

        if (!cursorCodec.TryDecode(cursor, expectedPurpose, out payload, out error) || payload is null)
        {
            error ??= "Cursor is invalid or has been tampered with.";
            return false;
        }

        if (expectedSort is not null && !string.Equals(payload.Sort, expectedSort, StringComparison.OrdinalIgnoreCase))
        {
            payload = null;
            error = "Cursor does not match the requested sort field.";
            return false;
        }

        if (payload.Direction != expectedDirection)
        {
            payload = null;
            error = "Cursor does not match the requested sort direction.";
            return false;
        }

        return true;
    }
}
