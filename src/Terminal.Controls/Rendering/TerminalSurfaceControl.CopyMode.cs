using System.Windows;

using Terminal.Tabs;

namespace Terminal.Rendering;

/// <summary>コピーモードが読む行と、選択の描き方。</summary>
public partial class TerminalSurfaceControl : ITerminalCopyModeText
{
    string ITerminalCopyModeText.GetText(int lineIndex) => _lines[lineIndex].Text;

    int ITerminalCopyModeText.GetCellColumn(int lineIndex, int textIndex) =>
        _lines[lineIndex].TextCellMap.GetCellColumn(textIndex, preferTrailingEdge: false);

    int ITerminalCopyModeText.GetTextIndexAtColumn(int lineIndex, int cellColumn)
    {
        // GetTextIndex は境目（マスの半分より右なら次の文字）を返すので、マスの左端のすぐ内側で引く。
        TerminalLineLayout line = _lines[lineIndex];
        int index = line.TextCellMap.GetTextIndex(cellColumn + 0.01);
        return index > 0 && line.TextCellMap.GetCellColumn(index, preferTrailingEdge: false) > cellColumn
            ? line.TextCellMap.GetTextIndex(cellColumn - 0.99)
            : index;
    }

    internal int GetTrailingCellColumn(int lineIndex, int textIndex) =>
        _lines[lineIndex].TextCellMap.GetCellColumn(textIndex, preferTrailingEdge: true);

    /// <summary>コピーモードの選択を描き、カーソルの行が見える所まで送る。</summary>
    internal void ShowCopyMode(TerminalTextPosition cursor, TerminalTextRange? selection)
    {
        _keyboardAnchor = null;
        _blockSelectionMode = false;
        _selection = selection;
        if (_lines.Count > 0)
        {
            int column = _lines[cursor.LineIndex].TextCellMap.GetCellColumn(cursor.TextIndex, preferTrailingEdge: false);
            MakeVisible(this, GetCellRect(cursor.LineIndex, column));
        }

        InvalidateVisual();
    }
}
