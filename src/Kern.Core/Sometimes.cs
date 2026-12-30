using System.Diagnostics.CodeAnalysis;

namespace Kern.Core;

/// <summary>
/// Non-generic inspection contract implemented by <see cref="Sometimes{T}"/> so serialization
/// and validation infrastructure can query presence and value without reflection.
/// </summary>
public interface ISometimes
{
    bool IsPresent { get; }

    object? UntypedValue { get; }

    Type ValueType { get; }
}

/// <summary>
/// Non-generic factory helpers for creating <see cref="Sometimes{T}"/> values.
/// </summary>
public static class Sometimes
{
    public static Sometimes<T> Of<T>(T value) => new(value);

    public static Sometimes<T> None<T>() => default;
}

/// <summary>
/// Represents an optional PATCH payload field that distinguishes between an omitted JSON property,
/// an explicit <see langword="null"/>, and a provided value.
/// </summary>
/// <typeparam name="T">The underlying field value type.</typeparam>
public readonly struct Sometimes<T> : IEquatable<Sometimes<T>>, ISometimes
{
    private readonly T? _value;
    private readonly bool _isPresent;

    public Sometimes(T value)
    {
        _value = value;
        _isPresent = true;
    }

    public bool IsPresent => _isPresent;

    public T Value => _isPresent ? _value! : default!;

    object? ISometimes.UntypedValue => _isPresent ? _value : null;

    Type ISometimes.ValueType => typeof(T);

#pragma warning disable CA1000 // Convenience sentinel matching Option/Sometimes API; non-generic Sometimes.None<T>() is also provided.
    public static Sometimes<T> None => default;

    public static Sometimes<T> FromValue(T value) => new(value);
#pragma warning restore CA1000

#pragma warning disable CA2225 // Alternate named helpers FromValue(T) and Sometimes.Of<T>(T) are provided.
    public static implicit operator Sometimes<T>(T value) => new(value);
#pragma warning restore CA2225

    public static bool operator ==(Sometimes<T> left, Sometimes<T> right) => left.Equals(right);

    public static bool operator !=(Sometimes<T> left, Sometimes<T> right) => !left.Equals(right);

    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (_isPresent)
        {
            value = _value!;
            return true;
        }

        value = default;
        return false;
    }

    public T ValueOr(T fallback) => _isPresent ? _value! : fallback;

    public bool Equals(Sometimes<T> other)
    {
        if (!_isPresent && !other._isPresent)
        {
            return true;
        }

        if (_isPresent != other._isPresent)
        {
            return false;
        }

        return EqualityComparer<T>.Default.Equals(_value!, other._value!);
    }

    public override bool Equals(object? obj) => obj is Sometimes<T> other && Equals(other);

    public override int GetHashCode() =>
        _isPresent ? HashCode.Combine(true, _value) : 0;

    public override string ToString()
    {
        if (!_isPresent)
        {
            return "None";
        }

        return _value?.ToString() ?? "null";
    }
}
