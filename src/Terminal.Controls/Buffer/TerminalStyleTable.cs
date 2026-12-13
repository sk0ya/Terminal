using System.Collections.Concurrent;

namespace Terminal.Buffer;

/// <summary>
/// マスの書式（<see cref="TerminalStyle"/>、16 バイト）を番号で持つための表。書式を値のまま持つとマスは詰め物込みで
/// 32 バイトになり、スクロールバック 1 万行 × 150 桁で 1 本 48MB、常駐ホストも同じ画面モデルを持つので倍かかっていた。
/// 端末に出る書式は数十〜数百種類しかないので、番号にするとマスは 12 バイトに収まる。
/// 番号 0 は既定の書式（<c>default(TerminalStyle)</c> ＝ <see cref="TerminalStyle.Default"/>）。
/// 書式は消さない（同じ書式は同じ番号を使い回すので、種類の数だけしか増えない）。
/// <see cref="TerminalCellText"/> と同じく、読む側は鍵を取らない：番号は配列に書いてから配られる。
/// </summary>
internal static class TerminalStyleTable
{
    private static readonly ConcurrentDictionary<TerminalStyle, int> s_ids = new();
    private static readonly object s_gate = new();
    private static volatile TerminalStyle[] s_styles = new TerminalStyle[64];
    private static int s_count = 1;   // 0 は既定の書式（配列の既定値がそのまま当たる）

    // 書き手はほとんど同じ書式で続けて書く（1 行ぶんの文字が同じ色）ので、直前の 1 つを覚えて辞書を引かずに済ませる。
    // スレッドごと（ホストはセッションごとのスレッドで書く）。
    [ThreadStatic] private static TerminalStyle t_lastStyle;
    [ThreadStatic] private static int t_lastId;

    /// <summary>番号に使えるのは下位 <see cref="IdBits"/> ビット（残りはマスの幅と継続の印に使う）。</summary>
    public const int IdBits = 28;

    public static int Intern(in TerminalStyle style)
    {
        if (style == default)
        {
            return 0;
        }

        if (t_lastId != 0 && style == t_lastStyle)
        {
            return t_lastId;
        }

        if (!s_ids.TryGetValue(style, out int id))
        {
            id = Add(style);
        }

        t_lastStyle = style;
        t_lastId = id;
        return id;
    }

    private static int Add(in TerminalStyle style)
    {
        lock (s_gate)
        {
            if (s_ids.TryGetValue(style, out int known))
            {
                return known;
            }

            if (s_count >= 1 << IdBits)
            {
                // 2 億 7 千万種類は来ない。来たら色を捨てて既定に落とす（落ちるより良い）。
                return 0;
            }

            TerminalStyle[] styles = s_styles;
            if (s_count == styles.Length)
            {
                Array.Resize(ref styles, styles.Length * 2);
            }

            styles[s_count] = style;
            s_styles = styles;
            int id = s_count;
            s_count++;
            s_ids[style] = id;
            return id;
        }
    }

    public static TerminalStyle Get(int id) => id == 0 ? default : s_styles[id];

    /// <summary>登録済みの書式の数（既定を含む）。テスト用。</summary>
    internal static int Count => Volatile.Read(ref s_count);
}
