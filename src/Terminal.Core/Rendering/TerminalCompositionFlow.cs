namespace Terminal.Rendering;

/// <summary>
/// Where an IME composition sits on the grid while it is being typed: it starts at the cursor
/// (<see cref="Line"/>, <see cref="Column"/>) and, wrapping at the right edge, ends
/// <see cref="EndRow"/> rows further down at <see cref="EndColumn"/>. <see cref="ShiftRows"/> is how
/// far the screen is moved up so a composition wrapping past the bottom row stays in view.
/// </summary>
internal readonly record struct TerminalCompositionFlow(
    int Line,
    int Column,
    int EndRow,
    int EndColumn,
    int ShiftRows)
{
    public bool IsEmpty => EndRow == 0 && EndColumn <= Column;
}
