using ClipForge.Core.Editing;
using ClipForge.Core.Library;

namespace ClipForge.Tests;

public class ScreenshotMarkupTests
{
    private static Annotation Mark(AnnotationTool tool, double x0, double y0, double x1, double y1, double size = 0.005) =>
        new(tool, [new(x0, y0), new(x1, y1)], "FF0000", size);

    private static void Near(double expected, double actual) => Assert.Equal(expected, actual, 6);

    [Fact]
    public void AddMoveRemove()
    {
        var box = Mark(AnnotationTool.Box, 0.1, 0.1, 0.3, 0.3);
        var doc = ScreenshotDocument.Create(1920, 1080).Add(box);
        var moved = doc.Move(box.Id, 0.1, 0.2);
        Near(0.2, moved.Find(box.Id)!.Points[0].X);
        Near(0.3, moved.Find(box.Id)!.Points[0].Y);
        Assert.Empty(moved.Remove(box.Id).Marks);
        Assert.Same(doc, doc.Remove("missing"));
    }

    [Fact]
    public void FourQuarterTurnsGetBackToTheStart()
    {
        var arrow = Mark(AnnotationTool.Arrow, 0.1, 0.2, 0.7, 0.9);
        var doc = ScreenshotDocument.Create(1920, 1080).Add(arrow).CropTo(new CropRect(0.1, 0.1, 0.5, 0.6));
        var back = doc.Rotate(1).Rotate(1).Rotate(1).Rotate(1);
        Assert.Equal(doc.Width, back.Width);
        Assert.Equal(doc.Height, back.Height);
        Assert.Equal(0, back.Rotation);
        var (a, b) = (doc.Marks[0], back.Marks[0]);
        Near(a.Points[0].X, b.Points[0].X);
        Near(a.Points[^1].Y, b.Points[^1].Y);
        Near(a.Size, b.Size);
        Assert.Equal(doc.Rotate(-1).Width, doc.Rotate(3).Width);
    }

    [Fact]
    public void QuarterTurnSwapsSizeAndKeepsMarksOnTheSamePixels()
    {
        var doc = ScreenshotDocument.Create(1920, 1080).Add(Mark(AnnotationTool.Line, 0, 0, 0.5, 0.5, size: 0.01));
        var turned = doc.Rotate(1);
        Assert.Equal((1080, 1920), (turned.Width, turned.Height));
        // Top-left corner ends up top-right after a clockwise turn.
        Near(1, turned.Marks[0].Points[0].X);
        Near(0, turned.Marks[0].Points[0].Y);
        // Same pixel width: 0.01 × 1080 = 10.8 px before, size × 1920 after.
        Near(10.8, turned.Marks[0].Size * 1920);
    }

    [Fact]
    public void CropRemapsMarksAndDropsTheOnesOutside()
    {
        var inside = Mark(AnnotationTool.Box, 0.5, 0.5, 0.6, 0.6);
        var outside = Mark(AnnotationTool.Box, 0.01, 0.01, 0.05, 0.05);
        var doc = ScreenshotDocument.Create(1000, 1000).Add(inside).Add(outside);
        var cropped = doc.CropTo(new CropRect(0.25, 0.25, 0.5, 0.5));
        Assert.Equal((500, 500), (cropped.Width, cropped.Height));
        var kept = Assert.Single(cropped.Marks);
        Assert.Equal(inside.Id, kept.Id);
        Near(0.5, kept.Points[0].X);
        Near(inside.Size * 2, kept.Size);
        // A second crop composes with the first, in rotated-original space.
        var again = cropped.CropTo(new CropRect(0.5, 0, 0.5, 1));
        Near(0.5, again.Crop.Left);
        Near(0.25, again.Crop.Width);
    }

    [Fact]
    public void TinyCropIsIgnored()
    {
        var doc = ScreenshotDocument.Create(1000, 1000);
        Assert.Same(doc, doc.CropTo(new CropRect(0.5, 0.5, 0.001, 0.5)));
    }

    [Fact]
    public void HitTestFindsEachKindOfMark()
    {
        var line = Mark(AnnotationTool.Line, 0.1, 0.1, 0.4, 0.1);
        var box = Mark(AnnotationTool.Box, 0.5, 0.5, 0.7, 0.7);
        var ellipse = Mark(AnnotationTool.Ellipse, 0.1, 0.5, 0.3, 0.9);
        var blur = Mark(AnnotationTool.Blur, 0.8, 0.1, 0.95, 0.3);
        var text = new Annotation(AnnotationTool.Text, [new(0.5, 0.2)], "FFFFFF", 0.01, "hello");
        var pen = new Annotation(AnnotationTool.Pen, [new(0.6, 0.85), new(0.7, 0.9), new(0.8, 0.85)], "FFFFFF", 0.005);
        var doc = ScreenshotDocument.Create(1000, 1000).Add(line).Add(box).Add(ellipse).Add(blur).Add(text).Add(pen);

        Assert.Equal(line.Id, doc.HitTest(new(0.25, 0.102), 4));
        Assert.Equal(box.Id, doc.HitTest(new(0.6, 0.5), 4));
        Assert.Null(doc.HitTest(new(0.6, 0.6), 4)); // inside a box outline is not the box
        Assert.Equal(ellipse.Id, doc.HitTest(new(0.2, 0.5), 4));
        Assert.Null(doc.HitTest(new(0.2, 0.7), 4)); // ellipse centre
        Assert.Equal(blur.Id, doc.HitTest(new(0.9, 0.2), 4));
        Assert.Equal(text.Id, doc.HitTest(new(0.51, 0.21), 4));
        Assert.Equal(pen.Id, doc.HitTest(new(0.7, 0.9), 4));
        Assert.Null(doc.HitTest(new(0.95, 0.95), 4));
    }

    [Fact]
    public void HitTestPrefersTheTopMark()
    {
        var below = Mark(AnnotationTool.Blur, 0.1, 0.1, 0.5, 0.5);
        var above = Mark(AnnotationTool.Blur, 0.2, 0.2, 0.4, 0.4);
        var doc = ScreenshotDocument.Create(100, 100).Add(below).Add(above);
        Assert.Equal(above.Id, doc.HitTest(new(0.3, 0.3), 1));
    }

    [Fact]
    public void SnapAngleLandsOn45DegreeSteps()
    {
        var (x, y) = Annotation.SnapAngle((0, 0), (100, 8));
        Near(0, y);
        Assert.True(x > 99);
        (x, y) = Annotation.SnapAngle((0, 0), (50, 45));
        Near(x, y);
    }

    [Fact]
    public void EmptyMarks()
    {
        Assert.True(Mark(AnnotationTool.Box, 0.5, 0.5, 0.5005, 0.5).IsEmpty);
        Assert.False(Mark(AnnotationTool.Box, 0.5, 0.5, 0.6, 0.6).IsEmpty);
        Assert.True(new Annotation(AnnotationTool.Text, [new(0.5, 0.5)], "FFFFFF", 0.01, "  ").IsEmpty);
        Assert.True(new Annotation(AnnotationTool.Pen, [new(0.5, 0.5)], "FFFFFF", 0.01).IsEmpty);
    }

    [Fact]
    public void CopyPathNeverReusesAName()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("C:\\shots", "a (annotated).png"),
        };
        var path = Annotation.CopyPath(Path.Combine("C:\\shots", "a.png"), taken.Contains);
        Assert.Equal(Path.Combine("C:\\shots", "a (annotated) (2).png"), path);
        Assert.EndsWith("b (annotated).png", Annotation.CopyPath(Path.Combine("C:\\shots", "b"), _ => false));
    }

    [Fact]
    public void UndoStepsKeepTheirLabels()
    {
        var history = new EditHistory<ScreenshotDocument>(ScreenshotDocument.Create(100, 100), limit: 2);
        history.Do("arrow", history.Current.Add(Mark(AnnotationTool.Arrow, 0, 0, 1, 1)));
        history.Do("box", history.Current.Add(Mark(AnnotationTool.Box, 0, 0, 1, 1)));
        history.Do("blur", history.Current.Add(Mark(AnnotationTool.Blur, 0, 0, 1, 1)));
        Assert.Equal("blur", history.UndoLabel);
        Assert.True(history.Undo());
        Assert.True(history.Undo());
        Assert.False(history.Undo()); // capped at 2 steps
        Assert.Single(history.Current.Marks);
        Assert.Equal("box", history.RedoLabel);
    }

    [Fact]
    public void PixelateMakesUniformAverageBlocksAndLeavesTheRest()
    {
        const int w = 8, h = 4;
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var x = i / 4 % w;
            pixels[i] = (byte)(x * 10);          // blue varies across the row
            pixels[i + 1] = 100;
            pixels[i + 2] = (byte)(i / 4 / w);   // red = row number
            pixels[i + 3] = 255;
        }
        var before = (byte[])pixels.Clone();
        Pixelate.Apply(pixels, w, h, left: 0, top: 0, areaWidth: 4, areaHeight: 4, block: 2);

        // Block (0,0): blue 0,10 and red 0,1 → averages 5 and 0.5 (rounds to 1).
        Assert.Equal(5, pixels[0]);
        Assert.Equal(1, pixels[2]);
        Assert.Equal(pixels[0], pixels[4]);                  // right neighbour, same block
        Assert.Equal(pixels[0], pixels[w * 4]);              // pixel below, same block
        Assert.Equal(25, pixels[2 * 4]);                     // next block: blue 20,30
        Assert.Equal(before.AsSpan(4 * 4).ToArray().Take(16), pixels.AsSpan(4 * 4).ToArray().Take(16)); // x >= 4 untouched
    }

    [Fact]
    public void PixelateClipsAnAreaHangingOffTheEdge()
    {
        var pixels = Enumerable.Repeat((byte)7, 4 * 4 * 4).ToArray();
        Pixelate.Apply(pixels, 4, 4, left: 2, top: 2, areaWidth: 10, areaHeight: 10, block: 3);
        Assert.All(pixels, b => Assert.Equal(7, b));
        Assert.True(Pixelate.BlockFor(2160, 2) > Pixelate.BlockFor(1080, 2));
        Assert.True(Pixelate.BlockFor(1080, 3) > Pixelate.BlockFor(1080, 1));
    }
}
