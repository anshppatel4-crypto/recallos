using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using RecallOS.Core.Abstractions;
using RecallOS.Core.Common;
using RecallOS.Core.Intelligence;
using RecallOS.Core.Ocr;
using RecallOS.Core.Models;
using RecallOS.Core.Pipeline;
using RecallOS.Core.Privacy;
using RecallOS.Core.Sharing;
using RecallOS.Core.Storage;
using RecallOS.Core.Tests.Fakes;
using Xunit;

namespace RecallOS.Core.Tests;

/// <summary>
/// The explicit-image filter: what it drops, what it keeps, and that a dropped frame leaves
/// nothing behind.
/// </summary>
/// <remarks>
/// No explicit picture is used or kept anywhere in this suite. The classifier is replaced by
/// a fake that "recognises" a stand-in: a patch of noisy, skin-coloured pixels. That tests
/// everything around the model -- where it looks, what it does with the answer, what
/// reaches the disk -- which is the part this codebase owns. The real model is checked
/// separately, on harmless pictures only.
/// </remarks>
public sealed class ImageSafetyTests : IAsyncLifetime
{
    private static readonly Color Skin = Color.FromArgb(224, 172, 150);
    private static readonly Color Blue = Color.FromArgb(70, 110, 200);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "recallos-tests", Guid.NewGuid().ToString("N"));
    private RecallPaths _paths = null!;
    private SqliteConnectionFactory _factory = null!;
    private FrameRepository _repository = null!;
    private SqliteSettingsStore _settings = null!;
    private FakeScreen _screen = null!;
    private FakeClassifier _classifier = null!;
    private ImageSafetyFilter _filter = null!;
    private CapturePipeline _pipeline = null!;

    public async Task InitializeAsync()
    {
        _paths = new RecallPaths(_root).EnsureCreated();
        _factory = new SqliteConnectionFactory(_paths);
        await new DatabaseBootstrapper(_factory).InitializeAsync();
        _repository = new FrameRepository(_factory);
        _settings = new SqliteSettingsStore(_factory);
        await _settings.LoadAsync();

        _screen = new FakeScreen();
        _classifier = new FakeClassifier();
        _filter = new ImageSafetyFilter(_classifier);
        _pipeline = new CapturePipeline(_screen, _repository, new FrameFileStore(_paths), _settings, imageSafety: _filter);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        return Task.CompletedTask;
    }

    // ---- the capture pipeline ---------------------------------------------------------------

    [Fact]
    public async Task AnExplicitFrameIsDroppedAndLeavesNothingOnDisk()
    {
        _screen.Picture = () => Page(withPatch: Skin);

        var outcome = await _pipeline.CaptureAsync(CaptureRequest.Manual());

        Assert.True(outcome.WasSkipped);
        Assert.Equal(CaptureSkipReason.PossiblyExplicit, outcome.SkipReason);
        Assert.Equal(0, (await _repository.GetStatisticsAsync()).FrameCount);
        Assert.Empty(Directory.EnumerateFiles(_paths.Frames, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(_paths.Thumbnails, "*", SearchOption.AllDirectories));
        Assert.Equal(1, _filter.FramesDropped);
    }

    [Fact]
    public async Task AnOrdinaryFrameIsKept()
    {
        _screen.Picture = () => Page(withPatch: null);

        var outcome = await _pipeline.CaptureAsync(CaptureRequest.Manual());

        Assert.True(outcome.WasStored);
        Assert.Equal(1, _filter.FramesChecked);
        Assert.Equal(0, _filter.FramesDropped);
    }

    [Fact]
    public async Task EvenAManualCaptureIsDropped()
    {
        // A manual capture is never skipped for being unchanged; this rule is stricter.
        _screen.Picture = () => Page(withPatch: Skin);

        Assert.Equal(CaptureSkipReason.PossiblyExplicit, (await _pipeline.CaptureAsync(CaptureRequest.Manual())).SkipReason);
    }

    [Fact]
    public async Task TurningTheFilterOffSkipsTheCheck()
    {
        await ConfigureAsync(s => s.FilterExplicitImages = false);
        _screen.Picture = () => Page(withPatch: Skin);

        Assert.True((await _pipeline.CaptureAsync(CaptureRequest.Manual())).WasStored);
        Assert.Equal(0, _classifier.Calls);
    }

    [Fact]
    public async Task AFailedCheckKeepsTheFrameAndIsCounted()
    {
        _classifier.Throw = true;
        _screen.Picture = () => Page(withPatch: Skin);

        Assert.True((await _pipeline.CaptureAsync(CaptureRequest.Manual())).WasStored);
        Assert.Equal(1, _filter.CheckFailures);
    }

    [Fact]
    public async Task AMissingModelKeepsTheFrameAndSaysSo()
    {
        _classifier.Available = false;
        _screen.Picture = () => Page(withPatch: Skin);

        Assert.True((await _pipeline.CaptureAsync(CaptureRequest.Manual())).WasStored);
        Assert.False(_filter.IsAvailable);
        Assert.Equal(0, _classifier.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheFamilyEditionKeepsNothingItCouldNotCheck(bool missing)
    {
        await ConfigureAsync(s => s.Edition = Edition.Family);
        _classifier.Available = !missing;
        _classifier.Throw = true;
        _screen.Picture = () => Page(withPatch: Skin);

        Assert.False((await _pipeline.CaptureAsync(CaptureRequest.Manual())).WasStored);
    }

    [Fact]
    public async Task AStillScreenIsNotCheckedEveryTick()
    {
        await ConfigureAsync(s => s.SkipUnchangedFrames = true);
        _screen.Picture = () => Page(withPatch: null);

        await _pipeline.CaptureAsync(Auto());
        var calls = _classifier.Calls;
        var second = await _pipeline.CaptureAsync(Auto());

        Assert.Equal(CaptureSkipReason.ScreenUnchanged, second.SkipReason);
        Assert.Equal(calls, _classifier.Calls);
    }

    [Fact]
    public async Task ADroppedPictureIsCheckedAgainNotWavedThroughAsUnchanged()
    {
        // The unchanged-screen test compares against the last frame *kept*, so a dropped
        // picture is looked at again each tick and the drop count stays true. (A screen too
        // close to the last kept frame is skipped before the check -- also safe, since a
        // skipped frame is never written. A full-screen picture here keeps the two apart.)
        await ConfigureAsync(s => s.SkipUnchangedFrames = true);
        _screen.Picture = () => Page(withPatch: null);
        await _pipeline.CaptureAsync(Auto());

        _screen.Picture = () => Noise(1600, 900, Skin, seed: 7);
        Assert.Equal(CaptureSkipReason.PossiblyExplicit, (await _pipeline.CaptureAsync(Auto())).SkipReason);
        Assert.Equal(CaptureSkipReason.PossiblyExplicit, (await _pipeline.CaptureAsync(Auto())).SkipReason);
        Assert.Equal(1, (await _repository.GetStatisticsAsync()).FrameCount);
    }

    // ---- what the filter looks at -----------------------------------------------------------

    [Fact]
    public void ASmallPictureOnABigPageIsFoundByCroppingItOut()
    {
        using var page = Page(withPatch: Skin);

        // Seen whole, the patch is a sliver of the frame and the stand-in model shrugs.
        Assert.True(_classifier.ScoreExplicit(page) < 0.5f);

        var verdict = _filter.Check(page, 0.5);
        Assert.True(verdict.IsExplicit);
    }

    [Fact]
    public void AMiddlingScoreNeedsSkinTones()
    {
        // Abstract art -- Windows' own wallpapers among it -- can score in the middle band.
        _classifier.Fixed = 0.6f;

        using var blue = Page(withPatch: Blue);
        using var skin = Page(withPatch: Skin);

        Assert.False(_filter.Check(blue, 0.5).IsExplicit);
        Assert.True(_filter.Check(skin, 0.5).IsExplicit);
    }

    [Fact]
    public void ASureScoreDropsWhateverTheColours()
    {
        _classifier.Fixed = 0.9f;
        using var blue = Page(withPatch: Blue);

        Assert.True(_filter.Check(blue, 0.5).IsExplicit);
    }

    [Fact]
    public void ARaisedThresholdRaisesTheSureLineToo()
    {
        _classifier.Fixed = 0.9f;
        using var skin = Page(withPatch: Skin);

        Assert.False(_filter.Check(skin, 0.95).IsExplicit);
    }

    [Fact]
    public void APhotoOnAFlatPageIsFound()
    {
        using var page = Page(withPatch: Blue);

        var region = Assert.Single(PhotoRegions.Find(page));

        // The patch is at (900, 300), 320 x 220. Found to within a cell or so.
        Assert.InRange(region.Left, 880, 912);
        Assert.InRange(region.Top, 280, 312);
        Assert.InRange(region.Right, 1210, 1240);
        Assert.InRange(region.Bottom, 510, 540);
    }

    [Fact]
    public void APageOfTextHasNoPhotos()
    {
        using var page = new Bitmap(1600, 900, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var small = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
            using var big = new Font("Segoe UI", 28, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("A heading in large bold type", big, Brushes.Black, 40, 20);
            for (var line = 0; line < 46; line++)
            {
                g.DrawString(
                    "Dense body text, the kind every document and chat is full of: 0123456789 — !?;:'\" ".PadRight(180, 'x'),
                    small,
                    line % 3 == 0 ? Brushes.DarkBlue : Brushes.Black,
                    40,
                    80 + (line * 17));
            }
        }

        Assert.Empty(PhotoRegions.Find(page));
    }

    [Fact]
    public void SkinTonesAreMeasuredAcrossLightAndDarkSkin()
    {
        foreach (var tone in new[] { Color.FromArgb(241, 194, 167), Color.FromArgb(198, 134, 103), Color.FromArgb(141, 85, 54), Color.FromArgb(92, 56, 38) })
        {
            using var picture = Noise(300, 300, tone, seed: 3);
            Assert.True(SkinTones.Measure(picture) > 0.5, $"{tone} should read as skin");
        }

        using var sky = Noise(300, 300, Blue, seed: 3);
        Assert.True(SkinTones.Measure(sky) < 0.05);
    }

    // ---- the real model's plumbing ---------------------------------------------------------

    [Fact]
    public void PreparationFillsTheModelsSquareInRgbFromMinusOneToOne()
    {
        using var red = new Bitmap(500, 500, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(red))
        {
            g.Clear(Color.Red);
        }

        var t = OnnxImageSafetyClassifier.Prepare(red);
        const int plane = OnnxImageSafetyClassifier.Side * OnnxImageSafetyClassifier.Side;

        Assert.Equal(3 * plane, t.Length);
        Assert.Equal(1f, t[plane / 2], 2);
        Assert.Equal(-1f, t[plane + (plane / 2)], 2);
        Assert.Equal(-1f, t[(2 * plane) + (plane / 2)], 2);
    }

    [Fact]
    public void AWideFrameIsFittedNotCropped()
    {
        using var wide = new Bitmap(1600, 400, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(wide))
        {
            g.Clear(Color.White);
        }

        var t = OnnxImageSafetyClassifier.Prepare(wide);
        const int side = OnnxImageSafetyClassifier.Side;

        // Grey bars above and below; the picture, edge to edge, in the middle.
        Assert.Equal(0f, t[5 * side + (side / 2)], 1);
        Assert.Equal(1f, t[(side / 2 * side) + 2], 1);
        Assert.Equal(1f, t[(side / 2 * side) + side - 3], 1);
    }

    [Fact]
    public void SoftmaxPicksTheExplicitIndex()
    {
        Assert.Equal(0.5f, OnnxImageSafetyClassifier.Softmax([1f, 1f], 0), 3);
        Assert.True(OnnxImageSafetyClassifier.Softmax([4f, -2f], 0) > 0.99f);
        Assert.True(OnnxImageSafetyClassifier.Softmax([-2f, 4f], 0) < 0.01f);
    }

    [Fact]
    public void WithoutItsModelTheClassifierSaysItCannotRun()
    {
        using var classifier = new OnnxImageSafetyClassifier(Path.Combine(_root, "missing.onnx"));
        Assert.False(classifier.IsAvailable);
    }

    [Fact]
    public void TheRealModelPassesOrdinaryScreens()
    {
        // Runs where the converted model exists (after build/convert-safety-model.py); the
        // file is a build output and is not in the repository.
        var model = FindModel();
        if (model is null)
        {
            return;
        }

        using var classifier = new OnnxImageSafetyClassifier(model);
        var filter = new ImageSafetyFilter(classifier);

        using var text = Page(withPatch: null);
        using var photo = Page(withPatch: Blue);

        Assert.True(classifier.IsAvailable);
        Assert.False(filter.Check(text, 0.5).IsExplicit);
        Assert.False(filter.Check(photo, 0.5).IsExplicit);
        Assert.True(classifier.ScoreExplicit(text) < 0.3f);
    }

    // ---- shared projects -------------------------------------------------------------------

    [Fact]
    public async Task ReceivedScreensAreHeldToTheSameRule()
    {
        await using var sender = await ScratchStore.CreateAsync();
        await using var receiver = await ScratchStore.CreateAsync();

        var at = new DateTimeOffset(2026, 10, 5, 10, 0, 0, TimeSpan.Zero);
        var ids = new List<long>();
        for (var i = 0; i < 2; i++)
        {
            ids.Add((await sender.AddAsync(at.AddMinutes(i), "winword", "Notes.docx", $"observation {i}")).Id);
        }

        var project = await sender.Memory.SaveProjectMemoryAsync("Notes", "notes", ids);
        var path = Path.Combine(sender.Root, "notes" + VaultFile.Extension);
        var code = await new VaultSharingService(sender.Frames, sender.Memory, sender.Files, sender.Settings, new TextChunker(), new HeuristicIntentClassifier())
            .ExportToFileAsync(project.Id, "Sam", path);

        var flagAll = new FakeClassifier { Fixed = 0.99f };
        var service = new VaultSharingService(
            receiver.Frames, receiver.Memory, receiver.Files, receiver.Settings, new TextChunker(), new HeuristicIntentClassifier(),
            imageSafety: new ImageSafetyFilter(flagAll));

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportFromFileAsync(path, code));
        Assert.Contains("explicit", failure.Message);
        Assert.Equal(0, (await receiver.Frames.GetStatisticsAsync()).FrameCount);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private async Task ConfigureAsync(Action<RecallSettings> configure)
    {
        var settings = _settings.Current.Clone();
        configure(settings);
        await _settings.SaveAsync(settings);
    }

    private static CaptureRequest Auto() => new() { Origin = CaptureOrigin.Automatic, SkipIfUnchanged = true };

    /// <summary>A flat page with some text and, optionally, a noisy "photo" patch.</summary>
    private static Bitmap Page(Color? withPatch)
    {
        var page = new Bitmap(1600, 900, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.FromArgb(240, 242, 245));
            g.FillRectangle(Brushes.White, 0, 0, 320, 900);
            using var font = new Font("Segoe UI", 16, GraphicsUnit.Pixel);
            for (var i = 0; i < 12; i++)
            {
                g.DrawString($"Message {i}: see you on Sunday, the usual place", font, Brushes.Black, 360, 40 + (i * 60));
            }

            if (withPatch is { } colour)
            {
                using var patch = Noise(320, 220, colour, seed: 7);
                g.DrawImageUnscaled(patch, 900, 300);
            }
        }

        return page;
    }

    private static Bitmap Noise(int width, int height, Color around, int seed)
    {
        var random = new Random(seed);
        var picture = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                int Jitter(int v) => Math.Clamp(v + random.Next(-10, 11), 0, 255);
                picture.SetPixel(x, y, Color.FromArgb(Jitter(around.R), Jitter(around.G), Jitter(around.B)));
            }
        }

        return picture;
    }

    private static string? FindModel()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "artifacts", "models", OnnxImageSafetyClassifier.ModelFileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Stands in for the model: "explicit" when most of the picture is the skin-coloured
    /// stand-in patch, or a fixed score when told to.
    /// </summary>
    private sealed class FakeClassifier : IImageSafetyClassifier
    {
        private int _calls;

        public bool Available { get; set; } = true;

        public bool Throw { get; set; }

        public float? Fixed { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public bool IsAvailable => Available;

        public float ScoreExplicit(Bitmap picture)
        {
            Interlocked.Increment(ref _calls);
            if (Throw)
            {
                throw new InvalidOperationException("the model went away");
            }

            return Fixed ?? (SkinTones.Measure(picture) >= 0.5 ? 0.97f : 0.04f);
        }
    }
}
