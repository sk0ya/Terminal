namespace Terminal.Rendering;

/// <summary>
/// Turns wheel deltas into whole steps. A notched wheel sends 120 per notch, but a touchpad or a high-resolution
/// wheel sends many small deltas for the same distance; counting each event as a notch scrolls several times too far.
/// The first event of a turn (after a pause, or when the direction reverses) always completes a step, so the view answers
/// at once; that step is borrowed from the deltas that follow, so the turn as a whole covers the same distance.
/// </summary>
internal sealed class TerminalWheelAccumulator
{
    public const int NotchDelta = 120;

    /// <summary>A gap longer than this between two events starts a new turn.</summary>
    public const long TurnGapMilliseconds = 500;

    // What the turn has covered but not stepped yet; opposite in sign to the turn while a borrowed step is being repaid.
    private long _remainder;
    private int _direction;
    private long _lastTime;

    /// <summary>The signed number of steps completed by <paramref name="delta"/>, at <paramref name="stepsPerNotch"/> steps a notch.</summary>
    public int Add(int delta, int stepsPerNotch = 1) => Add(delta, stepsPerNotch, Environment.TickCount64);

    internal int Add(int delta, int stepsPerNotch, long time)
    {
        long amount = (long)delta * stepsPerNotch;
        if (amount == 0)
        {
            return 0;
        }

        int direction = Math.Sign(amount);
        bool starts = direction != _direction || time - _lastTime > TurnGapMilliseconds;
        _direction = direction;
        _lastTime = time;
        _remainder = starts ? amount : _remainder + amount;

        long steps = _remainder / NotchDelta;
        if (starts && steps == 0)
        {
            steps = direction;
        }

        _remainder -= steps * NotchDelta;
        return (int)steps;
    }
}
