using System.Globalization;

using Terminal.Rendering;

namespace Terminal.Tabs;

/// <summary>コピーモードが読む行。画面に出ている行（凍らせた 1 枚）を見せる。</summary>
internal interface ITerminalCopyModeText
{
    int LineCount { get; }

    string GetText(int lineIndex);

    int GetCellColumn(int lineIndex, int textIndex);

    /// <summary>その桁にある文字の頭。行より右なら行の長さ。</summary>
    int GetTextIndexAtColumn(int lineIndex, int cellColumn);
}

internal enum TerminalCopyModeSelection { None, Character, Line }

internal enum TerminalCopyModeResult { Continue, Copy, Exit, SearchForward, SearchBackward, NextMatch, PreviousMatch }

internal enum TerminalCopyModeKey { None, Escape, Left, Right, Up, Down, Home, End, PageUp, PageDown }

/// <summary>
/// コピーモードの中のカーソルと選択。vim のノーマル／ビジュアルモードの動きのうち、読むだけの画面で要るものを持つ。
/// 描画もクリップボードも知らないので、単体で試せる。
/// </summary>
internal sealed class TerminalCopyModeState
{
    private const int MaxCount = 100_000;

    private readonly ITerminalCopyModeText _text;
    private TerminalTextPosition _anchor;
    private int _desiredColumn;
    private int _count;
    private char _pending;

    public TerminalCopyModeState(ITerminalCopyModeText text, TerminalTextPosition start)
    {
        _text = text;
        MoveTo(start);
    }

    public TerminalTextPosition Cursor { get; private set; }

    public TerminalCopyModeSelection Selection { get; private set; }

    /// <summary>選んでいる範囲（終わりは含まない）。選んでいなければ null。</summary>
    public TerminalTextRange? SelectedRange
    {
        get
        {
            if (Selection == TerminalCopyModeSelection.None)
            {
                return null;
            }

            (TerminalTextPosition first, TerminalTextPosition last) =
                _anchor.CompareTo(Cursor) <= 0 ? (_anchor, Cursor) : (Cursor, _anchor);
            return Selection == TerminalCopyModeSelection.Line
                ? new(new(first.LineIndex, 0), new(last.LineIndex, _text.GetText(last.LineIndex).Length))
                : new(first, new(last.LineIndex, Next(_text.GetText(last.LineIndex), last.TextIndex)));
        }
    }

    public void MoveTo(TerminalTextPosition position)
    {
        Place(position);
        RememberColumn();
    }

    public void ClearSelection() => Selection = TerminalCopyModeSelection.None;

    /// <param name="character">打った文字（Ctrl との組み合わせでは、その英字）。文字でないキーは '\0'。</param>
    public TerminalCopyModeResult HandleKey(TerminalCopyModeKey key, char character, bool control, int pageRows)
    {
        char pending = _pending;
        _pending = '\0';

        if (key == TerminalCopyModeKey.None && !control &&
            (character is >= '1' and <= '9' || character == '0' && _count > 0))
        {
            _count = Math.Min(MaxCount, (_count * 10) + (character - '0'));
            return TerminalCopyModeResult.Continue;
        }

        int? given = _count > 0 ? _count : null;
        int count = given ?? 1;
        _count = 0;

        switch (key)
        {
            case TerminalCopyModeKey.Escape:
                return Cancel(given is not null || pending != '\0');
            case TerminalCopyModeKey.Left: return Horizontal(-count);
            case TerminalCopyModeKey.Right: return Horizontal(count);
            case TerminalCopyModeKey.Up: return Vertical(-count);
            case TerminalCopyModeKey.Down: return Vertical(count);
            case TerminalCopyModeKey.Home: return ToLineStart();
            case TerminalCopyModeKey.End: return ToLineEnd();
            case TerminalCopyModeKey.PageUp: return Vertical(-(long)count * pageRows);
            case TerminalCopyModeKey.PageDown: return Vertical((long)count * pageRows);
        }

        if (control)
        {
            int half = Math.Max(1, pageRows / 2);
            return character switch
            {
                'u' => Vertical(-(long)count * half),
                'd' => Vertical((long)count * half),
                'b' => Vertical(-(long)count * pageRows),
                'f' => Vertical((long)count * pageRows),
                'c' => Selection == TerminalCopyModeSelection.None ? TerminalCopyModeResult.Exit : TerminalCopyModeResult.Copy,
                _ => TerminalCopyModeResult.Continue
            };
        }

        switch (character)
        {
            case 'h': return Horizontal(-count);
            case 'l': return Horizontal(count);
            case 'k': return Vertical(-count);
            case 'j': return Vertical(count);
            case 'w': return Repeat(NextWordStart, count);
            case 'b': return Repeat(PreviousWordStart, count);
            case 'e': return Repeat(NextWordEnd, count);
            case '0': return ToLineStart();
            case '^': return ToFirstNonBlank();
            case '$': return ToLineEnd();
            case 'G': return ToLine(given ?? _text.LineCount);
            case 'g' when pending == 'g': return ToLine(count);
            case 'g':
                _pending = 'g';
                _count = given ?? 0;
                return TerminalCopyModeResult.Continue;
            case 'v': return ToggleSelection(TerminalCopyModeSelection.Character);
            case 'V': return ToggleSelection(TerminalCopyModeSelection.Line);
            case 'y' when Selection != TerminalCopyModeSelection.None: return TerminalCopyModeResult.Copy;
            case 'Y':
            case 'y' when pending == 'y':
                // 選ばずに yy（Y）なら、vim と同じくその行。
                Selection = TerminalCopyModeSelection.Line;
                _anchor = Cursor;
                return TerminalCopyModeResult.Copy;
            case 'y':
                // 1 打目で抜けると、yy の 2 打目がシェルに入ってしまう。
                _pending = 'y';
                return TerminalCopyModeResult.Continue;
            case '/': return TerminalCopyModeResult.SearchForward;
            case '?': return TerminalCopyModeResult.SearchBackward;
            case 'n': return TerminalCopyModeResult.NextMatch;
            case 'N': return TerminalCopyModeResult.PreviousMatch;
            case 'q' or 'i': return TerminalCopyModeResult.Exit;
            default: return TerminalCopyModeResult.Continue;
        }
    }

    /// <summary>カーソルの次（前）の一致。端まで行ったら反対の端から続ける。無ければ -1。</summary>
    public static int FindMatch(IReadOnlyList<TerminalMatch> matches, TerminalTextPosition from, bool forward)
    {
        if (forward)
        {
            for (int index = 0; index < matches.Count; index++)
            {
                if (new TerminalTextPosition(matches[index].LineIndex, matches[index].Column).CompareTo(from) > 0)
                {
                    return index;
                }
            }

            return matches.Count > 0 ? 0 : -1;
        }

        for (int index = matches.Count - 1; index >= 0; index--)
        {
            if (new TerminalTextPosition(matches[index].LineIndex, matches[index].Column).CompareTo(from) < 0)
            {
                return index;
            }
        }

        return matches.Count - 1;
    }

    private TerminalCopyModeResult Cancel(bool hadPartialCommand)
    {
        if (hadPartialCommand)
        {
            return TerminalCopyModeResult.Continue;
        }

        if (Selection == TerminalCopyModeSelection.None)
        {
            return TerminalCopyModeResult.Exit;
        }

        ClearSelection();
        return TerminalCopyModeResult.Continue;
    }

    private TerminalCopyModeResult ToggleSelection(TerminalCopyModeSelection kind)
    {
        if (Selection == TerminalCopyModeSelection.None)
        {
            _anchor = Cursor;
        }

        Selection = Selection == kind ? TerminalCopyModeSelection.None : kind;
        return TerminalCopyModeResult.Continue;
    }

    private TerminalCopyModeResult Horizontal(int steps)
    {
        string line = _text.GetText(Cursor.LineIndex);
        int index = Cursor.TextIndex;
        for (int step = 0; step < Math.Abs(steps); step++)
        {
            int moved = steps > 0 ? Math.Min(Next(line, index), LastCharacter(line)) : Previous(line, index);
            if (moved == index)
            {
                break;
            }

            index = moved;
        }

        MoveTo(new(Cursor.LineIndex, index));
        return TerminalCopyModeResult.Continue;
    }

    private TerminalCopyModeResult Vertical(long rows)
    {
        int line = (int)Math.Clamp(Cursor.LineIndex + rows, 0, Math.Max(0, _text.LineCount - 1));
        Place(new(line, _desiredColumn == int.MaxValue
            ? _text.GetText(line).Length
            : _text.GetTextIndexAtColumn(line, _desiredColumn)));
        return TerminalCopyModeResult.Continue;
    }

    private TerminalCopyModeResult ToLine(int oneBased)
    {
        Place(new(Math.Clamp(oneBased - 1, 0, Math.Max(0, _text.LineCount - 1)), 0));
        return ToFirstNonBlank();
    }

    private TerminalCopyModeResult ToLineStart()
    {
        MoveTo(new(Cursor.LineIndex, 0));
        return TerminalCopyModeResult.Continue;
    }

    private TerminalCopyModeResult ToFirstNonBlank()
    {
        string line = _text.GetText(Cursor.LineIndex);
        MoveTo(new(Cursor.LineIndex, line.Length - line.TrimStart().Length));
        return TerminalCopyModeResult.Continue;
    }

    private TerminalCopyModeResult ToLineEnd()
    {
        Place(new(Cursor.LineIndex, _text.GetText(Cursor.LineIndex).Length));
        _desiredColumn = int.MaxValue; // vim と同じく、$ の後の上下は行末を辿る
        return TerminalCopyModeResult.Continue;
    }

    private TerminalCopyModeResult Repeat(Func<TerminalTextPosition, TerminalTextPosition> motion, int count)
    {
        TerminalTextPosition position = Cursor;
        for (int step = 0; step < count; step++)
        {
            TerminalTextPosition moved = motion(position);
            if (moved == position)
            {
                break;
            }

            position = moved;
        }

        MoveTo(position);
        return TerminalCopyModeResult.Continue;
    }

    private TerminalTextPosition NextWordStart(TerminalTextPosition from)
    {
        int lineIndex = from.LineIndex;
        string line = _text.GetText(lineIndex);
        int index = from.TextIndex;
        if (index < line.Length)
        {
            int kind = KindAt(line, index);
            while (index < line.Length && KindAt(line, index) == kind)
            {
                index = Next(line, index);
            }
        }

        while (true)
        {
            while (index < line.Length && KindAt(line, index) == 0)
            {
                index = Next(line, index);
            }

            if (index < line.Length)
            {
                return new(lineIndex, index);
            }

            if (lineIndex >= _text.LineCount - 1)
            {
                return new(lineIndex, LastCharacter(line));
            }

            line = _text.GetText(++lineIndex);
            index = 0;
            if (line.Length == 0)
            {
                return new(lineIndex, 0); // 空行も 1 語
            }
        }
    }

    private TerminalTextPosition PreviousWordStart(TerminalTextPosition from)
    {
        int lineIndex = from.LineIndex;
        string line = _text.GetText(lineIndex);
        int index = from.TextIndex;
        while (true)
        {
            while (index > 0 && KindAt(line, Previous(line, index)) == 0)
            {
                index = Previous(line, index);
            }

            if (index > 0)
            {
                int kind = KindAt(line, Previous(line, index));
                while (index > 0 && KindAt(line, Previous(line, index)) == kind)
                {
                    index = Previous(line, index);
                }

                return new(lineIndex, index);
            }

            if (lineIndex == 0)
            {
                return new(0, 0);
            }

            line = _text.GetText(--lineIndex);
            index = line.Length;
            if (line.Length == 0)
            {
                return new(lineIndex, 0);
            }
        }
    }

    private TerminalTextPosition NextWordEnd(TerminalTextPosition from)
    {
        int lineIndex = from.LineIndex;
        string line = _text.GetText(lineIndex);
        int index = Next(line, from.TextIndex);
        while (true)
        {
            while (index < line.Length && KindAt(line, index) == 0)
            {
                index = Next(line, index);
            }

            if (index < line.Length)
            {
                int kind = KindAt(line, index);
                while (Next(line, index) < line.Length && KindAt(line, Next(line, index)) == kind)
                {
                    index = Next(line, index);
                }

                return new(lineIndex, index);
            }

            if (lineIndex >= _text.LineCount - 1)
            {
                return new(lineIndex, LastCharacter(line));
            }

            line = _text.GetText(++lineIndex);
            index = 0;
        }
    }

    /// <summary>行と文字の範囲に収め、文字の頭へ揃える。行末の外には置かない（vim のノーマルモード）。</summary>
    private void Place(TerminalTextPosition position)
    {
        if (_text.LineCount == 0)
        {
            Cursor = default;
            return;
        }

        int lineIndex = Math.Clamp(position.LineIndex, 0, _text.LineCount - 1);
        string line = _text.GetText(lineIndex);
        int index = Math.Clamp(position.TextIndex, 0, LastCharacter(line));
        if (index > 0 && Next(line, Previous(line, index)) != index)
        {
            index = Previous(line, index);
        }

        Cursor = new(lineIndex, index);
    }

    private void RememberColumn() =>
        _desiredColumn = _text.LineCount == 0 ? 0 : _text.GetCellColumn(Cursor.LineIndex, Cursor.TextIndex);

    private static int LastCharacter(string line) => Previous(line, line.Length);

    private static int Next(string line, int index) =>
        index >= line.Length ? line.Length : index + StringInfo.GetNextTextElementLength(line, index);

    private static int Previous(string line, int index)
    {
        int previous = 0;
        for (int at = 0; at < index && at < line.Length; at += StringInfo.GetNextTextElementLength(line, at))
        {
            previous = at;
        }

        return previous;
    }

    /// <summary>語の種類。0 は空白。日本語は vim と同じく、ひらがな・カタカナ・漢字の変わり目で区切る。</summary>
    private static int KindAt(string line, int index)
    {
        char c = line[index];
        return c switch
        {
            _ when char.IsWhiteSpace(c) => 0,
            >= '\u3041' and <= '\u309F' => 3,
            >= '\u30A0' and <= '\u30FF' => 4,
            >= '\u3400' and <= '\u9FFF' or '々' => 5,
            '_' => 1,
            _ when char.IsLetterOrDigit(c) => 1,
            _ => 2
        };
    }
}
