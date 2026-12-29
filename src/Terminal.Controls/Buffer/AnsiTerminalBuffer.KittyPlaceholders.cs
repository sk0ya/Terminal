using System.Globalization;
using System.Text;
using System.Windows.Media;

namespace Terminal.Buffer;

/// <summary>
/// Kitty Graphics の仮想配置（<c>U=1</c>）。画像は届いた場所には描かず、<see cref="KittyPlaceholder"/> のマスが指したところに
/// 描く。Claude Code の全画面表示は画像の縮小表示をこの形で送る。
/// <para>
/// 目印はマスに残したまま、描画用のスナップショットを作るときに画像の一部（<see cref="TerminalImage.Tile"/>）へ直す。
/// 画像が目印より後に届く・差し替わる・消えることがあるので、配置が変わったら目印のある行だけ作り直す。
/// </para>
/// </summary>
internal sealed partial class AnsiTerminalBuffer
{
    internal const string ReplayVirtualImagePrefix = "kimg;";

    /// <summary>画像 ID → 配置 ID → 大きさ（マス）。</summary>
    private readonly Dictionary<int, Dictionary<int, KittyVirtualPlacement>> _kittyVirtualPlacements = [];

    /// <summary>いま預かっている画像のうち、仮想配置に使われたことのあるもの。配置だけ消して置き直すことがあるので、
    /// 復元でも運ぶ。届いた知らせ（<see cref="ImageReceived"/>）を 1 回にするのにも使う。</summary>
    private readonly HashSet<int> _kittyVirtualImageIds = [];

    private bool _scrollbackHasPlaceholders;

    private readonly record struct KittyVirtualPlacement(int Columns, int Rows);

    private void PlaceVirtualKittyImage(int imageId, int placementId, int? columns, int? rows)
    {
        if (!_kittyImages.TryGetValue(imageId, out TerminalImage? image))
        {
            return;
        }

        // 大きさが無いときは、Sixel と同じ仮のマス（10×20 画素）で数える。
        var placement = new KittyVirtualPlacement(
            Math.Max(1, columns ?? (image.PixelWidth + 9) / 10),
            Math.Max(1, rows ?? (image.PixelHeight + 19) / 20));
        if (!_kittyVirtualPlacements.TryGetValue(imageId, out Dictionary<int, KittyVirtualPlacement>? placements))
        {
            _kittyVirtualPlacements[imageId] = placements = [];
        }

        if (!placements.TryGetValue(placementId, out KittyVirtualPlacement existing) || existing != placement)
        {
            placements[placementId] = placement;
            InvalidatePlaceholderLines();
        }

        if (_kittyVirtualImageIds.Add(imageId) && !IsReplaying)
        {
            ImageReceived?.Invoke(this, image);
        }
    }

    /// <summary>仮想配置を外す。<paramref name="placementId"/> が 0 ならその画像の全部。</summary>
    private void RemoveVirtualKittyPlacements(int imageId, int placementId = 0)
    {
        if (!_kittyVirtualPlacements.TryGetValue(imageId, out Dictionary<int, KittyVirtualPlacement>? placements))
        {
            return;
        }

        if (placementId != 0)
        {
            placements.Remove(placementId);
        }

        if (placementId == 0 || placements.Count == 0)
        {
            _kittyVirtualPlacements.Remove(imageId);
        }

        InvalidatePlaceholderLines();
    }

    /// <summary>預かっている画像の中身を捨てる。</summary>
    private void ForgetKittyImage(int imageId)
    {
        if (!_kittyImages.Remove(imageId, out TerminalImage? removed))
        {
            return;
        }

        _kittyImageOrder.Remove(imageId);
        _kittyImageBytes -= removed.Data.Length;
        _kittyVirtualImageIds.Remove(imageId);
        RemoveVirtualKittyPlacements(imageId);
    }

    private void ResetKittyImages()
    {
        _kittyImages.Clear();
        _kittyImageOrder.Clear();
        _kittyImageBytes = 0;
        _kittyTransfer = null;
        _kittyVirtualPlacements.Clear();
        _kittyVirtualImageIds.Clear();
        _scrollbackHasPlaceholders = false;
    }

    private void InvalidatePlaceholderLines()
    {
        InvalidateScreenRenderCache();
        if (!_scrollbackHasPlaceholders)
        {
            return;
        }

        bool found = false;
        int count = Math.Min(_scrollback.Count, _scrollbackRenderCache.Count);
        for (int index = 0; index < count; index++)
        {
            if (HasPlaceholder(_scrollback[index]))
            {
                found = true;
                _scrollbackRenderCache[index] = CreateLineSnapshot(_scrollback[index], -1, showCursor: false);
            }
        }

        _scrollbackHasPlaceholders = found;
        _scrollbackCombinedCacheDirty = true;
    }

    private static bool HasPlaceholder(TerminalLine line)
    {
        foreach (ref readonly TerminalCell cell in line.Cells.AsSpan())
        {
            if (cell.IsImagePlaceholder)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>目印が指す画像の 1 マスぶん。画像か配置が無い・範囲の外なら null（空白のまま）。</summary>
    private TerminalImage? ResolvePlaceholder(KittyPlaceholder.Position position)
    {
        // スナップショットを作る行に目印があった（スクロールバックの行かもしれない）。
        _scrollbackHasPlaceholders = true;
        if (_kittyVirtualPlacements.Count == 0 ||
            FindPlaceholderImage(position.Foreground, position.HighByte) is not { } imageId ||
            !_kittyImages.TryGetValue(imageId, out TerminalImage? image))
        {
            return null;
        }

        Dictionary<int, KittyVirtualPlacement> placements = _kittyVirtualPlacements[imageId];
        int placementId = position.UnderlineColor is { } underline ? ToRgb(underline) : 0;
        if (!placements.TryGetValue(placementId, out KittyVirtualPlacement placement))
        {
            // 配置の指定が無い（または知らない）ときはどれを使ってもよい。
            placement = placements.Values.First();
        }

        if (position.Row >= placement.Rows || position.Column >= placement.Columns)
        {
            return null;
        }

        return image with
        {
            WidthCells = 1,
            HeightCells = 1,
            Tile = new TerminalImageTile(position.Column, position.Row, placement.Columns, placement.Rows),
        };
    }

    private int? FindPlaceholderImage(Color? foreground, int highByte)
    {
        if (foreground is not { } color)
        {
            return null;
        }

        int high = highByte << 24;
        int direct = high | ToRgb(color);
        if (_kittyVirtualPlacements.ContainsKey(direct))
        {
            return direct;
        }

        // 256 色で書かれた ID は、マスには配色で決まった色しか残っていない。小さい ID の画像と色を突き合わせる。
        foreach (int id in _kittyVirtualPlacements.Keys)
        {
            int index = id ^ high;
            if (index is >= 0 and <= 255 &&
                SgrInterpreter.ResolveXtermColor(index, _ansiPalette, _defaultForeground) == color)
            {
                return id;
            }
        }

        return null;
    }

    private static int ToRgb(Color color) => (color.R << 16) | (color.G << 8) | color.B;

    /// <summary>画像 ID は 32 ビットの符号なし（上位 8 ビットは 3 つ目の結合文字が運ぶ）。ビットのまま int に入れる。</summary>
    private static int ParseKittyId(Dictionary<char, string> values, char key) =>
        values.TryGetValue(key, out string? value) &&
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed)
            ? unchecked((int)parsed) : 0;

    /// <summary>仮想配置の画像を再生の先頭に置く：<c>7770;kimg;&lt;ID&gt;;&lt;配置:桁:行/…&gt;;</c> の後は
    /// <c>img;</c> と同じ。目印のマスはふつうの文字として戻る。</summary>
    private void AppendReplayVirtualImages(StringBuilder output)
    {
        foreach (int imageId in _kittyImageOrder)
        {
            if (!_kittyVirtualImageIds.Contains(imageId))
            {
                continue;
            }

            string placements = _kittyVirtualPlacements.TryGetValue(imageId, out var found)
                ? string.Join('/', found.Select(item => string.Create(
                    CultureInfo.InvariantCulture, $"{item.Key}:{item.Value.Columns}:{item.Value.Rows}")))
                : string.Empty;
            AppendReplayImage(output, _kittyImages[imageId], string.Create(
                CultureInfo.InvariantCulture, $"{ReplayVirtualImagePrefix}{imageId};{placements};"));
        }
    }

    private void RestoreReplayVirtualImage(string value)
    {
        string[] parts = value.Split(';', 3);
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int imageId) ||
            !TryDecodeReplayImage(parts[2], out TerminalImage? image))
        {
            return;
        }

        StoreKittyImage(imageId, image);
        _kittyVirtualImageIds.Add(imageId);
        foreach (string item in parts[1].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] numbers = item.Split(':');
            if (numbers.Length == 3 &&
                int.TryParse(numbers[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int placementId) &&
                int.TryParse(numbers[1], NumberStyles.None, CultureInfo.InvariantCulture, out int columns) &&
                int.TryParse(numbers[2], NumberStyles.None, CultureInfo.InvariantCulture, out int rows))
            {
                PlaceVirtualKittyImage(imageId, placementId, columns, rows);
            }
        }
    }
}
