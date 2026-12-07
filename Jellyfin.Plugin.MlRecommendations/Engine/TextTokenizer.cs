using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// Turns metadata strings into normalised terms.
/// </summary>
public static class TextTokenizer
{
    private const int MinTokenLength = 3;

    // Function words and plot filler in the languages Jellyfin metadata most often comes in. Accents are
    // folded before lookup, so "più" is listed as "piu". Words shorter than MinTokenLength never get here.
    // Anything missing is still caught by the document-frequency cap in the model builder on big libraries.
    private static readonly string[] _english =
    [
        "about", "above", "after", "again", "against", "all", "also", "among", "and", "another", "any", "are",
        "around", "because", "been", "before", "being", "below", "between", "both", "but", "can", "cannot",
        "could", "did", "does", "doing", "down", "during", "each", "even", "ever", "every", "few", "find",
        "finds", "for", "from", "further", "get", "gets", "had", "has", "have", "having", "her", "here",
        "hers", "herself", "him", "himself", "his", "how", "however", "into", "its", "itself", "just",
        "later", "life", "like", "made", "make", "makes", "many", "more", "most", "much", "must", "new",
        "nor", "not", "now", "off", "once", "one", "only", "other", "our", "ours", "out", "over", "own",
        "same", "she", "should", "since", "some", "soon", "still", "such", "take", "takes", "than", "that",
        "the", "their", "theirs", "them", "themselves", "then", "there", "these", "they", "this", "those",
        "through", "too", "two", "under", "until", "upon", "very", "was", "way", "were", "what", "when",
        "where", "which", "while", "who", "whom", "whose", "why", "will", "with", "within", "without",
        "world", "would", "year", "years", "yet", "you", "your", "yours", "yourself",
    ];

    private static readonly string[] _italian =
    [
        "agli", "alla", "alle", "allo", "altra", "altre", "altri", "altro", "anche", "ancora", "anni", "anno",
        "avere", "aveva", "avevano", "che", "chi", "come", "con", "contro", "cosa", "cosi", "cui", "dagli",
        "dai", "dal", "dalla", "dalle", "dallo", "degli", "dei", "del", "della", "delle", "dello", "deve",
        "devono", "dopo", "dove", "due", "entrambi", "essere", "fino", "fra", "giorno", "gli", "grazie",
        "hanno", "inizia", "insieme", "invece", "lei", "loro", "lui", "mai", "mentre", "molto", "mondo",
        "negli", "nei", "nel", "nella", "nelle", "nello", "non", "nulla", "nuova", "nuovo", "ogni", "oltre",
        "per", "perche", "pero", "piu", "poi", "prima", "propri", "propria", "proprio", "quale", "quali",
        "qualcosa", "quando", "quella", "quelle", "quelli", "quello", "questa", "queste", "questi", "questo",
        "quindi", "riesce", "sempre", "senza", "solo", "sono", "stata", "stati", "stato", "stessa", "stesso",
        "storia", "sua", "sue", "sugli", "sui", "sul", "sulla", "sulle", "suo", "suoi", "tra", "tre", "tutta",
        "tutte", "tutti", "tutto", "una", "uno", "varie", "vari", "verso", "viene", "vita",
    ];

    private static readonly string[] _spanish =
    [
        "aunque", "como", "con", "cuando", "del", "desde", "despues", "donde", "dos", "ella", "ellos", "entre",
        "esta", "este", "esto", "hasta", "las", "los", "mas", "mientras", "mundo", "nueva", "nuevo", "para",
        "pero", "por", "que", "quien", "sobre", "sus", "tambien", "tiene", "todo", "todos", "una", "unos", "vida",
    ];

    private static readonly string[] _french =
    [
        "apres", "aux", "avant", "avec", "ces", "cette", "dans", "des", "deux", "doit", "elle", "elles", "est",
        "ils", "jeune", "les", "leur", "leurs", "lorsque", "mais", "monde", "nouveau", "nouvelle", "par",
        "pour", "quand", "que", "qui", "ses", "sont", "sur", "tous", "tout", "une", "vie",
    ];

    private static readonly string[] _german =
    [
        "als", "auch", "auf", "aus", "bei", "dass", "dem", "den", "der", "des", "die", "doch", "durch",
        "ein", "eine", "einem", "einen", "einer", "fur", "ihr", "ihre", "ihren", "jahre", "leben", "mit",
        "nach", "neue", "nicht", "noch", "seine", "seinen", "sich", "sie", "uber", "und", "von", "welt",
        "werden", "wie", "wird", "zum", "zur", "zwei",
    ];

    private static readonly string[] _portuguese =
    [
        "anos", "com", "como", "das", "depois", "dos", "entre", "mais", "mas", "mundo", "novo", "para",
        "por", "quando", "que", "seu", "seus", "sobre", "sua", "suas", "uma", "vida",
    ];

    private static readonly FrozenSet<string> _stopWords =
        _english.Concat(_italian).Concat(_spanish).Concat(_french).Concat(_german).Concat(_portuguese)
            .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Normalises a categorical value (a genre, a studio, a person) so different spellings of the
    /// same name land on the same feature: case, accents and repeated whitespace are folded.
    /// </summary>
    /// <param name="value">The raw value.</param>
    /// <returns>The normalised term, or <see langword="null"/> when nothing is left.</returns>
    public static string? NormalizeTerm(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var folded = FoldDiacritics(value.Trim());
        var builder = new StringBuilder(folded.Length);
        var lastWasSpace = false;
        foreach (var c in folded)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                }

                lastWasSpace = true;
                continue;
            }

            builder.Append(char.ToLowerInvariant(c));
            lastWasSpace = false;
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>
    /// Splits free text (a plot overview) into content words: lower case, no accents, no stop words
    /// (English, Italian, Spanish, French, German, Portuguese), no numbers, and a light plural stem
    /// so "detectives" and "detective" match.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The tokens, in order, repeats included.</returns>
    public static IEnumerable<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        var folded = FoldDiacritics(text);
        var builder = new StringBuilder();
        for (var i = 0; i <= folded.Length; i++)
        {
            var c = i < folded.Length ? folded[i] : ' ';
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
                continue;
            }

            if (builder.Length > 0)
            {
                // Check the stop list before and after stemming: "despues" would otherwise stem to "despue".
                var raw = builder.ToString();
                builder.Clear();
                var token = Stem(raw);
                if (!_stopWords.Contains(raw) && IsContentWord(token))
                {
                    yield return token;
                }
            }
        }
    }

    private static bool IsContentWord(string token)
    {
        if (token.Length < MinTokenLength || _stopWords.Contains(token))
        {
            return false;
        }

        foreach (var c in token)
        {
            if (!char.IsDigit(c))
            {
                return true;
            }
        }

        return false;
    }

    private static string Stem(string token)
    {
        if (token.Length > 4 && token.EndsWith("ies", StringComparison.Ordinal))
        {
            return string.Concat(token.AsSpan(0, token.Length - 3), "y");
        }

        if (token.Length > 4
            && token[^1] == 's'
            && !token.EndsWith("ss", StringComparison.Ordinal)
            && !token.EndsWith("us", StringComparison.Ordinal)
            && !token.EndsWith("is", StringComparison.Ordinal))
        {
            return token[..^1];
        }

        return token;
    }

    private static string FoldDiacritics(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(c);
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
