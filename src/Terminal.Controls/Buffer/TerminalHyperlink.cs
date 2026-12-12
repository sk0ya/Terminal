using System.Collections.Concurrent;

namespace Terminal.Buffer;

/// <summary>
/// One OSC 8 hyperlink. Identity is the instance: every cell written while it was open points at
/// the same object, so a link that wraps onto the next row (or, with an explicit <c>id=</c>, is
/// written in several separate pieces) is still recognised as one link, while two links that merely
/// share a URI stay apart.
/// </summary>
internal sealed class TerminalHyperlink
{
    public TerminalHyperlink(string uri, string? id)
    {
        Uri = uri;
        Id = id;
        Number = TerminalHyperlinkTable.Register(this);
    }

    /// <summary>マスがこのリンクを指すときの番号（<see cref="TerminalHyperlinkTable"/>）。0 は使わない。</summary>
    public int Number { get; }

    public string Uri { get; }

    /// <summary>The <c>id=</c> parameter, or null when the application gave none.</summary>
    public string? Id { get; }

    /// <summary>
    /// Parses the body of <c>OSC 8 ; params ; URI</c> (everything after <c>8;</c>). Params are
    /// <c>key=value</c> pairs separated by <c>:</c>; only <c>id</c> is used. Returns false when the
    /// body has no <c>;</c>. An empty URI closes the link (<paramref name="uri"/> is empty).
    /// </summary>
    public static bool TryParse(string body, out string uri, out string? id)
    {
        uri = string.Empty;
        id = null;
        int separator = body.IndexOf(';');
        if (separator < 0)
        {
            return false;
        }

        uri = body[(separator + 1)..];
        foreach (string pair in body[..separator].Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            if (equals > 0 && pair[..equals] == "id" && equals < pair.Length - 1)
            {
                id = pair[(equals + 1)..];
            }
        }

        return true;
    }
}

/// <summary>
/// Hands out <see cref="TerminalHyperlink"/> instances: the same object again for an explicit id
/// with the same URI, a fresh one for every link opened without an id.
/// </summary>
internal sealed class TerminalHyperlinkRegistry
{
    // Applications rarely reuse ids beyond a screenful; the cap only stops a runaway stream of
    // unique ids from growing without bound (old links then just stop matching new pieces).
    private const int MaxTrackedIds = 4096;
    private const int MinSweepThreshold = 256;

    private readonly Dictionary<(string Id, string Uri), TerminalHyperlink> _byId = [];
    // このバッファが作ったリンクで、まだ表に載せているもの。マスは番号しか持たないので、表から外して
    // よいのは、このバッファのどのマスも指していないと確かめた後だけ（<see cref="Sweep"/>）。
    private readonly HashSet<int> _owned = [];
    private int _sweepThreshold = MinSweepThreshold;

    /// <summary>True when enough links have been made since the last sweep that the buffer should
    /// look for ones no cell points at any more.</summary>
    public bool NeedsSweep => _owned.Count >= _sweepThreshold;

    public TerminalHyperlink Open(string uri, string? id)
    {
        if (id is null)
        {
            return Own(new TerminalHyperlink(uri, null));
        }

        if (_byId.TryGetValue((id, uri), out TerminalHyperlink? existing))
        {
            return existing;
        }

        if (_byId.Count >= MaxTrackedIds)
        {
            _byId.Clear();
        }

        var link = Own(new TerminalHyperlink(uri, id));
        _byId[(id, uri)] = link;
        return link;
    }

    /// <summary>
    /// Releases every link this registry made that is not in <paramref name="live"/> (the numbers the
    /// buffer's cells and pens still hold) and that it would not hand out again for an id.
    /// </summary>
    public void Sweep(HashSet<int> live)
    {
        foreach (TerminalHyperlink link in _byId.Values)
        {
            live.Add(link.Number);
        }

        _owned.RemoveWhere(number =>
        {
            if (live.Contains(number))
            {
                return false;
            }

            TerminalHyperlinkTable.Release(number);
            return true;
        });
        _sweepThreshold = Math.Max(MinSweepThreshold, _owned.Count * 2);
    }

    public void Clear() => _byId.Clear();

    private TerminalHyperlink Own(TerminalHyperlink link)
    {
        _owned.Add(link.Number);
        return link;
    }
}

/// <summary>
/// 番号からリンクを引く表。マス（<see cref="TerminalCell"/>）は参照を持たず番号だけを持つ
/// （<see cref="TerminalCellText"/> と同じ理由：参照を含むマスの配列は GC が回収のたびに辿る）。
/// 番号は使い回さないので、表から外した番号を引くと null になる（リンクの無い文字に戻るだけ）。
/// バッファの外で作ったリンク（テストなど）は外されない。
/// </summary>
internal static class TerminalHyperlinkTable
{
    private static readonly ConcurrentDictionary<int, TerminalHyperlink> s_links = new();
    private static int s_next;

    public static int Register(TerminalHyperlink link)
    {
        int number = Interlocked.Increment(ref s_next);
        s_links[number] = link;
        return number;
    }

    public static TerminalHyperlink? Get(int number) =>
        number != 0 && s_links.TryGetValue(number, out TerminalHyperlink? link) ? link : null;

    public static void Release(int number) => s_links.TryRemove(number, out _);

    internal static int CountForTests => s_links.Count;
}
