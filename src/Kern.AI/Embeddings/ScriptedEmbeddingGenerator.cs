using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Kern.AI.Embeddings;

/// <summary>
/// Deterministic <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> fake for unit and integration tests.
/// Returns explicitly scripted vectors when registered and otherwise derives a reproducible unit-length
/// vector from SHA-256 of the input string.
/// </summary>
public sealed class ScriptedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, float[]> _scripted = new(StringComparer.Ordinal);
    private readonly List<string> _recordedInputs = [];
    private readonly int _dimensions;

    public ScriptedEmbeddingGenerator(int dimensions = 8)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dimensions);
        _dimensions = dimensions;
    }

    public int Dimensions => _dimensions;

    public int CallCount
    {
        get
        {
            lock (_gate)
            {
                return _recordedInputs.Count;
            }
        }
    }

    public IReadOnlyList<string> RecordedInputs
    {
        get
        {
            lock (_gate)
            {
                return [.. _recordedInputs];
            }
        }
    }

    public ScriptedEmbeddingGenerator Script(string input, ReadOnlyMemory<float> vector)
    {
        ArgumentNullException.ThrowIfNull(input);
        VectorStoreValidation.ValidateEmbedding(vector.Span, nameof(vector));

        lock (_gate)
        {
            _scripted[input] = vector.ToArray();
        }

        return this;
    }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        cancellationToken.ThrowIfCancellationRequested();

        List<Embedding<float>> results = [];

        lock (_gate)
        {
            foreach (string value in values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(value);

                _recordedInputs.Add(value);

                float[] vector = _scripted.TryGetValue(value, out float[]? scripted)
                    ? scripted.ToArray()
                    : GenerateDeterministicVector(value, _dimensions);

                results.Add(new Embedding<float>(vector));
            }
        }

        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(results));
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }

    private static float[] GenerateDeterministicVector(string input, int dimensions)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        float[] vector = new float[dimensions];
        double sumSquares = 0;

        for (int i = 0; i < dimensions; i++)
        {
            byte b = hash[i % hash.Length];
            float signed = ((b / 255.0f) * 2.0f) - 1.0f;
            vector[i] = signed;
            sumSquares += (double)signed * signed;
        }

        double norm = Math.Sqrt(sumSquares);
        if (norm > 0)
        {
            for (int i = 0; i < dimensions; i++)
            {
                vector[i] = (float)(vector[i] / norm);
            }
        }
        else
        {
            vector[0] = 1.0f;
        }

        return vector;
    }
}
