using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Terminal.Sessions;

/// <summary>本物の pwsh を ConPTY で起こし、最初の出力と最初のプロンプトまでの時間を測る（引数 shell）。</summary>
static class ShellBenchmark
{
    public static void Run()
    {
        Console.WriteLine($"{"起こし方",-34}{"生成",8}{"最初の出力",10}{"プロンプト",10}   中央値 ms");
        Measure("cmd", "cmd.exe", ">");
        Measure("pwsh -NoProfile", "pwsh.exe -NoLogo -NoProfile", "> ");
        Measure("pwsh -NoProfile + 印", ShellIntegration.PrepareLaunch("pwsh.exe -NoLogo -NoProfile"), "\u001b]133;B");
        Measure("pwsh", "pwsh.exe -NoLogo", "> ");
        Measure("pwsh + 印（いまのタブ）", ShellIntegration.PrepareLaunch("pwsh.exe -NoLogo"), "\u001b]133;B");
    }

    private static void Measure(string name, string command, string prompt)
    {
        var rows = new List<(double Created, double First, double Prompt)>();
        for (int i = 0; i < 6; i++)
        {
            long start = Stopwatch.GetTimestamp();
            double first = 0, done = 0;
            var ready = new ManualResetEventSlim();
            string seen = "";
            using var session = new ConPtySession(140, 50, command, Environment.CurrentDirectory, new Dictionary<string, string?>());
            session.OutputReceived += (_, text) =>
            {
                double now = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                seen += text;
                if (first == 0) first = now;
                if (!ready.IsSet && seen.Contains(prompt)) { done = now; ready.Set(); }
                if (text.Contains("\u001b[6n")) session.Write("\u001b[1;1R");
                if (text.Contains("\u001b[c")) session.Write("\u001b[?61c");
            };
            session.Start();
            double created = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!ready.Wait(8000)) done = double.NaN;
            if (i > 0) rows.Add((created, first, done));
        }

        static double Mid(IEnumerable<double> v) => v.Order().ElementAt(2);
        Console.WriteLine($"{name,-34}{Mid(rows.Select(r => r.Created)),8:F0}{Mid(rows.Select(r => r.First)),10:F0}{Mid(rows.Select(r => r.Prompt)),10:F0}");
    }
}
