using System.Diagnostics;
using RSTT.Core.Models;

namespace RSTT.Core.Transcription;

public sealed record CaptionHistorySnapshot(
    IReadOnlyList<CaptionSegment> FinalSegments,
    CaptionSegment? CurrentPartial,
    string StablePartialText = "");

/// <summary>Keeps bounded final segments and replaces, rather than appends, the current partial.</summary>
public sealed class CaptionHistory
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Queue<CaptionSegment> _finalSegments;
    private CaptionSegment? _currentPartial;
    private string _stablePartialText = string.Empty;
    private long _partialChangedAt;
    private long _nextId;

    public CaptionHistory(int capacity = 100)
    {
        _capacity = Math.Clamp(capacity, 5, 500);
        _finalSegments = new Queue<CaptionSegment>(_capacity);
    }

    public CaptionHistorySnapshot Apply(TranscriptUpdate update)
    {
        lock (_gate)
        {
            if (update.IsFinal && !string.IsNullOrWhiteSpace(update.FinalizedSegmentText))
            {
                _finalSegments.Enqueue(new CaptionSegment(
                    ++_nextId,
                    update.FinalizedSegmentText,
                    true,
                    DateTimeOffset.UtcNow,
                    update.Sequence,
                    update.SessionGenerationId));
                while (_finalSegments.Count > _capacity)
                {
                    _finalSegments.Dequeue();
                }

                ClearPartialUnsafe();
            }
            else if (!string.IsNullOrWhiteSpace(update.CurrentCaptionText))
            {
                // Streaming models keep one revisable text for the whole session, so
                // "stable" has to be decided per word: seen in two hypotheses in a row.
                _stablePartialText = WordBoundaries.CommonWords(
                    _currentPartial?.Text ?? string.Empty,
                    update.CurrentCaptionText);
                _partialChangedAt = Stopwatch.GetTimestamp();
                _currentPartial = new CaptionSegment(
                    _currentPartial?.Id ?? ++_nextId,
                    update.CurrentCaptionText,
                    false,
                    DateTimeOffset.UtcNow,
                    update.Sequence,
                    update.SessionGenerationId);
            }
            else
            {
                ClearPartialUnsafe();
            }

            return SnapshotUnsafe();
        }
    }

    public CaptionHistorySnapshot Snapshot()
    {
        lock (_gate)
        {
            return SnapshotUnsafe();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _finalSegments.Clear();
            ClearPartialUnsafe();
        }
    }

    public CaptionHistorySnapshot ClearPartial()
    {
        lock (_gate)
        {
            ClearPartialUnsafe();
            return SnapshotUnsafe();
        }
    }

    /// <summary>
    /// Treats the whole partial as stable once it has not changed for the given time.
    /// Returns whether that made more text stable.
    /// </summary>
    public bool SettlePartial(TimeSpan unchangedFor)
    {
        lock (_gate)
        {
            if (_currentPartial is not { } partial ||
                _stablePartialText.Length == partial.Text.Length ||
                Stopwatch.GetElapsedTime(_partialChangedAt) < unchangedFor)
            {
                return false;
            }

            _stablePartialText = partial.Text;
            return true;
        }
    }

    private void ClearPartialUnsafe()
    {
        _currentPartial = null;
        _stablePartialText = string.Empty;
    }

    private CaptionHistorySnapshot SnapshotUnsafe() =>
        new(_finalSegments.ToArray(), _currentPartial, _stablePartialText);
}
