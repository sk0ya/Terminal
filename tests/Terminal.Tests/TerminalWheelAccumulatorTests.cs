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
    public void ReversingDirectionDropsTheUnfinishedStep()
    {
        var wheel = new TerminalWheelAccumulator();
        Assert.Equal(0, wheel.Add(100));
        Assert.Equal(-1, wheel.Add(-120));
        Assert.Equal(0, wheel.Add(100));
        Assert.Equal(1, wheel.Add(20));
    }
}
