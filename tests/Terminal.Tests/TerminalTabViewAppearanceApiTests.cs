using System.Runtime.ExceptionServices;
using System.Reflection;
using System.Threading;
using System.Windows.Media;

using Terminal.Buffer;
using Terminal.Settings;
using Terminal.Tabs;

namespace Terminal.Tests;

public sealed class TerminalTabViewAppearanceApiTests
{
    [Fact]
    public void SetFontFamilyAndSizeExposeEffectiveValues()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);

            view.SetFontFamily("consolas");
            view.SetFontSize(100);

            Assert.Equal("Consolas", view.FontFamilyName);
            Assert.Equal(24, view.TerminalFontSize);
        });
    }

    [Fact]
    public void SetFontLigaturesEnabledTogglesEffectiveValue()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);

            Assert.False(view.FontLigaturesEnabled);

            view.SetFontLigaturesEnabled(true);
            Assert.True(view.FontLigaturesEnabled);

            view.SetFontLigaturesEnabled(false);
            Assert.False(view.FontLigaturesEnabled);
        });
    }

    [Fact]
    public void SetColorThemeExposesEffectiveTheme()
    {
        StaTestRunner.Run(() =>
        {
            var theme = new TerminalColorTheme(
                Colors.LightGray,
                Colors.DarkBlue,
                TerminalColorTheme.Default.AnsiPalette,
                Colors.Yellow,
                Color.FromArgb(0x55, 0x20, 0x40, 0x60));
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);

            view.SetColorTheme(theme);

            Assert.Same(theme, view.ColorTheme);
        });
    }

    [Fact]
    public void ReplacingTerminalBufferPreservesColorTheme()
    {
        StaTestRunner.Run(() =>
        {
            var theme = new TerminalColorTheme(
                Colors.LightGray,
                Colors.DarkBlue,
                TerminalColorTheme.Default.AnsiPalette,
                Colors.Yellow);
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);
            view.SetColorTheme(theme);

            var nextBuffer = new AnsiTerminalBuffer(80, 24);
            MethodInfo replaceTerminalBuffer = typeof(TerminalTabView).GetMethod(
                "ReplaceTerminalBuffer",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            replaceTerminalBuffer.Invoke(view, [nextBuffer]);

            Assert.Same(theme, nextBuffer.ColorTheme);
        });
    }


    [Fact]
    public void FontFamilyNameStaysANameWhenTheFontIsPinnedToAFile()
    {
        StaTestRunner.Run(() =>
        {
            var view = new TerminalTabView("cmd.exe", Environment.CurrentDirectory);

            string expected = TerminalFontCatalog.NormalizeFontFamilyName("Cascadia Code");
            view.SetFontFamily("Consolas");
            view.SetFontFamily("cascadia code");

            Assert.Equal(expected, view.FontFamilyName);
            Assert.Equal(expected, view.CreateSettingsSnapshot().FontFamilyName);
        });
    }
}
