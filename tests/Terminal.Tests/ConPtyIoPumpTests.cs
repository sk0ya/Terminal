using System.IO;
using System.Text;
using Terminal.Sessions;

namespace Terminal.Tests;

public sealed class ConPtyIoPumpTests
{
    [Fact]
    public async Task OutputLoopDoesNotOccupyThreadPoolWorker()
    {
        using var output = new MemoryStream("入力"u8.ToArray());
        await using var pump = new ConPtyIoPump(new MemoryStream(), output);
        bool? onPool = null;
        await pump.Start(_ => onPool = Thread.CurrentThread.IsThreadPoolThread);
        Assert.False(onPool);
    }

    [Fact]
    public async Task NeverCutsASurrogatePairBetweenChunks()
    {
        // 1 文字ずらすので、4096 文字の区切りが必ずどこかの絵文字の真ん中に来る。
        string text = "a" + string.Concat(Enumerable.Repeat("\U0001F600", 6000));
        using var output = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var received = new List<string>();
        await using var pump = new ConPtyIoPump(new MemoryStream(), output);
        await pump.Start(received.Add);
        Assert.Equal(text, string.Concat(received));
        Assert.True(received.Count > 1);
        Assert.All(received, chunk => Assert.False(char.IsHighSurrogate(chunk[^1])));
    }

    [Fact]
    public async Task PumpsUtf8OutputAndWritesTextAndBytes()
    {
        using var input = new MemoryStream();
        using var output = new MemoryStream(Encoding.UTF8.GetBytes("hello 日本語"));
        var received = new List<string>();
        var pump = new ConPtyIoPump(input, output);
        await pump.Start(received.Add);
        pump.Write("abc");
        pump.Write([0x1b, 0x5b, 0x41]);
        Assert.Equal("hello 日本語", string.Concat(received));
        Assert.Equal("abc\u001b[A", Encoding.UTF8.GetString(input.ToArray()));
        await pump.DisposeAsync();
        await pump.DisposeAsync();
    }
}
