using System.Collections.ObjectModel;
using RSTT.App.Infrastructure;
using RSTT.Core.Transcription;

namespace RSTT.App.ViewModels;

/// <summary>One sentence of the live transcript and when it started.</summary>
public sealed class TranscriptLine(string text, DateTimeOffset time) : ObservableObject
{
    private string _text = text;
    private bool _isUnfinished;

    public string Time { get; } = time.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    /// <summary>Whether the recognizer may still change this sentence.</summary>
    public bool IsUnfinished
    {
        get => _isUnfinished;
        set => SetProperty(ref _isUnfinished, value);
    }
}

/// <summary>
/// Shows the text that waits to be pasted, sentence by sentence. Only the sentences that
/// changed are updated, because the recognizer revises its text many times a second.
/// </summary>
public sealed class LiveTranscript
{
    public ObservableCollection<TranscriptLine> Lines { get; } = [];

    public void Show(string text, bool mayChange, DateTimeOffset now)
    {
        var sentences = SentenceSplitter.Split(text);
        for (var index = 0; index < sentences.Count; index++)
        {
            if (index == Lines.Count)
            {
                Lines.Add(new TranscriptLine(sentences[index], now));
            }
            else
            {
                Lines[index].Text = sentences[index];
            }

            Lines[index].IsUnfinished = mayChange && index == sentences.Count - 1;
        }

        while (Lines.Count > sentences.Count)
        {
            Lines.RemoveAt(Lines.Count - 1);
        }
    }

    /// <summary>Forgets the start times; what is shown next starts now.</summary>
    public void Restart() => Lines.Clear();
}
