using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.MlRecommendations.Engine;
using Xunit;

namespace Jellyfin.Plugin.MlRecommendations.Tests;

public class TextAndVectorTests
{
    [Theory]
    [InlineData("  Science   Fiction ", "science fiction")]
    [InlineData("Amélie", "amelie")]
    [InlineData("PG-13", "pg-13")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void NormalizeTerm_FoldsCaseAccentsAndSpaces(string? input, string? expected)
    {
        Assert.Equal(expected, TextTokenizer.NormalizeTerm(input));
    }

    [Fact]
    public void Tokenize_KeepsContentWordsOnly()
    {
        var tokens = TextTokenizer.Tokenize("The detectives investigate 1984 murders in Paris's cafés.").ToList();

        Assert.Equal(["detective", "investigate", "murder", "paris", "cafe"], tokens);
    }

    [Fact]
    public void Tokenize_DropsItalianFunctionWords()
    {
        var tokens = TextTokenizer.Tokenize("Dopo la morte del padre, una ragazza torna nella città dove è cresciuta e scopre la verità.").ToList();

        Assert.Equal(["morte", "padre", "ragazza", "torna", "citta", "cresciuta", "scopre", "verita"], tokens);
    }

    [Fact]
    public void FromEntries_SortsSumsAndDropsZeros()
    {
        var vector = SparseVector.FromEntries(
        [
            new KeyValuePair<int, float>(5, 1f),
            new KeyValuePair<int, float>(2, 2f),
            new KeyValuePair<int, float>(5, 0.5f),
            new KeyValuePair<int, float>(7, 0f),
        ]);

        Assert.Equal([2, 5], vector.Indices.ToArray());
        Assert.Equal([2f, 1.5f], vector.Values.ToArray());
    }

    [Fact]
    public void Dot_OfDisjointVectorsIsZero_AndOfAUnitVectorWithItselfIsOne()
    {
        var a = SparseVector.FromEntries([new KeyValuePair<int, float>(1, 3f), new KeyValuePair<int, float>(4, 4f)]).Normalize();
        var b = SparseVector.FromEntries([new KeyValuePair<int, float>(2, 1f)]);

        Assert.Equal(0f, a.Dot(b));
        Assert.Equal(1f, a.Dot(a), 5);
        Assert.Equal([0.6f, 0.8f], a.Values.ToArray());
    }

    [Fact]
    public void WeightedSum_AddsScaledVectors()
    {
        var a = SparseVector.FromEntries([new KeyValuePair<int, float>(1, 1f)]);
        var b = SparseVector.FromEntries([new KeyValuePair<int, float>(1, 1f), new KeyValuePair<int, float>(3, 2f)]);

        var sum = SparseVector.WeightedSum([(a, 2f), (b, -1f)]);

        Assert.Equal([1, 3], sum.Indices.ToArray());
        Assert.Equal([1f, -2f], sum.Values.ToArray());
    }

    [Fact]
    public void Normalize_OfEmptyIsEmpty()
    {
        Assert.True(SparseVector.Empty.Normalize().IsEmpty);
    }
}
