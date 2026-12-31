namespace Terminal.Rendering;

internal readonly record struct TerminalTextPosition(int LineIndex, int TextIndex) : IComparable<TerminalTextPosition>
{
    public int CompareTo(TerminalTextPosition other)
    {
        int lineCompare = LineIndex.CompareTo(other.LineIndex);
        return lineCompare != 0 ? lineCompare : TextIndex.CompareTo(other.TextIndex);
    }
}

internal readonly record struct TerminalTextRange(TerminalTextPosition Start, TerminalTextPosition End)
{
    public bool IsEmpty => Start == End;
}
