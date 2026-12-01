using System.Drawing;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LiveTextStabilizerTests
{
    [Fact]
    public void FirstNonEmptySnapshotRequiresTwoConsistentObservations()
    {
        var stabilizer = new LiveTextStabilizer();
        var blocks = Blocks("A stable line of English text.");

        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(blocks));
        Assert.Equal(LiveTextObservation.Ready, stabilizer.Observe(blocks));
    }

    [Fact]
    public void CommittedSnapshotIsIgnoredUntilTextOrPositionChanges()
    {
        var stabilizer = new LiveTextStabilizer();
        var blocks = Blocks("A stable line of English text.");
        stabilizer.Observe(blocks);
        stabilizer.Observe(blocks);
        stabilizer.Commit(blocks);

        Assert.Equal(LiveTextObservation.Unchanged, stabilizer.Observe(Blocks("A stable line of English text.", x: 21, y: 31)));
    }

    [Fact]
    public void ChangedTextMustBeConfirmedBeforeItIsReady()
    {
        var stabilizer = new LiveTextStabilizer();
        var original = Blocks("A stable line of English text.");
        stabilizer.Observe(original);
        stabilizer.Observe(original);
        stabilizer.Commit(original);

        var changed = Blocks("A different line of English text.");
        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(changed));
        Assert.Equal(LiveTextObservation.Ready, stabilizer.Observe(changed));
    }

    [Fact]
    public void SimilarOcrReadsAreTreatedAsTheSameCandidate()
    {
        var stabilizer = new LiveTextStabilizer();
        var first = Blocks("This is a reasonably long sentence that OCR may read with one character error.");
        var second = Blocks("This is a reasonably long sentence that OCR may read with one characte error.");

        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(first));
        Assert.Equal(LiveTextObservation.Ready, stabilizer.Observe(second));
    }

    [Fact]
    public void PositionChangesAreConfirmedWithoutBlockingScrollingContent()
    {
        var stabilizer = new LiveTextStabilizer();
        var first = Blocks("A stable line of English text.");
        stabilizer.Observe(first);
        stabilizer.Observe(first);
        stabilizer.Commit(first);

        var moved = Blocks("A stable line of English text.", x: 45, y: 70);
        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(moved));
        Assert.Equal(LiveTextObservation.Ready, stabilizer.Observe(moved));
    }

    [Fact]
    public void AlternatingOneCharacterOcrNoiseDoesNotReplaceCommittedText()
    {
        var stabilizer = new LiveTextStabilizer();
        var original = Blocks("A stable line of English text.");
        stabilizer.Observe(original);
        stabilizer.Observe(original);
        stabilizer.Commit(original);

        var noisy = Blocks("A stable line of English texf.");
        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(noisy));
        Assert.Equal(LiveTextObservation.Unchanged, stabilizer.Observe(original));
    }

    [Fact]
    public void TemporaryEmptyOcrOutputDoesNotClearCommittedTextImmediately()
    {
        var stabilizer = new LiveTextStabilizer();
        var text = Blocks("A stable line of English text.");
        stabilizer.Observe(text);
        stabilizer.Observe(text);
        stabilizer.Commit(text);

        var empty = Array.Empty<OcrBlock>();
        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(empty));
        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(empty));
        Assert.Equal(LiveTextObservation.Ready, stabilizer.Observe(empty));
    }

    [Fact]
    public void ArabicScriptIsNotFilteredOutBeforeTranslation()
    {
        Assert.True(TextLayout.IsTranslatable("مرحبا بالعالم"));
        Assert.True(TextLayout.IsTranslatable("سلام دنیا"));
        Assert.False(TextLayout.IsTranslatable("12345 -> %"));
    }

    [Fact]
    public void ResetAllowsSameTextToBeRenderedAgainAfterResumeOrRegionChange()
    {
        var stabilizer = new LiveTextStabilizer();
        var blocks = Blocks("A stable line of English text.");
        stabilizer.Observe(blocks);
        stabilizer.Observe(blocks);
        stabilizer.Commit(blocks);
        stabilizer.Reset();

        Assert.Equal(LiveTextObservation.Pending, stabilizer.Observe(blocks));
        Assert.Equal(LiveTextObservation.Ready, stabilizer.Observe(blocks));
    }

    private static OcrBlock[] Blocks(string text, int x = 20, int y = 30)
        => [new OcrBlock(text, new Rectangle(x, y, 240, 24), 1, 24)];
}
