using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Terminal.Buffer;
using Terminal.Sessions;

namespace Terminal.Tests;

/// <summary>
/// クリックで動かすキーの数が、本物の PSReadLine で狙ったマスに着くか。折り返しと継続行の描き方・予測候補の色は
/// PSReadLine と ConPTY が決めるので、合成の出力では確かめられない。pwsh が無ければ何もしない。
/// </summary>
public sealed class TerminalPromptClickRealPwshTests
{
    [Fact]
    public void ArrowKeysLandOnTheClickedCell()
    {
        if (!IsOnPath("pwsh.exe"))
        {
            return;
        }

        var buffer = new AnsiTerminalBuffer(50, 20);
        var chunks = new ConcurrentQueue<string>();
        // 履歴はファイルへ残さない。予測候補は、この場で打った履歴から出させる。
        using var session = new ConPtySession(50, 20,
            "pwsh.exe -NoLogo -NoProfile -NoExit -Command \"Set-PSReadLineOption -HistorySaveStyle SaveNothing -PredictionSource History; function prompt { 'PS> ' }\"",
            Path.GetTempPath());
        session.OutputReceived += (_, s) =>
        {
            chunks.Enqueue(s);
            if (s.Contains("\u001b[6n", StringComparison.Ordinal))
            {
                session.Write("\u001b[1;1R");
            }
        };
        session.Start();

        bool PumpUntil(Func<bool> done, int timeoutMs = 15000)
        {
            var total = Stopwatch.StartNew();
            var quiet = Stopwatch.StartNew();
            while (total.ElapsedMilliseconds < timeoutMs)
            {
                while (chunks.TryDequeue(out string? chunk))
                {
                    buffer.Process(chunk);
                    quiet.Restart();
                }

                if (quiet.ElapsedMilliseconds >= 300 && done())
                {
                    return true;
                }

                Thread.Sleep(20);
            }

            return false;
        }

        string Row(int line) => buffer.GetScreenLineText(line - buffer.ScrollbackLineCount).TrimEnd();
        string Screen() => string.Join("\n", Enumerable.Range(0, 20).Select(row => buffer.GetScreenLineText(row).TrimEnd()));

        void Click(int line, int column, int expectedLine, int expectedColumn)
        {
            int? steps = buffer.CountPromptCursorSteps(line, column);
            Assert.True(steps is not null, $"({line},{column}) は入力の外と読まれた\n{Screen()}");
            session.Write(string.Concat(Enumerable.Repeat(steps > 0 ? "\u001b[C" : "\u001b[D", Math.Abs(steps!.Value))));
            Assert.True(
                PumpUntil(() => buffer.CursorAbsoluteLine == expectedLine && buffer.CursorColumn == expectedColumn, 5000),
                $"({expectedLine},{expectedColumn}) を狙って {steps} 回送ったら ({buffer.CursorAbsoluteLine},{buffer.CursorColumn})\n{Screen()}");
        }

        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine) == "PS>", 60000), "pwsh が始まらない\n" + Screen());

        // 1 行・全角
        session.Write("echo 日本語 abc");
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine).EndsWith("abc", StringComparison.Ordinal)), Screen());
        int line = buffer.CursorAbsoluteLine;
        Click(line, 5, line, 5);
        Click(line, 12, line, 11); // 「本」の右半分
        Click(line, 40, line, 19);
        session.Write("\r");
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine) == "PS>"), Screen());

        // 予測候補：候補の上を押しても確定しない
        session.Write("echo");
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine).EndsWith("abc", StringComparison.Ordinal)), "予測候補が出ない\n" + Screen());
        line = buffer.CursorAbsoluteLine;
        Click(line, 5, line, 5);
        Click(line, 14, line, 8);
        session.Write("\u0003");
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine) == "PS>"), Screen());

        // 折り返し
        string text = "'" + string.Concat(Enumerable.Range(0, 11).Select(n => $"word{n:00} ")) + "end'";
        session.Write(text);
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine).EndsWith("end'", StringComparison.Ordinal)), Screen());
        line = buffer.CursorAbsoluteLine;
        int endColumn = buffer.CursorColumn;
        Click(line - 1, 10, line - 1, 10);
        Click(line, 3, line, 3);
        Click(line, 45, line, endColumn);
        session.Write("\u0003");
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine) == "PS>"), Screen());

        // 継続行
        session.Write("if (1) {\r");
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine) == ">>"), Screen());
        session.Write("'inner'");
        Assert.True(PumpUntil(() => Row(buffer.CursorAbsoluteLine).EndsWith("inner'", StringComparison.Ordinal)), Screen());
        line = buffer.CursorAbsoluteLine;
        Click(line - 1, 7, line - 1, 7);
        Click(line, 5, line, 5);
        Click(line - 1, 40, line - 1, 12);
    }

    private static bool IsOnPath(string executable) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir.Trim(), executable)));
}
