namespace Terminal.Rendering;

/// <summary>
/// Turns wheel deltas into whole steps. A notched wheel sends 120 per notch, but a touchpad or a high-resolution
/// wheel sends many small deltas for the same distance; counting each event as a notch scrolls several times too far.
/// The part that does not fill a step is kept for the next event, and dropped when the direction reverses.
/// </summary>
internal sealed class TerminalWheelAccumulator
{
    public const int NotchDelta = 120;

    private long _remainder;

    /// <summary>The signed number of steps completed by <paramref name="delta"/>, at <paramref name="stepsPerNotch"/> steps a notch.</summary>
    public int Add(int delta, int stepsPerNotch = 1)
    {
        long amount = (long)delta * stepsPerNotch;
        if (Math.Sign(amount) * Math.Sign(_remainder) < 0)
        {
            _remainder = 0;
        }

        _remainder += amount;
        long steps = _remainder / NotchDelta;
        _remainder -= steps * NotchDelta;
        return (int)steps;
    }
}
