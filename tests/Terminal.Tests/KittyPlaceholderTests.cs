using System.Windows.Media;
using System.Windows.Media.Imaging;

using Terminal.Buffer;
using Terminal.Rendering;

namespace Terminal.Tests;

/// <summary>
/// Kitty の Unicode placeholder（U+10EEEE）で置く画像。Claude Code の全画面表示は画像の縮小表示をこの形で送る。
/// 対応する前は、画像が届いたときのカーソル位置（入力欄）に描かれ、目印は文字化けした四角で出ていた（2026-12-27）。
/// </summary>
public sealed class KittyPlaceholderTests
{
    private const string P = "\U0010EEEE";
    private const string D0 = "\u0305", D1 = "\u030D", D2 = "\u030E";
    // 2×2 画素：上が赤・緑、下が青・白（RGBA）。
    private static readonly string Pixels = Convert.ToBase64String(
        [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255]);

    private static string Transmit(string id, string extra = "") =>
        $"\u001b_Ga=T,U=1,q=2,f=32,s=2,v=2,i={id},c=4,r=2{extra};{Pixels}\u001b\\";

    /// <summary>ID 0x010203 の 4×2 の目印を、行の結合文字だけ（桁は左から引き継ぐ）で書く。</summary>
    private const string Cells = "\u001b[38;2;1;2;3m" + P + D0 + P + P + P + "\r\n" + P + D1 + P + P + P + "\u001b[39m";
    private const string Id = "66051";

    private static TerminalImage[] ImagesOn(AnsiTerminalBuffer buffer, int line) =>
        buffer.CreateRenderSnapshot(showCursor: false).Lines is { } lines && line < lines.Length ? lines[line].Images ?? [] : [];

    private static AnsiTerminalBuffer With(string text, short rows = 10)
    {
        var buffer = new AnsiTerminalBuffer(40, rows);
        buffer.Process(text);
        return buffer;
    }

    [Fact]
    public void TheImageIsDrawnWhereThePlaceholdersAreNotWhereItArrived()
    {
        AnsiTerminalBuffer buffer = With("\u001b[8;1H" + Transmit(Id) + "\u001b[2;1Hab" + Cells + "|");

        Assert.Empty(ImagesOn(buffer, 7));
        TerminalImage top = Assert.Single(ImagesOn(buffer, 1));
        Assert.Equal((2, 4, new TerminalImageTile(0, 0, 4, 2)), (top.Column, top.WidthCells, top.Tile!.Value));
        TerminalImage bottom = Assert.Single(ImagesOn(buffer, 2));
        Assert.Equal((0, 4, new TerminalImageTile(0, 1, 4, 2)), (bottom.Column, bottom.WidthCells, bottom.Tile!.Value));
        // 目印は文字としては見せない（写し・検索・描画のどれでも空白）。桁は 1 マスずつ進む。
        Assert.Equal("ab", buffer.GetScreenLineText(1).TrimEnd());
        Assert.Equal("    |", buffer.GetScreenLineText(2).TrimEnd());
        Assert.DoesNotContain(P, string.Concat(
            buffer.CreateRenderSnapshot(showCursor: false).Lines.SelectMany(line => line.Segments).Select(s => s.Text)));
    }

    [Fact]
    public void AnImageThatArrivesAfterItsPlaceholdersAppearsAndMovesWithTheText()
    {
        AnsiTerminalBuffer buffer = With(Cells);
        Assert.Empty(ImagesOn(buffer, 0));

        buffer.Process(Transmit(Id));
        Assert.Single(ImagesOn(buffer, 0));

        // スクロールバックへ流れても付いていき、後から差し替えた大きさも効く。
        buffer.Process("\u001b[10;1H\n\n\n");
        Assert.Single(ImagesOn(buffer, 0));
        buffer.Process($"\u001b_Ga=p,U=1,q=2,i={Id},c=8,r=2\u001b\\");
        Assert.Equal(8, Assert.Single(ImagesOn(buffer, 0)).Tile!.Value.Columns);

        // 文字で上書きすれば消える。
        AnsiTerminalBuffer overwritten = With(Transmit(Id) + Cells + "\u001b[1;1Hxxxx");
        Assert.Empty(ImagesOn(overwritten, 0));
        Assert.Single(ImagesOn(overwritten, 1));
    }

    [Fact]
    public void DeletingKeepsTheDataUntilTheUppercaseForm()
    {
        AnsiTerminalBuffer buffer = With(Transmit(Id) + Cells);

        // d=a は「画面に見えている配置」だけ。仮想配置は画面上の位置を持たないので残る。
        buffer.Process("\u001b_Ga=d,d=a,q=2\u001b\\");
        Assert.Single(ImagesOn(buffer, 0));

        buffer.Process($"\u001b_Ga=d,d=i,i={Id},q=2\u001b\\");
        Assert.Empty(ImagesOn(buffer, 0));
        buffer.Process($"\u001b_Ga=p,U=1,q=2,i={Id},c=4,r=2\u001b\\");
        Assert.Single(ImagesOn(buffer, 0));

        buffer.Process($"\u001b_Ga=d,d=I,i={Id},q=2\u001b\\");
        buffer.Process($"\u001b_Ga=p,U=1,q=2,i={Id},c=4,r=2\u001b\\");
        Assert.Empty(ImagesOn(buffer, 0));
    }

    [Fact]
    public void IdsComeFromThePaletteIndexAndTheThirdDiacritic()
    {
        // 仕様の例：38;5;42 と 3 つ目の結合文字 2 で ID 42 + (2 << 24)。
        AnsiTerminalBuffer buffer = With(Transmit("33554474") + Transmit("42", ",p=7") +
            "\u001b[38;5;42m" + P + D0 + D1 + D2 + P + D0 + D2 + "\r\n" + P + D0 + D0 + "\r\n\u001b[38;5;3m" + P + D0 + D0);

        Assert.Equal(new TerminalImageTile(1, 0, 4, 2), Assert.Single(ImagesOn(buffer, 0)).Tile);
        Assert.Equal(2, ImagesOn(buffer, 0)[0].WidthCells);
        Assert.Single(ImagesOn(buffer, 1));
        Assert.Empty(ImagesOn(buffer, 2));

        // 32 ビットの上の端（符号付きの int に入らない ID）。
        AnsiTerminalBuffer large = With(Transmit("4278190081") + "\u001b[38;2;0;0;1m" + P + D0 + D0 + "\uA8E5");
        Assert.Single(ImagesOn(large, 0));
    }

    [Fact]
    public void PlaceholdersOutsideThePlacementStayBlank()
    {
        AnsiTerminalBuffer buffer = With(Transmit(Id) + "\u001b[38;2;1;2;3m" + P + D0 + P + P + P + P + P);
        Assert.Equal(4, Assert.Single(ImagesOn(buffer, 0)).WidthCells);
    }

    [Fact]
    public void PlaceholdersAreOneCellEvenWhenAmbiguousWidthIsWide() =>
        Assert.Equal(1, TerminalWidthCalculator.EstimateGraphemeWidth(P + D0 + D1, ambiguousAsWide: true));

    /// <summary>出力の切れ目が文字の途中に来ても化けない（拡大した画像の 1 マスが「��」になり行が 1 桁ずれていた）。</summary>
    [Theory]
    [InlineData(P + D0 + D1)]
    [InlineData("\U0001F600")]
    public void ACharacterCutBetweenChunksStaysOneCell(string text)
    {
        for (int cut = 1; cut < text.Length; cut++)
        {
            AnsiTerminalBuffer buffer = With("a" + text[..cut]);
            buffer.Process(text[cut..] + "z");
            TerminalCell[] cells = buffer.AllLinesForTests.First().Cells;
            Assert.Equal(text, cells[1].Text);
            Assert.Equal("z", cells[1 + cells[1].Width].Text);
        }
    }

    [Fact]
    public void TheImageIsAnnouncedOnce()
    {
        var buffer = new AnsiTerminalBuffer(40, 10);
        int received = 0;
        buffer.ImageReceived += (_, _) => received++;
        buffer.Process(Transmit(Id) + $"\u001b_Ga=p,U=1,q=2,i={Id},c=8,r=2\u001b\\");
        Assert.Equal(1, received);
    }

    [Fact]
    public void TheVtSnapshotBringsTheImageBack()
    {
        AnsiTerminalBuffer buffer = With(Transmit(Id) + Cells + "\u001b[10;1H\n\u001b[?1049h\u001b[4;5H" + Cells);
        string snapshot = buffer.CreateVtSnapshot([], null, null, null);

        AnsiTerminalBuffer restored = With(snapshot);

        int row = Array.FindIndex(buffer.CreateRenderSnapshot(false).Lines, line => line.Images is { Length: > 0 });
        TerminalImage want = Assert.Single(ImagesOn(buffer, row));
        TerminalImage got = Assert.Single(ImagesOn(restored, row));
        Assert.Equal((want.Column, want.WidthCells, want.Tile), (got.Column, got.WidthCells, got.Tile));
        Assert.Equal(want.Data, got.Data);
        Assert.Equal(snapshot, restored.CreateVtSnapshot([], null, null, null));

        // 再生の外で同じ並びが流れても何も起きない。
        int start = snapshot.IndexOf("\u001b]7770;kimg;", StringComparison.Ordinal);
        AnsiTerminalBuffer outside = With("x" + snapshot[start..(snapshot.IndexOf('\u0007', start) + 1)] + "\r\n" + Cells);
        Assert.Empty(ImagesOn(outside, 1));
    }

    [Fact]
    public void EachRowPaintsItsOwnPartOfThePicture()
    {
        StaTestRunner.Run(() =>
        {
            var surface = new TerminalSurfaceControl { FontFamily = new FontFamily("Consolas"), FontSize = 14 };
            surface.Measure(new System.Windows.Size(640, 320));
            surface.Arrange(new System.Windows.Rect(0, 0, 640, 320));
            // 縦長の 2×2 マス枠（正方形の絵は上下に余白が付く）ではなく、4×2 マスでほぼ正方形になる枠に入れる。
            surface.UpdateSnapshot(With(Transmit(Id) + Cells).CreateRenderSnapshot(showCursor: false));

            var visual = new DrawingVisual();
            using (DrawingContext context = visual.RenderOpen())
            {
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                typeof(TerminalSurfaceControl).GetMethod("OnRender", flags, [typeof(DrawingContext)])!.Invoke(surface, [context]);
            }

            var bitmap = new RenderTargetBitmap(640, 320, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            byte[] pixels = new byte[640 * 320 * 4];
            bitmap.CopyPixels(pixels, 640 * 4, 0);

            (double X, double Y) red = Center(pixels, (b, g, r) => r > 200 && g < 60 && b < 60);
            (double X, double Y) green = Center(pixels, (b, g, r) => g > 200 && r < 60 && b < 60);
            (double X, double Y) blue = Center(pixels, (b, g, r) => b > 200 && r < 60 && g < 60);
            Assert.True(red.X < green.X, $"赤 {red}・緑 {green}");
            Assert.True(red.Y < blue.Y, $"赤 {red}・青 {blue}");
        });

        static (double X, double Y) Center(byte[] pixels, Func<byte, byte, byte, bool> match)
        {
            var hits = Enumerable.Range(0, 640 * 320)
                .Where(i => match(pixels[i * 4], pixels[(i * 4) + 1], pixels[(i * 4) + 2])).ToArray();
            Assert.NotEmpty(hits);
            return (hits.Average(i => i % 640), hits.Average(i => i / 640));
        }
    }
}
