using System.Windows.Media;

namespace Terminal.Buffer;

/// <summary>
/// 入力中のコマンド行の中で、カーソルから指したマスまでが左右キー何回ぶんかを数える（クリックでカーソルを動かすため）。
/// シェルはカーソルの位置を外から受け取らないので、端末は画面の文字を数えて矢印キーに直すしかない。
/// </summary>
internal sealed partial class AnsiTerminalBuffer
{
    /// <summary>PSReadLine の継続行の頭（既定の ContinuationPrompt）。入力した文字ではないので数えない。</summary>
    private const string ContinuationPrompt = ">> ";

    /// <summary>PSReadLine 2.1／2.2 の予測候補の既定の色（256 色の 238 番）。それより後の版は Dim で出す。</summary>
    private static readonly Color LegacyPredictionColor = Color.FromRgb(0x44, 0x44, 0x44);

    /// <summary>
    /// カーソルから (<paramref name="targetLine"/>, <paramref name="targetColumn"/>) までの右キーの回数（負なら左キー）。
    /// 指した所が入力中の行の外なら null。文字の無い所を指したら、その行の終わりまでにする。
    /// </summary>
    internal int? CountPromptCursorSteps(int targetLine, int targetColumn)
    {
        int cursorLine = CursorAbsoluteLine;
        int cursorColumn = CursorColumn;
        int total = _scrollback.Count + _screen.Count;

        // 行番号の印（OSC 133;B）は幅を変えると古くなるので使わず、カーソルから入力の始まりまで辿る。
        int firstLine = WrappedRunStart(cursorLine);
        while (firstLine > 0 && StartsWithContinuationPrompt(LineAt(firstLine)))
        {
            firstLine = WrappedRunStart(firstLine - 1);
        }

        if (targetLine < firstLine)
        {
            return null;
        }

        int index = 0;
        int? cursorIndex = null;
        int? targetIndex = null;
        bool inputEnded = false;
        for (int lineIndex = firstLine; lineIndex < total && !inputEnded; lineIndex++)
        {
            TerminalLine line = LineAt(lineIndex);
            TerminalCell[] cells = line.Cells;
            int column = 0;
            if (lineIndex > firstLine && !LineAt(lineIndex - 1).IsWrapped)
            {
                if (!StartsWithContinuationPrompt(line))
                {
                    break;
                }

                index++; // 改行も 1 文字
                column = ContinuationPrompt.Length;
            }

            bool isCursorLine = lineIndex == cursorLine;
            int end = InputEnd(line, isCursorLine ? cursorColumn : 0);
            for (; column < end; column++)
            {
                TerminalCell cell = cells[column];
                bool afterCursor = lineIndex > cursorLine || isCursorLine && column >= cursorColumn;
                if (afterCursor && IsPrediction(cell))
                {
                    inputEnded = true;
                    break;
                }

                if (isCursorLine && column == cursorColumn)
                {
                    cursorIndex = index;
                }

                // 全角の右半分を指しても、その文字の頭に置く。
                int width = Math.Max(1, cell.Width);
                if (lineIndex == targetLine && targetColumn < column + width)
                {
                    targetIndex ??= index;
                }

                if (!cell.IsContinuation)
                {
                    index++;
                }
            }

            if (isCursorLine)
            {
                cursorIndex ??= index;
            }

            if (lineIndex == targetLine)
            {
                targetIndex ??= index;
            }

            inputEnded |= !line.IsWrapped && lineIndex >= cursorLine && lineIndex >= targetLine;
        }

        return targetIndex - cursorIndex;
    }

    private TerminalLine LineAt(int absoluteLine) =>
        absoluteLine < _scrollback.Count ? _scrollback[absoluteLine] : _screen[absoluteLine - _scrollback.Count];

    private static int InputEnd(TerminalLine line, int atLeast)
    {
        int end = line.Cells.Length;
        if (line.IsWrapped)
        {
            return line.IsPaddedAtEnd ? end - 1 : end;
        }

        while (end > atLeast && line.Cells[end - 1] is { HasBlankText: true, IsContinuation: false })
        {
            end--;
        }

        return end;
    }

    private static bool StartsWithContinuationPrompt(TerminalLine line)
    {
        if (line.Cells.Length < ContinuationPrompt.Length)
        {
            return false;
        }

        for (int column = 0; column < ContinuationPrompt.Length; column++)
        {
            if (line.Cells[column].Text != ContinuationPrompt[column].ToString())
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>まだ入力になっていない灰色の候補か。右キーで越えると候補が確定してしまう。</summary>
    private static bool IsPrediction(TerminalCell cell) =>
        cell.Style.Dim || cell.Style.Foreground == LegacyPredictionColor;
}
