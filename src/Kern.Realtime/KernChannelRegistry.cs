using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Kern.Realtime;

public sealed class KernChannelRegistry
{
    private readonly FrozenDictionary<string, KernChannelRegistration> _exact;
    private readonly ImmutableArray<ParameterizedChannel> _parameterized;

    public KernChannelRegistry(KernRealtimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        Dictionary<string, KernChannelRegistration> exact = new(StringComparer.Ordinal);
        ImmutableArray<ParameterizedChannel>.Builder parameterized = ImmutableArray.CreateBuilder<ParameterizedChannel>();

        foreach (KernChannelRegistration registration in options.Channels)
        {
            string[] rawSegments = registration.Pattern.Split(':');
            SegmentDescriptor[] descriptors = new SegmentDescriptor[rawSegments.Length];
            int parameterCount = 0;

            for (int i = 0; i < rawSegments.Length; i++)
            {
                if (KernRealtimeValidator.IsParameterSegment(rawSegments[i], out string paramName))
                {
                    descriptors[i] = new SegmentDescriptor(IsParameter: true, paramName);
                    parameterCount++;
                }
                else
                {
                    descriptors[i] = new SegmentDescriptor(IsParameter: false, rawSegments[i]);
                }
            }

            if (parameterCount == 0)
            {
                exact.Add(registration.Pattern, registration);
            }
            else
            {
                parameterized.Add(new ParameterizedChannel(registration, descriptors, parameterCount));
            }
        }

        _exact = exact.ToFrozenDictionary(StringComparer.Ordinal);
        _parameterized = parameterized.ToImmutable();
    }

    public bool TryMatch(
        string channel,
        [NotNullWhen(true)] out KernChannelRegistration? registration,
        out IReadOnlyDictionary<string, string> parameters)
    {
        if (string.IsNullOrEmpty(channel))
        {
            registration = null;
            parameters = FrozenDictionary<string, string>.Empty;
            return false;
        }

        if (_exact.TryGetValue(channel, out registration))
        {
            parameters = FrozenDictionary<string, string>.Empty;
            return true;
        }

        if (_parameterized.Length > 0)
        {
            string[] parts = channel.Split(':');

            foreach (ParameterizedChannel candidate in _parameterized)
            {
                if (candidate.Segments.Length != parts.Length)
                {
                    continue;
                }

                if (!MatchesSegments(candidate.Segments, parts))
                {
                    continue;
                }

                Dictionary<string, string> captured = new(candidate.ParameterCount, StringComparer.Ordinal);
                for (int i = 0; i < candidate.Segments.Length; i++)
                {
                    if (candidate.Segments[i].IsParameter)
                    {
                        captured[candidate.Segments[i].Value] = parts[i];
                    }
                }

                registration = candidate.Registration;
                parameters = captured;
                return true;
            }
        }

        registration = null;
        parameters = FrozenDictionary<string, string>.Empty;
        return false;
    }

    private static bool MatchesSegments(SegmentDescriptor[] descriptors, string[] parts)
    {
        for (int i = 0; i < descriptors.Length; i++)
        {
            SegmentDescriptor descriptor = descriptors[i];
            if (descriptor.IsParameter)
            {
                if (parts[i].Length == 0)
                {
                    return false;
                }
            }
            else if (!string.Equals(descriptor.Value, parts[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct SegmentDescriptor(bool IsParameter, string Value);

    private sealed record ParameterizedChannel(
        KernChannelRegistration Registration,
        SegmentDescriptor[] Segments,
        int ParameterCount);
}
