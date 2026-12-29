using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Terminal.Buffer;
using Terminal.Sessions;
using Terminal.Tabs;

/// <summary>
/// 端末ビューを丸ごと画面の外の窓に置き、窓の大きさを変える 1 歩（引数 resize）と、
/// タブを作ってから最初の出力が描かれるまで（引数 startup）を測る。シェルは偽物なので、シェル自身の時間は含まない。
/// </summary>
static class TabViewBenchmark
{
    public static void Run(string mode)
    {
        var thread = new Thread(() =>
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            if (mode == "startup") RunStartup(); else RunResize();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private static void RunStartup()
    {
        Console.WriteLine($"{"回",4}{"生成",10}{"初回配置",10}{"出力→描画",12}");
        var window = NewWindow();
        window.Show();
        for (int i = 0; i < 6; i++)
        {
            var session = new FakeSession();
            long start = Stopwatch.GetTimestamp();
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory) { SessionFactory = _ => session };
            long built = Stopwatch.GetTimestamp();
            window.Content = view;
            window.UpdateLayout();
            long laid = Stopwatch.GetTimestamp();
            PumpUntil(() => session.Started);
            long ready = Stopwatch.GetTimestamp();
            session.Emit("PS C:\\> ");
            Pump();
            long drawn = Stopwatch.GetTimestamp();
            Console.WriteLine($"{i + 1,4}{Ms(start, built),10:F1}{Ms(built, laid),10:F1}{Ms(ready, drawn),12:F1}   （起動待ち {Ms(laid, ready):F1}）");
        }
    }

    private static void RunResize()
    {
        Console.WriteLine($"{"場面",-30}{"中央ms",9}{"p95ms",9}{"最大ms",9}{"KB/歩",9}{"GC0/1/2",12}");
        foreach (var (name, lines, wrap) in new[] { ("履歴なし", 0, false), ("履歴 1 万行（短い行）", 10_000, false), ("履歴 1 万行（折り返す行）", 10_000, true) })
        {
            foreach (string axis in new[] { "幅", "高さ" })
            {
                var window = NewWindow();
                var session = new FakeSession();
                window.Content = new TerminalTabView("cmd.exe", Environment.CurrentDirectory) { SessionFactory = _ => session };
                window.Show();
                PumpUntil(() => session.Started);
                session.Emit(string.Concat(Enumerable.Range(0, Math.Max(lines, 40)).Select(n => Line(n, wrap) + "\r\n")) + "PS C:\\> ");
                Pump(); Pump();
                Measure($"{name} {axis}", window, axis == "幅");
                window.Close();
            }
        }
    }

    private static void Measure(string name, Window window, bool width)
    {
        const int warmup = 40, steps = 160;
        var times = new double[steps];
        long allocated = 0;
        int[] gc = new int[3];
        for (int i = 0; i < warmup + steps; i++)
        {
            if (i == warmup)
            {
                allocated = GC.GetTotalAllocatedBytes();
                for (int g = 0; g < 3; g++) gc[g] = GC.CollectionCount(g);
            }

            // 1300 → 700 → 1300 と 1 歩 10px ずつ行き来する
            int phase = i % 120;
            double offset = (phase < 60 ? phase : 120 - phase) * 10;
            long start = Stopwatch.GetTimestamp();
            if (width) window.Width = 1300 - offset; else window.Height = 1000 - offset;
            window.UpdateLayout();
            Pump();
            if (i >= warmup) times[i - warmup] = Ms(start, Stopwatch.GetTimestamp());
        }

        allocated = (GC.GetTotalAllocatedBytes() - allocated) / 1024 / steps;
        Array.Sort(times);
        Console.WriteLine($"{name,-30}{times[steps / 2],9:F2}{times[steps * 95 / 100],9:F2}{times[^1],9:F2}{allocated,9}" +
            $"{$"{GC.CollectionCount(0) - gc[0]}/{GC.CollectionCount(1) - gc[1]}/{GC.CollectionCount(2) - gc[2]}",12}");
    }

    private static Window NewWindow() => new()
    {
        Left = -20000, Top = -20000, Width = 1300, Height = 1000,
        ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
    };

    private static string Line(int n, bool wrap) =>
        $"\x1b[90m{n,6}\x1b[0m \x1b[34mpublic\x1b[0m void Method{n}(int value) // 日本語のコメント" + (wrap && n % 3 == 0 ? new string('x', 220) : "");

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    private static void PumpUntil(Func<bool> done)
    {
        var limit = Stopwatch.StartNew();
        while (!done() && limit.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
        Pump();
    }

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    private sealed class FakeSession : ITerminalSession
    {
        public volatile bool Started;
        public TerminalSessionCapabilities Capabilities { get; } = new(TerminalSessionKind.ConPty, SupportsResize: true, SupportsTerminalInput: true);
        public event EventHandler<string>? OutputReceived;
        public event EventHandler<int>? Exited { add { } remove { } }
        public void Emit(string text) => OutputReceived?.Invoke(this, text);
        public void Start() => Started = true;
        public void Write(string input) { }
        public void Write(byte[] input) { }
        public void Resize(short columns, short rows) { }
        public bool IsOutputStalled(TimeSpan initialOutputTimeout, TimeSpan idleOutputTimeout) => false;
        public bool TryForceUnlock(uint exitCode = 1) => true;
        public void Dispose() { }
        public System.Threading.Tasks.ValueTask DisposeAsync() => default;
    }
}
