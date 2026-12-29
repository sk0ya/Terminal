using Terminal.Rendering;

namespace Terminal.Tests;

public sealed class TerminalWheelAccumulatorTests
{
    [Theory]
    [InlineData(120, 1)]
    [InlineData(30, 4)]
    [InlineData(8, 15)]
    [InlineData(-8, 15)]
    public void OneNotchScrollsTheSameDistanceHoweverFinelyItIsSplit(int delta, int events)
    {
        var wheel = new TerminalWheelAccumulator();
        int lines = 0;
        for (int i = 0; i < events; i++)
        {
            lines += wheel.Add(delta, stepsPerNotch: 3);
        }

        Assert.Equal(Math.Sign(delta) * 3, lines);
    }

    [Fact]
    public void TheFirstSmallDeltaStepsAtOnceAndIsRepaidByTheRest()
    {
        var wheel = new TerminalWheelAccumulator();
        int[] steps = Enumerable.Range(0, 16).Select(i => wheel.Add(15, 1, 1000 + i)).ToArray();
        Assert.Equal(1, steps[0]);
        Assert.All(steps[1..15], step => Assert.Equal(0, step));
        Assert.Equal(1, steps[15]);
    }

    [Fact]
    public void ReversingOrPausingStartsANewTurn()
    {
        var wheel = new TerminalWheelAccumulator();
        Assert.Equal(1, wheel.Add(30, 1, 1000));
        Assert.Equal(-1, wheel.Add(-30, 1, 1010));
        Assert.Equal(0, wheel.Add(-30, 1, 1020));
        Assert.Equal(-1, wheel.Add(-30, 1, 1020 + TerminalWheelAccumulator.TurnGapMilliseconds + 1));
    }

    [Fact]
    public void NotchedWheelIsOneStepANotchAtAnySpeed()
    {
        var wheel = new TerminalWheelAccumulator();
        Assert.Equal(3, wheel.Add(120, 3, 1000));
        Assert.Equal(3, wheel.Add(120, 3, 1010));
        Assert.Equal(-6, wheel.Add(-240, 3, 5000));
    }
}
