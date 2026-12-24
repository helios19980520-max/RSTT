namespace RSTT.Core.Transcription;

/// <summary>Shapes pending text so that consecutive pastes at one caret read as one text.</summary>
public static class PasteFormatting
{
    /// <summary>
    /// Ends the text with a space, so the next paste or typed word does not run into it.
    /// Returns an empty string when only punctuation is waiting.
    /// </summary>
    public static string ForPaste(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // Recognizers often deliver a full stop together with the next sentence. When the
        // sentence itself is already pasted, that stop would follow the added space.
        var start = 0;
        while (start < text.Length && IsDetachedPunctuation(text, start))
        {
            start++;
        }

        text = text[start..].Trim();
        return text.Length == 0 || WordBoundaries.IsWrittenWithoutSpaces(text[^1])
            ? text
            : text + " ";
    }

    // ".NET" and ".5" start a word; ". It" and "..." do not.
    private static bool IsDetachedPunctuation(string text, int index) =>
        text[index] == ' ' ||
        (text[index] is ',' or '.' or ';' or ':' or '!' or '?' &&
         (index == text.Length - 1 || !char.IsLetterOrDigit(text[index + 1])));
}
