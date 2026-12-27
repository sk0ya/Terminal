using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Terminal.Buffer;
using Terminal.Rendering;

/// <summary>
/// 実際の描画面を場面ごとに 1 フレームずつ描かせ、UI スレッドの時間と割り当てを段階別に測る
/// （引数 surface で実行）。描画スレッドと GPU の時間は含まない。
/// </summary>
static class SurfaceBenchmark
{
    private const int Columns = 140;
    private const int Rows = 50;
    private const int Frames = 200;
    private const int WarmupFrames = 40;

    public static void Run()
    {
        var thread = new Thread(RunCore);
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private static void RunCore()
    {
        foreach (bool report in new[] { false, true })
        {
            _report = report;
            RunAll();
        }
    }

    private static bool _report;

    private static void RunAll()
    {
        if (_report)         Console.WriteLine($"{"場面",-28}{"解析",8}{"写し",8}{"更新",8}{"描画",8}{"計ms",8}{"p95ms",8}{"KB/枚",9}");
        Measure("1 文字ずつ入力", scrollback: 200, limit: 10_000, alternate: false, i => "x" + (i % 100 == 99 ? "\r\x1b[K" : ""));
        Measure("出力 1 行（履歴 余裕）", 200, 10_000, false, i => "\r\n" + Line(i));
        Measure("出力 1 行（履歴 満杯）", 10_100, 10_000, false, i => "\r\n" + Line(i));
        Measure("出力 10 行（履歴 満杯）", 10_100, 10_000, false,
            i => string.Concat(Enumerable.Range(i * 10, 10).Select(n => "\r\n" + Line(n))));
        Measure("代替画面 1 行スクロール", 0, 10_000, true, i => Screen(i));
        Measure("代替画面 全行が変わる", 0, 10_000, true, i => Screen(i * Rows));
        MeasureWheel();
    }

    private static void MeasureWheel()
    {
        (AnsiTerminalBuffer buffer, TerminalSurfaceControl surface) = Create(2_000, 10_000, false);
        Report("履歴を 3 行ずつさかのぼる", i =>
        {
            surface.SetVerticalOffset(surface.VerticalOffset - (3 * surface.GetCellRect(0, 0).Height));
            return (0, 0, 0);
        }, surface);
        GC.KeepAlive(buffer);
    }

    private static void Measure(string name, int scrollback, int limit, bool alternate, Func<int, string> output)
    {
        (AnsiTerminalBuffer buffer, TerminalSurfaceControl surface) = Create(scrollback, limit, alternate);
        Report(name, i =>
        {
            string text = output(i);
            long start = Stopwatch.GetTimestamp();
            buffer.Process(text);
            long parsed = Stopwatch.GetTimestamp();
            var snapshot = buffer.CreateRenderSnapshot(showCursor: false);
            long copied = Stopwatch.GetTimestamp();
            surface.UpdateSnapshot(snapshot);
            surface.SetVerticalOffset(double.MaxValue);
            long updated = Stopwatch.GetTimestamp();
            return (Ms(start, parsed), Ms(parsed, copied), Ms(copied, updated));
        }, surface);
    }

    private static void Report(string name, Func<int, (double Parse, double Copy, double Update)> frame, TerminalSurfaceControl surface)
    {
        var rows = new (double Parse, double Copy, double Update, double Render)[Frames];
        long allocated = 0;
        for (int i = 0; i < WarmupFrames + Frames; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var (parse, copy, update) = frame(i);
            long start = Stopwatch.GetTimestamp();
            surface.UpdateLayout();
            double render = Ms(start, Stopwatch.GetTimestamp());
            if (i >= WarmupFrames)
            {
                rows[i - WarmupFrames] = (parse, copy, update, render);
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }
        }

        double[] totals = rows.Select(r => r.Parse + r.Copy + r.Update + r.Render).Order().ToArray();
        static double Median(System.Collections.Generic.IEnumerable<double> values) => values.Order().ElementAt(Frames / 2);
        if (_report) Console.WriteLine(
            $"{name,-28}{Median(rows.Select(r => r.Parse)),8:F2}{Median(rows.Select(r => r.Copy)),8:F2}" +
            $"{Median(rows.Select(r => r.Update)),8:F2}{Median(rows.Select(r => r.Render)),8:F2}" +
            $"{totals[Frames / 2],8:F2}{totals[Frames * 95 / 100],8:F2}{allocated / 1024.0 / Frames,9:F0}");
    }

    private static (AnsiTerminalBuffer, TerminalSurfaceControl) Create(int scrollback, int limit, bool alternate)
    {
        var buffer = new AnsiTerminalBuffer(Columns, Rows, limit);
        var text = new StringBuilder();
        for (int i = 0; i < scrollback; i++)
        {
            text.Append("\r\n").Append(Line(i));
        }

        if (alternate)
        {
            text.Append("\x1b[?1049h").Append(Screen(0));
        }

        buffer.Process(text.ToString());
        var surface = new TerminalSurfaceControl
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 14,
        };
        surface.UpdateSnapshot(buffer.CreateRenderSnapshot(showCursor: false));
        surface.Measure(new Size(1300, 900));
        surface.Arrange(new Rect(0, 0, 1300, 900));
        surface.SetVerticalOffset(double.MaxValue);
        surface.UpdateLayout();
        return (buffer, surface);
    }

    private static string Screen(int first) =>
        "\x1b[H" + string.Join("\r\n", Enumerable.Range(first, Rows).Select(n => Line(n) + "\x1b[K"));

    // 色分けされたコードと日本語が混ざる、普段の画面に近い行
    private static string Line(int n) => (n % 4) switch
    {
        0 => $"\x1b[90m{n,6}\x1b[0m \x1b[34mpublic\x1b[0m \x1b[36mvoid\x1b[0m Method{n}(\x1b[34mint\x1b[0m value, \x1b[34mstring\x1b[0m name) => _items.Add(value);",
        1 => $"\x1b[90m{n,6}\x1b[0m   \x1b[32m// 行番号 {n} の描画を確かめるための日本語のコメントです\x1b[0m",
        2 => $"\x1b[90m{n,6}\x1b[0m ● Read(src/Loomo.App/Views/File{n}.cs) \x1b[2m⎿  {n * 7} lines\x1b[0m",
        _ => $"\x1b[48;2;30;60;30m{n,6} + return \x1b[1mvalue\x1b[22m + {n};\x1b[0m",
    };

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
}
