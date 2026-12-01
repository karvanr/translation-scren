using System.Text;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

/// <summary>Result of comparing the latest OCR output with the committed and pending snapshots.</summary>
public enum LiveTextObservation
{
    /// <summary>The text and its position are effectively unchanged; no overlay refresh is needed.</summary>
    Unchanged,
    /// <summary>A new OCR result needs another observation before it is trusted.</summary>
    Pending,
    /// <summary>The same new result was observed enough times and may be translated and committed.</summary>
    Ready,
}

/// <summary>
/// Debounces OCR noise in live mode. A non-empty change must be seen twice; disappearance of previously
/// visible text must be seen three times so a transient empty OCR result does not erase the overlay.
/// </summary>
public sealed class LiveTextStabilizer
{
    private const int TextConfirmations = 2;
    private const int EmptyConfirmationsAfterText = 3;
    private const int PositionBucket = 3;

    private OcrBlock[] _committed = Array.Empty<OcrBlock>();
    private OcrBlock[]? _candidate;
    private int _candidateObservations;
    private bool _hasCommitted;

    public bool HasPendingObservation => _candidate is not null;

    public LiveTextObservation Observe(IReadOnlyList<OcrBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);

        if (_hasCommitted && SameSnapshot(_committed, blocks))
        {
            ClearCandidate();
            return LiveTextObservation.Unchanged;
        }

        if (_candidate is not null && SimilarObservation(_candidate, blocks))
        {
            _candidateObservations++;
        }
        else
        {
            _candidate = blocks.ToArray();
            _candidateObservations = 1;
        }

        int required = blocks.Count == 0 && _hasCommitted
            ? EmptyConfirmationsAfterText
            : TextConfirmations;

        // An initially empty region has nothing to flicker, so it can be committed immediately.
        if (!_hasCommitted && blocks.Count == 0)
            required = 1;

        return _candidateObservations >= required
            ? LiveTextObservation.Ready
            : LiveTextObservation.Pending;
    }

    /// <summary>Commit only after OCR and translation have both completed successfully.</summary>
    public void Commit(IReadOnlyList<OcrBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        _committed = blocks.ToArray();
        _hasCommitted = true;
        ClearCandidate();
    }

    public void Reset()
    {
        _committed = Array.Empty<OcrBlock>();
        _hasCommitted = false;
        ClearCandidate();
    }

    private void ClearCandidate()
    {
        _candidate = null;
        _candidateObservations = 0;
    }

    private static bool SameSnapshot(IReadOnlyList<OcrBlock> left, IReadOnlyList<OcrBlock> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(Normalize(left[i].Text), Normalize(right[i].Text), StringComparison.Ordinal))
                return false;

            var a = left[i].Rect;
            var b = right[i].Rect;
            if (Bucket(a.X) != Bucket(b.X) || Bucket(a.Y) != Bucket(b.Y)
                || Bucket(a.Width) != Bucket(b.Width) || Bucket(a.Height) != Bucket(b.Height))
                return false;
        }
        return true;
    }

    private static bool SimilarObservation(IReadOnlyList<OcrBlock> left, IReadOnlyList<OcrBlock> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            // Position is intentionally not part of candidate matching: a user may scroll while the
            // OCR is being confirmed. The committed snapshot still tracks geometry, so the overlay
            // is refreshed at the new position once the reading is stable.
            if (!OcrTextEquivalent(Normalize(a.Text), Normalize(b.Text)))
                return false;
        }
        return true;
    }

    private static bool OcrTextEquivalent(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;

        // One OCR character can fluctuate even in short UI labels. Confirmation on two reads
        // still lets a consistent real change through while rejecting alternating OCR noise.
        int shortest = Math.Min(left.Length, right.Length);
        if (shortest < 6) return false;

        int maxEdits = shortest < 24
            ? 1
            : Math.Max(1, (int)Math.Floor(Math.Max(left.Length, right.Length) * 0.025));
        if (Math.Abs(left.Length - right.Length) > maxEdits) return false;
        return LevenshteinDistanceAtMost(left, right, maxEdits);
    }

    private static bool LevenshteinDistanceAtMost(string left, string right, int limit)
    {
        if (Math.Abs(left.Length - right.Length) > limit) return false;
        if (left.Length > right.Length) (left, right) = (right, left);

        var previous = new int[left.Length + 1];
        var current = new int[left.Length + 1];
        for (int i = 0; i <= left.Length; i++) previous[i] = i;

        for (int row = 1; row <= right.Length; row++)
        {
            current[0] = row;
            int rowMinimum = current[0];
            char rightChar = right[row - 1];
            for (int col = 1; col <= left.Length; col++)
            {
                int cost = left[col - 1] == rightChar ? 0 : 1;
                current[col] = Math.Min(Math.Min(current[col - 1] + 1, previous[col] + 1), previous[col - 1] + cost);
                rowMinimum = Math.Min(rowMinimum, current[col]);
            }

            if (rowMinimum > limit) return false;
            (previous, current) = (current, previous);
        }

        return previous[left.Length] <= limit;
    }

    private static string Normalize(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length);
        bool previousWhitespace = false;
        foreach (char c in normalized)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!previousWhitespace) sb.Append(' ');
                previousWhitespace = true;
                continue;
            }

            previousWhitespace = false;
            sb.Append(c switch
            {
                '\u2018' or '\u2019' or '\u201A' or '\u201B' => '\'',
                '\u201C' or '\u201D' or '\u201E' or '\u201F' => '"',
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' => '-',
                _ => c,
            });
        }
        return sb.ToString().Trim().ToUpperInvariant();
    }

    private static int Bucket(int value) => (int)Math.Round(value / (double)PositionBucket, MidpointRounding.AwayFromZero);
}
