using System.IO;
using Terminal.Settings;

namespace Terminal.Tests;

public sealed class TerminalFontCatalogTests
{
    [Fact]
    public void BuildAvailableFontFamilyNamesKeepsPreferredFontsFirst()
    {
        IReadOnlyList<string> fontFamilies = TerminalFontCatalog.BuildAvailableFontFamilyNames(
        [
            "Consolas",
            "Arial",
            "Cascadia Mono",
            "Fira Code"
        ]);

        Assert.Equal(
            ["Cascadia Mono", "Consolas", "Fira Code", "Arial"],
            fontFamilies);
    }

    [Fact]
    public void NormalizeFontFamilyNameMatchesAvailableFontsCaseInsensitively()
    {
        string normalized = TerminalFontCatalog.NormalizeFontFamilyName(
            "consolas",
            ["Cascadia Mono", "Consolas", "Arial"]);

        Assert.Equal("Consolas", normalized);
    }

    [Fact]
    public void NormalizeFontFamilyNameFallsBackToFirstAvailableChoice()
    {
        string normalized = TerminalFontCatalog.NormalizeFontFamilyName(
            "Missing Font",
            ["Cascadia Mono", "Consolas"]);

        Assert.Equal("Cascadia Mono", normalized);
    }

    [Fact]
    public void PinnedSourceNamesTheFileInTheWindowsFontsFolder()
    {
        string folder = Directory.CreateTempSubdirectory("terminal fonts").FullName;
        try
        {
            Assert.Equal("Cascadia Mono", TerminalFontCatalog.PinnedSource("Cascadia Mono", folder));

            File.WriteAllText(Path.Combine(folder, "CascadiaMono.ttf"), "");
            Assert.Equal(
                new Uri(Path.Combine(folder, "CascadiaMono.ttf")).AbsoluteUri + "#Cascadia Mono",
                TerminalFontCatalog.PinnedSource("Cascadia Mono", folder));
            Assert.Equal("Consolas", TerminalFontCatalog.PinnedSource("Consolas", folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
