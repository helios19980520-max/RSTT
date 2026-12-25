namespace RSTT.Core.Transcription;

/// <summary>Breaks running recognizer text into sentences for display.</summary>
public static class SentenceSplitter
{
    private const int LongestLine = 240;
    private const string ClosingMarks = "\"')]\u201D\u2019\u300D\u300F";
    private static readonly string[] Titles = ["mr", "mrs", "ms", "dr", "prof", "st", "vs"];

    public static IReadOnlyList<string> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sentences = new List<string>();
        var start = 0;
        var lastSpace = -1;
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                lastSpace = index;
            }

            if (EndsSentence(text, start, index))
            {
                while (index + 1 < text.Length && ClosingMarks.Contains(text[index + 1], StringComparison.Ordinal))
                {
                    index++;
                }

                Add(index + 1);
            }
            else if (index - start >= LongestLine)
            {
                // Some models write no punctuation at all.
                Add(lastSpace > start ? lastSpace : index);
            }
        }

        Add(text.Length);
        return sentences;

        void Add(int end)
        {
            var sentence = text[start..end].Trim();
            if (sentence.Length > 0)
            {
                sentences.Add(sentence);
            }

            start = end;
        }
    }

    /// <summary>Returns the end of the text, starting at one of its last sentences.</summary>
    public static string KeepLast(string text, int sentenceCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sentenceCount, 1);
        var sentences = Split(text);
        if (sentences.Count <= sentenceCount)
        {
            return text;
        }

        var start = text.Length;
        foreach (var sentence in sentences.Reverse().Take(sentenceCount))
        {
            start = text.LastIndexOf(sentence, start - 1, StringComparison.Ordinal);
        }

        return text[start..];
    }

    /// <summary>Counts words. In scripts written without spaces, every character counts as one.</summary>
    public static int CountWords(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var count = 0;
        var insideWord = false;
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character) && WordBoundaries.IsWrittenWithoutSpaces(character))
            {
                count++;
                insideWord = false;
            }
            else if (char.IsWhiteSpace(character))
            {
                insideWord = false;
            }
            else if (!insideWord && char.IsLetterOrDigit(character))
            {
                count++;
                insideWord = true;
            }
        }

        return count;
    }

    private static bool EndsSentence(string text, int start, int index)
    {
        if (text[index] is '\u3002' or '\uFF01' or '\uFF1F')
        {
            return true;
        }

        if (text[index] is not ('.' or '!' or '?' or '\u2026'))
        {
            return false;
        }

        var next = index + 1;
        while (next < text.Length && ClosingMarks.Contains(text[next], StringComparison.Ordinal))
        {
            next++;
        }

        if (next >= text.Length || !char.IsWhiteSpace(text[next]))
        {
            return false;
        }

        while (next < text.Length && char.IsWhiteSpace(text[next]))
        {
            next++;
        }

        if (next >= text.Length || char.IsLower(text[next]))
        {
            return false;
        }

        return text[index] != '.' || !IsAbbreviation(text, start, index);
    }

    /// <summary>"Dr. Smith" and "J. F. Kennedy" continue; "I agree." does not.</summary>
    private static bool IsAbbreviation(string text, int start, int dot)
    {
        var wordStart = dot;
        while (wordStart > start && char.IsLetter(text[wordStart - 1]))
        {
            wordStart--;
        }

        var word = text.AsSpan(wordStart, dot - wordStart);
        if (word.Length == 1)
        {
            return char.IsUpper(word[0]) && word[0] != 'I';
        }

        foreach (var title in Titles)
        {
            if (word.Equals(title, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
