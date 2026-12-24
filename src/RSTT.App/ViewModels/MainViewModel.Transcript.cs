using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using RSTT.App.Infrastructure;
using RSTT.Core.Models;
using RSTT.Core.Transcription;

namespace RSTT.App.ViewModels;

/// <summary>Recognized text: what waits to be pasted, what was pasted, and the captions.</summary>
public sealed partial class MainViewModel
{
    private const int PastedTextLimit = 200;
    private string _transcriptText = string.Empty;
    private string _currentCaptionText = string.Empty;
    private string _stableCaptionText = string.Empty;
    private bool _isOverlayPreviewing;

    public LiveTranscript Transcript { get; } = new();

    public ObservableCollection<PastedText> PastedTexts { get; } = [];

    public ObservableCollection<CaptionSegment> CaptionSegments { get; } = [];

    public AsyncRelayCommand PasteRecognizedSentencesCommand { get; private set; } = null!;

    public AsyncRelayCommand CopyTranscriptCommand { get; private set; } = null!;

    public AsyncRelayCommand SaveTranscriptCommand { get; private set; } = null!;

    public RelayCommand ClearTranscriptCommand { get; private set; } = null!;

    public AsyncRelayCommand CopyPastedTextCommand { get; private set; } = null!;

    public RelayCommand ClearHistoryCommand { get; private set; } = null!;

    public RelayCommand PreviewOverlayCommand { get; private set; } = null!;

    /// <summary>Everything that was recognized but not pasted yet.</summary>
    public string TranscriptText => _transcriptText;

    public bool HasTranscript => _transcriptText.Length > 0;

    public string WordCountText => SentenceSplitter.CountWords(_transcriptText) switch
    {
        0 => string.Empty,
        1 => "1 word",
        var count => $"{count:N0} words",
    };

    /// <summary>Whether pressing the paste shortcut now would have anything to paste.</summary>
    public bool HasTextToPaste => _coordinator.PendingPaste is { } pending &&
        (pending.Text.Length > 0 || pending.Partial.Length > 0);

    /// <summary>The words of the current caption that will not change any more.</summary>
    public string CaptionStableText => IsOverlayPreviewing
        ? "Captions stay on top without taking the keyboard from your app."
        : CaptionShowStableTextOnly || CurrentCaptionFollowsStableText
            ? _stableCaptionText
            : string.Empty;

    /// <summary>The words the recognizer may still revise.</summary>
    public string CaptionLiveText => CaptionShowStableTextOnly
        ? string.Empty
        : IsOverlayPreviewing
            ? " Words that may still change look like this."
            : CurrentCaptionFollowsStableText
                ? _currentCaptionText[_stableCaptionText.Length..]
                : _currentCaptionText;

    public string CurrentCaptionText => CaptionStableText + CaptionLiveText;

    public bool HasCurrentCaption => !string.IsNullOrWhiteSpace(CurrentCaptionText);

    public bool IsOverlayPreviewing
    {
        get => _isOverlayPreviewing;
        private set
        {
            if (SetProperty(ref _isOverlayPreviewing, value))
            {
                OnPropertyChanged(nameof(PreviewOverlayText));
                RaiseCaptionText();
            }
        }
    }

    public string PreviewOverlayText => IsOverlayPreviewing ? "Hide example" : "Show on screen";

    private bool CurrentCaptionFollowsStableText =>
        _currentCaptionText.StartsWith(_stableCaptionText, StringComparison.Ordinal);

    private void InitializeTranscript()
    {
        PasteRecognizedSentencesCommand = new AsyncRelayCommand(PasteRecognizedSentencesAsync, null, ReportCommandFailure);
        CopyTranscriptCommand = new AsyncRelayCommand(
            () => CopyAsync(TranscriptText, "The transcript was copied."), () => HasTranscript, ReportCommandFailure);
        SaveTranscriptCommand = new AsyncRelayCommand(SaveTranscriptAsync, () => HasTranscript, ReportCommandFailure);
        ClearTranscriptCommand = new RelayCommand(ClearTranscript, () => HasTranscript);
        CopyPastedTextCommand = new AsyncRelayCommand(
            parameter => CopyAsync(((PastedText)parameter!).Text, "The text was copied."), null, ReportCommandFailure);
        ClearHistoryCommand = new RelayCommand(ClearHistory, () => PastedTexts.Count > 0);
        PreviewOverlayCommand = new RelayCommand(ToggleOverlayPreview);
    }

    private async Task PasteRecognizedSentencesAsync()
    {
        var result = await _coordinator.PastePendingAsync().ConfigureAwait(true);
        ActionMessage = result is null
            ? "There is no recognized text to paste."
            : result.Succeeded
                ? "Pasted. The text is also in History."
                : result.DiagnosticMessage ?? "The text could not be pasted.";
        RefreshPendingPaste();
    }

    private void OnTextPasted(object? sender, string text) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            PastedTexts.Insert(0, new PastedText(text, DateTimeOffset.Now));
            while (PastedTexts.Count > PastedTextLimit)
            {
                PastedTexts.RemoveAt(PastedTexts.Count - 1);
            }

            Transcript.Restart();
            RefreshPendingPaste();
            ClearHistoryCommand.RaiseCanExecuteChanged();
        });

    private void OnTranscriptUpdated(object? sender, TranscriptUpdate update) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            RefreshPendingPaste();
            RefreshCaptionCollection();
        });

    private void RefreshPendingPaste()
    {
        var pending = _coordinator.PendingPaste;
        var text = pending.Partial.Length == 0 || pending.Text.Length == 0
            ? pending.Text + pending.Partial
            : $"{pending.Text} {pending.Partial}";
        text = text.Trim();
        Transcript.Show(text, IsListening && pending.Partial.Length > 0, DateTimeOffset.Now);
        if (SetProperty(ref _transcriptText, text, nameof(TranscriptText)))
        {
            OnPropertyChanged(nameof(HasTranscript));
            OnPropertyChanged(nameof(WordCountText));
            CopyTranscriptCommand.RaiseCanExecuteChanged();
            SaveTranscriptCommand.RaiseCanExecuteChanged();
            ClearTranscriptCommand.RaiseCanExecuteChanged();
        }
    }

    private void ClearTranscript()
    {
        _coordinator.ClearPendingPaste();
        Transcript.Restart();
        RefreshPendingPaste();
        ActionMessage = "The transcript was cleared.";
    }

    private async Task SaveTranscriptAsync()
    {
        // Speech continues while the dialog is open, so keep what the user saw.
        var text = string.Join(Environment.NewLine, Transcript.Lines.Select(line => line.Text));
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save transcript",
            FileName = $"RSTT transcript {DateTime.Now:yyyy-MM-dd HH-mm}.txt",
            DefaultExt = ".txt",
            Filter = "Text file (*.txt)|*.txt",
        };
        if (dialog.ShowDialog(System.Windows.Application.Current.MainWindow) != true)
        {
            return;
        }

        await File.WriteAllTextAsync(dialog.FileName, text + Environment.NewLine, Encoding.UTF8).ConfigureAwait(true);
        ActionMessage = $"The transcript was saved as {Path.GetFileName(dialog.FileName)}.";
    }

    private void ClearHistory()
    {
        PastedTexts.Clear();
        ClearHistoryCommand.RaiseCanExecuteChanged();
        ActionMessage = "The history was cleared.";
    }

    private void ToggleOverlayPreview()
    {
        IsOverlayPreviewing = !IsOverlayPreviewing;
        if (IsOverlayPreviewing)
        {
            IsCaptionOverlayEnabled = true;
        }
    }

    private void RefreshCaptionCollection()
    {
        var captions = _captionHistory.Snapshot();
        var finalCapacity = Math.Max(
            1,
            CaptionMaximumLines - (captions.CurrentPartial is null ? 0 : 1));
        var segments = captions.FinalSegments.TakeLast(finalCapacity).ToArray();
        if (!CaptionSegments.SequenceEqual(segments))
        {
            CaptionSegments.Clear();
            foreach (var segment in segments)
            {
                CaptionSegments.Add(segment);
            }
        }

        // A streaming model revises one text during the whole session. Only its end is
        // shown, because laying out hours of speech many times a second would be slow.
        var partial = captions.CurrentPartial?.Text ?? string.Empty;
        var current = SentenceSplitter.KeepLast(partial, CaptionMaximumLines);
        var stableLength = Math.Clamp(
            captions.StablePartialText.Length - (partial.Length - current.Length), 0, current.Length);
        var stable = partial.StartsWith(captions.StablePartialText, StringComparison.Ordinal)
            ? current[..stableLength]
            : SentenceSplitter.KeepLast(captions.StablePartialText, CaptionMaximumLines);
        if (_currentCaptionText != current || _stableCaptionText != stable)
        {
            _currentCaptionText = current;
            _stableCaptionText = stable;
            RaiseCaptionText();
        }
    }

    private void RaiseCaptionText()
    {
        OnPropertyChanged(nameof(CaptionStableText));
        OnPropertyChanged(nameof(CaptionLiveText));
        OnPropertyChanged(nameof(CurrentCaptionText));
        OnPropertyChanged(nameof(HasCurrentCaption));
    }
}
