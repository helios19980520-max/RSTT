using System.Globalization;

namespace RSTT.Core.Transcription;

/// <summary>
/// Finds word boundaries in recognizer text. Streaming models emit word pieces, so
/// a hypothesis may end inside a word that the next hypothesis completes.
/// </summary>
internal static class WordBoundaries
{
    /// <summary>Returns the end of the word that <paramref name="index"/> splits, or the index itself.</summary>
    public static int SkipSplitWord(string text, int index)
    {
        if (index <= 0 || index >= text.Length || !IsWordPart(text, index - 1))
        {
            return index;
        }

        while (index < text.Length && IsWordPart(text, index))
        {
            index++;
        }

        return index;
    }

    /// <summary>Removes a last word that could still grow. Finished text is returned unchanged.</summary>
    public static string WithoutUnfinishedWord(string text)
    {
        if (text.Length == 0 || !IsWordPart(text, text.Length - 1))
        {
            return text;
        }

        var start = text.Length;
        while (start > 0 && IsWordPart(text, start - 1))
        {
            start--;
        }

        return text[..start].TrimEnd();
    }

    /// <summary>
    /// Returns the leading words of <paramref name="current"/> that <paramref name="previous"/>
    /// already contained. Added punctuation or changed casing does not make a word new.
    /// </summary>
    public static string CommonWords(string previous, string current)
    {
        var previousStart = 0;
        var currentStart = 0;
        var commonEnd = 0;
        while (TryReadWord(previous, ref previousStart, out var before) &&
               TryReadWord(current, ref currentStart, out var after) &&
               AreSameWord(before, after))
        {
            commonEnd = currentStart;
        }

        return current[..commonEnd];
    }

    public static bool AreSameWord(ReadOnlySpan<char> first, ReadOnlySpan<char> second) =>
        first.Trim(IgnoredPunctuation).Equals(
            second.Trim(IgnoredPunctuation),
            StringComparison.OrdinalIgnoreCase);

    private const string IgnoredPunctuation = ",.;:!?%()[]{}\"'";

    private static bool TryReadWord(string text, ref int position, out ReadOnlySpan<char> word)
    {
        while (position < text.Length && text[position] == ' ')
        {
            position++;
        }

        var start = position;
        while (position < text.Length && text[position] != ' ')
        {
            position++;
        }

        word = text.AsSpan(start, position - start);
        return word.Length > 0;
    }

    private static bool IsWordPart(string text, int index)
    {
        if (IsWordCharacter(text[index]))
        {
            return true;
        }

        if (index == 0 || index == text.Length - 1)
        {
            return false;
        }

        // don't, well-known, 3.5 and 3,000 are one word each.
        var before = text[index - 1];
        var after = text[index + 1];
        return text[index] switch
        {
            '\'' or '\u2019' or '-' => IsWordCharacter(before) && IsWordCharacter(after),
            '.' or ',' => char.IsDigit(before) && char.IsDigit(after),
            _ => false,
        };
    }

    private static bool IsWordCharacter(char value) =>
        !IsWrittenWithoutSpaces(value) &&
        (char.IsLetterOrDigit(value) ||
         char.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark or
             UnicodeCategory.SpacingCombiningMark);

    /// <summary>Every character boundary is a usable word boundary in these scripts.</summary>
    public static bool IsWrittenWithoutSpaces(char value) => value is
        (>= '\u0E00' and <= '\u0EFF') or // Thai, Lao
        (>= '\u1000' and <= '\u109F') or // Myanmar
        (>= '\u1780' and <= '\u17FF') or // Khmer
        (>= '\u3000' and <= '\u30FF') or // CJK punctuation, Hiragana, Katakana
        (>= '\u3400' and <= '\u9FFF') or // Han
        (>= '\uF900' and <= '\uFAFF') or
        (>= '\uFF00' and <= '\uFF9F'); // Fullwidth forms, halfwidth Katakana
}
