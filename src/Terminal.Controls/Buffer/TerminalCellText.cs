using System.Collections.Concurrent;

namespace Terminal.Buffer;

/// <summary>
/// マスの文字を int の番号で持つための表。マス（<see cref="TerminalCell"/>）が参照を持たなければ、
/// スクロールバック 1 万行 × 120 桁のマスの配列を GC が辿らずに済む（参照を含む配列は回収のたびに
/// 中を見られ、幅を変えて全行を作り直すときの GC 停止が描画を止めていた）。
/// 番号：0 = null（既定のマス）、1 = 空文字列、2〜65537 = BMP の 1 文字（文字コード + 2）、
/// それより上 = 2 文字以上のクラスター（絵文字・結合文字など）を登録した順。
/// クラスターは種類が限られるので消さない（端末を閉じても残るが、同じものは同じ番号を使い回す）。
/// </summary>
internal static class TerminalCellText
{
    private const int NullId = 0;
    internal const int EmptyId = 1;
    private const int SingleCharBase = 2;
    private const int ClusterBase = SingleCharBase + char.MaxValue + 1;

    private static readonly ConcurrentDictionary<string, int> s_clusterIds = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> s_clusterLookup =
        s_clusterIds.GetAlternateLookup<ReadOnlySpan<char>>();
    private static readonly object s_gate = new();
    // 読む側は鍵を取らない：番号は配列に書いてから配られるので、番号を持っている読み手には必ず見える。
    private static volatile string[] s_clusters = new string[64];
    private static int s_clusterCount;
    private static volatile bool s_anyImagePlaceholder;

    /// <summary>画像の目印（<see cref="KittyPlaceholder"/>）が一度でも載ったか。無いうちは行を 1 マスずつ調べなくてよい。</summary>
    public static bool AnyImagePlaceholder => s_anyImagePlaceholder;

    /// <summary>The space every blank cell holds, as an id (compare ids instead of strings).</summary>
    public const int SpaceId = SingleCharBase + ' ';

    public static int Intern(string? text)
    {
        if (text is null)
        {
            return NullId;
        }

        return Intern(text.AsSpan(), text);
    }

    /// <summary>The id for <paramref name="text"/>, without building a string when the cluster is
    /// already known (the parser hands its pending cluster over as a span).</summary>
    public static int Intern(ReadOnlySpan<char> text) => Intern(text, null);

    private static int Intern(ReadOnlySpan<char> text, string? asString)
    {
        if (text.Length == 0)
        {
            return EmptyId;
        }

        if (text.Length == 1)
        {
            return SingleCharBase + text[0];
        }

        if (s_clusterLookup.TryGetValue(text, out int known))
        {
            return known;
        }

        lock (s_gate)
        {
            if (s_clusterLookup.TryGetValue(text, out known))
            {
                return known;
            }

            asString ??= text.ToString();
            s_anyImagePlaceholder |= KittyPlaceholder.IsPlaceholder(asString);
            string[] clusters = s_clusters;
            if (s_clusterCount == clusters.Length)
            {
                Array.Resize(ref clusters, clusters.Length * 2);
            }

            clusters[s_clusterCount] = asString;
            s_clusters = clusters;
            int id = ClusterBase + s_clusterCount;
            s_clusterCount++;
            s_clusterIds[asString] = id;
            return id;
        }
    }

    public static string Get(int id)
    {
        if (id >= ClusterBase)
        {
            return s_clusters[id - ClusterBase];
        }

        if (id >= SingleCharBase)
        {
            return AnsiTerminalBuffer.SingleCharText((char)(id - SingleCharBase));
        }

        return id == EmptyId ? string.Empty : null!;
    }

    /// <summary>2 文字以上のクラスター（1 文字のマスを文字列を引かずにふるい落とす）。</summary>
    public static bool IsCluster(int id) => id >= ClusterBase;

    /// <summary>Null, empty or a single space: the cell shows nothing of its own.</summary>
    public static bool IsBlank(int id) => id is NullId or EmptyId or SpaceId;
}
