using Microsoft.Win32.SafeHandles;
using System.Text;

namespace Terminal.Sessions;

internal sealed class ConPtyIoPump : IAsyncDisposable
{
    private readonly object _writeLock = new();
    private readonly Stream _input;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _readTask;
    private int _disposed;

    internal ConPtyIoPump(SafeFileHandle input, SafeFileHandle output)
        : this(new FileStream(input, FileAccess.Write, 4096, false), new FileStream(output, FileAccess.Read, 4096, false)) { }

    internal ConPtyIoPump(Stream input, Stream output)
    {
        _input = input;
        _writer = new StreamWriter(input, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        _reader = new StreamReader(output, new UTF8Encoding(false));
    }

    internal Task Start(Action<string> outputReceived)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        // 同期読み取りは端末が静かな間ずっと止まる。パイプの完了通知に使う
        // スレッドプールを、開いた端末の数だけ占有しないようにする。
        return _readTask ??= Task.Factory.StartNew(
            () => ReadLoop(outputReceived), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal void Write(string input) { lock (_writeLock) { _writer.Write(input); _writer.Flush(); } }
    internal void Write(ReadOnlySpan<byte> input) { lock (_writeLock) { _writer.Flush(); _input.Write(input); _input.Flush(); } }

    internal void TryRequestShellExit()
    {
        try { lock (_writeLock) { _writer.Flush(); _input.WriteByte(0x03); _input.Flush(); _writer.Write("exit\r\n"); _writer.Flush(); } }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cancellation.Cancel();
        DisposeQuietly(_writer); DisposeQuietly(_input); DisposeQuietly(_reader);
        if (_readTask is not null) { try { await _readTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { } }
        _cancellation.Dispose();
    }

    private void ReadLoop(Action<string> outputReceived)
    {
        char[] buffer = new char[4096];
        // A read can stop between the halves of a surrogate pair. Whoever encodes the chunk next (the
        // resident host sends it over a pipe) would turn each half into U+FFFD, so the first half is
        // kept back and leads the next chunk.
        int held = 0;
        while (!_cancellation.IsCancellationRequested)
        {
            int read;
            try { read = _reader.Read(buffer, held, buffer.Length - held); } catch { return; }
            if (read == 0)
            {
                if (held > 0) outputReceived(new string(buffer, 0, held));
                return;
            }

            int length = held + read;
            held = char.IsHighSurrogate(buffer[length - 1]) ? 1 : 0;
            if (length > held) outputReceived(new string(buffer, 0, length - held));
            if (held > 0) buffer[0] = buffer[length - 1];
        }
    }

    private static void DisposeQuietly(IDisposable value) { try { value.Dispose(); } catch { } }
}
