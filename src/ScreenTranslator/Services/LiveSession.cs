using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using ScreenTranslator.Models;
using ScreenTranslator.Services.Translation;

namespace ScreenTranslator.Services;

/// <param name="Bold">The original text is set in a heavy weight.</param>
/// <param name="Busy">The surface under the text is a photo/pattern, so the overlay outlines the text instead of boxing it.</param>
/// <param name="StrokeRatio">Measured stem thickness / line height (diagnostics).</param>
public sealed record LiveBlock(OcrBlock Source, string Translation, Color Background, Color Foreground, bool Bold, bool Busy, double StrokeRatio);

public sealed record LiveFrame(Rectangle Region, IReadOnlyList<LiveBlock> Blocks, RegionPixels Pixels, TimeSpan OcrTime, TimeSpan TranslateTime, int NetworkRequests);

/// <summary>
/// Live mode: captures a screen region, ignores insignificant pixel noise, stabilizes OCR output,
/// translates only confirmed changes, and retains the previous overlay if OCR/translation fails.
/// </summary>
public sealed class LiveSession : IDisposable
{
    private readonly Func<Rectangle?> _regionProvider;
    private readonly OcrService _ocr;
    private readonly ITranslator _translator;
    private readonly string _targetLanguage;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _cts = new();
    private readonly LiveTextStabilizer _stabilizer = new();

    // These fields are owned by the loop thread. Public invalidation is posted through an atomic flag.
    private byte[]? _lastThumb;
    private Rectangle _lastRegion;
    private int _invalidateRequested = 1;
    private volatile bool _paused;
    private int _started;
    private int _disposed;

    public TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(700);

    /// <summary>How a region is captured; demos swap in a static image.</summary>
    public Func<Rectangle, Bitmap> CaptureProvider { get; set; } = ScreenCapture.Capture;

    public bool IsPaused
    {
        get => _paused;
        set
        {
            bool wasPaused = _paused;
            _paused = value;
            if (wasPaused && !value) Invalidate();
        }
    }

    public int FramesAnalyzed { get; private set; }
    public int NetworkRequests { get; private set; }

    /// <summary>Raised on the dispatcher thread with a fresh set of blocks (only when something changed).</summary>
    public event Action<LiveFrame>? FrameReady;

    /// <summary>Raised on the dispatcher thread when the tracked region moved/resized, or became unavailable (null).</summary>
    public event Action<Rectangle?>? RegionChanged;

    public event Action<Exception>? Error;

    public LiveSession(Func<Rectangle?> regionProvider, OcrService ocr, ITranslator translator, string targetLanguage, Dispatcher dispatcher)
    {
        _regionProvider = regionProvider ?? throw new ArgumentNullException(nameof(regionProvider));
        _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
        _translator = translator ?? throw new ArgumentNullException(nameof(translator));
        _targetLanguage = targetLanguage ?? throw new ArgumentNullException(nameof(targetLanguage));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(LiveSession));
        if (Interlocked.Exchange(ref _started, 1) == 0)
            _ = Task.Run(LoopAsync);
    }

    /// <summary>Force the next tick to re-run OCR and rebuild the overlay (e.g. after resume).</summary>
    public void Invalidate() => Interlocked.Exchange(ref _invalidateRequested, 1);

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            long tickStart = Stopwatch.GetTimestamp();
            try
            {
                if (!_paused)
                    await TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _ = _dispatcher.InvokeAsync(() => Error?.Invoke(ex));
                try { await Task.Delay(1500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }

            TimeSpan spent = Stopwatch.GetElapsedTime(tickStart);
            TimeSpan wait = Interval - spent;
            if (wait > TimeSpan.Zero)
            {
                try { await Task.Delay(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _invalidateRequested, 0) != 0)
        {
            _lastThumb = null;
            _stabilizer.Reset();
        }

        Rectangle? region = _regionProvider();
        if (region is null || region.Value.Width < 8 || region.Value.Height < 8)
        {
            if (_lastRegion != Rectangle.Empty)
            {
                _lastRegion = Rectangle.Empty;
                _lastThumb = null;
                _stabilizer.Reset();
                _ = _dispatcher.InvokeAsync(() => RegionChanged?.Invoke(null));
            }
            return;
        }

        Rectangle r = region.Value;
        if (r != _lastRegion)
        {
            _lastRegion = r;
            _lastThumb = null;
            _stabilizer.Reset();
            _ = _dispatcher.InvokeAsync(() => RegionChanged?.Invoke(r));
        }

        using Bitmap bitmap = CaptureProvider(r);
        byte[] thumb = Thumbnail(bitmap);

        // A pending candidate deliberately keeps the previous thumbnail uncommitted, so the same
        // pixels are OCR'd again on the next tick to confirm the reading.
        bool mustConfirm = _stabilizer.HasPendingObservation;
        if (_lastThumb is not null && !mustConfirm && !Changed(_lastThumb, thumb))
            return;

        FramesAnalyzed++;
        OcrPage page = await _ocr.RecognizeAsync(bitmap, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_paused) return;

        List<OcrBlock> blocks = TextLayout.GroupBlocks(page.Lines)
            .Where(b => TextLayout.IsTranslatable(b.Text))
            .ToList();

        LiveTextObservation observation = _stabilizer.Observe(blocks);
        if (observation == LiveTextObservation.Unchanged)
        {
            _lastThumb = thumb;
            return;
        }
        if (observation == LiveTextObservation.Pending)
            return;

        // Do not commit the signature or thumbnail until the complete translation succeeds.
        // This allows the next tick to retry after a network error instead of getting stuck.
        Stopwatch sw = Stopwatch.StartNew();
        int requestsBefore = NetworkRequests;
        IReadOnlyList<TranslationResult> translations = blocks.Count == 0
            ? Array.Empty<TranslationResult>()
            : await _translator.TranslateManyAsync(blocks.Select(b => b.Text).ToList(), _targetLanguage, ct).ConfigureAwait(false);
        if (translations.Count != blocks.Count)
            throw new InvalidOperationException($"Translator returned {translations.Count} results for {blocks.Count} OCR blocks.");
        if (translations.Any(t => string.IsNullOrWhiteSpace(t.Text)))
            throw new InvalidOperationException("Translator returned an empty result for one or more OCR blocks.");
        if (translations.Any(t => !t.FromCache)) NetworkRequests++;
        sw.Stop();
        ct.ThrowIfCancellationRequested();
        if (_paused) return;

        var pixels = new RegionPixels(bitmap);
        var live = new List<LiveBlock>(blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            TranslationResult t = translations[i];
            if (string.IsNullOrWhiteSpace(t.Text)) continue;
            if (string.Equals(t.Text, blocks[i].Text, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsTargetLanguage(t.SourceLanguage, _targetLanguage)) continue;

            var (bg, fg) = pixels.Colors(blocks[i].Rect);
            double stroke = pixels.StrokeRatio(blocks[i].Rect, blocks[i].LineCount, bg, fg);
            live.Add(new LiveBlock(blocks[i], t.Text, bg, fg, stroke >= BoldStrokeRatio, pixels.IsBusy(blocks[i].Rect), stroke));
        }

        _stabilizer.Commit(blocks);
        _lastThumb = thumb;

        var frame = new LiveFrame(r, live, pixels, page.Elapsed, sw.Elapsed, NetworkRequests - requestsBefore);
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (!_paused && Volatile.Read(ref _disposed) == 0)
                FrameReady?.Invoke(frame);
        });
    }

    private static bool IsTargetLanguage(string? sourceLanguage, string targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(sourceLanguage) || string.IsNullOrWhiteSpace(targetLanguage)) return false;
        static string PrimaryTag(string tag) => tag.Split('-', '_')[0];
        return string.Equals(PrimaryTag(sourceLanguage), PrimaryTag(targetLanguage), StringComparison.OrdinalIgnoreCase);
    }

    // ---- change detection ---------------------------------------------

    private const int ThumbSize = 96;

    private static byte[] Thumbnail(Bitmap src)
    {
        using var small = new Bitmap(ThumbSize, ThumbSize, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(src, new Rectangle(0, 0, ThumbSize, ThumbSize), new Rectangle(0, 0, src.Width, src.Height), GraphicsUnit.Pixel);
        }

        var data = small.LockBits(new Rectangle(0, 0, ThumbSize, ThumbSize), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var raw = new byte[data.Stride * ThumbSize];
            Marshal.Copy(data.Scan0, raw, 0, raw.Length);

            var gray = new byte[ThumbSize * ThumbSize];
            for (int y = 0; y < ThumbSize; y++)
                for (int x = 0; x < ThumbSize; x++)
                {
                    int o = y * data.Stride + x * 4;
                    gray[y * ThumbSize + x] = (byte)((raw[o] * 114 + raw[o + 1] * 587 + raw[o + 2] * 299) / 1000);
                }
            return gray;
        }
        finally { small.UnlockBits(data); }
    }

    private static bool Changed(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return true;

        int differing = 0;
        for (int i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > 16) differing++;

        // A higher-resolution thumbnail catches small text edits; OCR stabilisation filters caret/animation noise.
        return differing > Math.Max(10, a.Length / 500);
    }

    /// <summary>Stem thickness / line height above which the original is treated as bold.</summary>
    private const double BoldStrokeRatio = 0.095;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _cts.Dispose();
    }
}
