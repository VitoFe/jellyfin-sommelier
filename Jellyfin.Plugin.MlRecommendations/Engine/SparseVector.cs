using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// An immutable sparse vector: feature indices in ascending order with their values.
/// </summary>
public sealed class SparseVector
{
    private readonly int[] _indices;
    private readonly float[] _values;

    private SparseVector(int[] indices, float[] values)
    {
        _indices = indices;
        _values = values;
    }

    /// <summary>Gets the empty vector.</summary>
    public static SparseVector Empty { get; } = new([], []);

    /// <summary>Gets the feature indices, ascending.</summary>
    public ReadOnlySpan<int> Indices => _indices;

    /// <summary>Gets the values, aligned with <see cref="Indices"/>.</summary>
    public ReadOnlySpan<float> Values => _values;

    /// <summary>Gets the number of non-zero entries.</summary>
    public int Count => _indices.Length;

    /// <summary>Gets a value indicating whether the vector has no non-zero entries.</summary>
    public bool IsEmpty => _indices.Length == 0;

    /// <summary>
    /// Builds a vector from index/value pairs. Zero values are dropped, repeated indices are summed.
    /// </summary>
    /// <param name="entries">The entries.</param>
    /// <returns>The vector.</returns>
    public static SparseVector FromEntries(IEnumerable<KeyValuePair<int, float>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var sums = new SortedDictionary<int, float>();
        foreach (var (index, value) in entries)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            sums[index] = sums.GetValueOrDefault(index) + value;
        }

        var nonZero = sums.Where(kvp => kvp.Value != 0f).ToArray();
        if (nonZero.Length == 0)
        {
            return Empty;
        }

        return new SparseVector(
            nonZero.Select(kvp => kvp.Key).ToArray(),
            nonZero.Select(kvp => kvp.Value).ToArray());
    }

    /// <summary>
    /// Computes <c>Σ weight · vector</c>.
    /// </summary>
    /// <param name="terms">The weighted vectors.</param>
    /// <returns>The sum, not normalised.</returns>
    public static SparseVector WeightedSum(IEnumerable<(SparseVector Vector, float Weight)> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);

        var sums = new Dictionary<int, float>();
        foreach (var (vector, weight) in terms)
        {
            if (weight == 0f || vector.IsEmpty)
            {
                continue;
            }

            for (var i = 0; i < vector._indices.Length; i++)
            {
                var index = vector._indices[i];
                sums[index] = sums.GetValueOrDefault(index) + (weight * vector._values[i]);
            }
        }

        return FromEntries(sums);
    }

    /// <summary>
    /// Computes the dot product. For unit vectors this is the cosine similarity.
    /// </summary>
    /// <param name="other">The other vector.</param>
    /// <returns>The dot product.</returns>
    public float Dot(SparseVector other)
    {
        ArgumentNullException.ThrowIfNull(other);

        float sum = 0;
        int i = 0, j = 0;
        while (i < _indices.Length && j < other._indices.Length)
        {
            var a = _indices[i];
            var b = other._indices[j];
            if (a == b)
            {
                sum += _values[i] * other._values[j];
                i++;
                j++;
            }
            else if (a < b)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return sum;
    }

    /// <summary>
    /// Gets the Euclidean norm.
    /// </summary>
    /// <returns>The norm.</returns>
    public float Norm()
    {
        double sum = 0;
        foreach (var value in _values)
        {
            sum += value * value;
        }

        return (float)Math.Sqrt(sum);
    }

    /// <summary>
    /// Scales the vector to unit length. The empty vector stays empty.
    /// </summary>
    /// <returns>The unit vector.</returns>
    public SparseVector Normalize()
    {
        var norm = Norm();
        if (norm == 0f)
        {
            return Empty;
        }

        var values = new float[_values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = _values[i] / norm;
        }

        return new SparseVector(_indices, values);
    }
}
