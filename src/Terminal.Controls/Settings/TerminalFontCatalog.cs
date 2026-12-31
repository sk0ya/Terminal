using System.IO;
using System.Windows.Media;

namespace Terminal.Settings;

public static class TerminalFontCatalog
{
    public const string DefaultFontFamilyName = "Cascadia Mono";

    /// <summary>The default font, for the control's own XAML.</summary>
    public static FontFamily DefaultFontFamily { get; } = PinToWindowsFile(DefaultFontFamilyName);

    private static readonly string[] PreferredFontFamilyNames =
    [
        DefaultFontFamilyName,
        "Cascadia Code",
        "Consolas",
        "MS Gothic",
        "Lucida Console",
        "JetBrains Mono",
        "Fira Code",
        "Hack",
        "Courier New"
    ];

    private static readonly Lazy<IReadOnlyList<string>> AvailableFontFamilyNames = new(() =>
        BuildAvailableFontFamilyNames(Fonts.SystemFontFamilies.Select(fontFamily => fontFamily.Source)));

    public static IReadOnlyList<string> CreateFontFamilyNames()
    {
        return AvailableFontFamilyNames.Value;
    }

    public static string NormalizeFontFamilyName(string? fontFamilyName)
    {
        return NormalizeFontFamilyName(fontFamilyName, CreateFontFamilyNames());
    }

    public static FontFamily CreateFontFamily(string? fontFamilyName)
    {
        return PinToWindowsFile(NormalizeFontFamilyName(fontFamilyName));
    }

    /// <summary>
    /// Looked up by name, Cascadia resolves to the copy inside the Windows Terminal package, whose
    /// folder carries the package version. WPF remembers that path for the life of the process, so a
    /// Windows Terminal update deletes the file under a running terminal and every later draw throws
    /// FileNotFoundException. The copy in the Windows fonts folder stays put, so name that file.
    /// </summary>
    private static FontFamily PinToWindowsFile(string fontFamilyName)
    {
        return new FontFamily(PinnedSource(fontFamilyName, Environment.GetFolderPath(Environment.SpecialFolder.Fonts)));
    }

    internal static string PinnedSource(string fontFamilyName, string fontsFolder)
    {
        string? fileName = fontFamilyName.ToUpperInvariant() switch
        {
            "CASCADIA MONO" => "CascadiaMono.ttf",
            "CASCADIA CODE" => "CascadiaCode.ttf",
            _ => null,
        };
        if (fileName is null)
        {
            return fontFamilyName;
        }

        string path = Path.Combine(fontsFolder, fileName);
        return File.Exists(path) ? $"{new Uri(path).AbsoluteUri}#{fontFamilyName}" : fontFamilyName;
    }

    internal static string NormalizeFontFamilyName(string? fontFamilyName, IReadOnlyList<string> availableFontFamilies)
    {
        string? requested = fontFamilyName?.Trim();
        return availableFontFamilies.FirstOrDefault(name => string.Equals(name, requested, StringComparison.OrdinalIgnoreCase))
            ?? availableFontFamilies.FirstOrDefault()
            ?? DefaultFontFamilyName;
    }

    internal static IReadOnlyList<string> BuildAvailableFontFamilyNames(IEnumerable<string> installedFontFamilyNames)
    {
        StringComparer ignoreCase = StringComparer.OrdinalIgnoreCase;
        List<string> installed = [.. installedFontFamilyNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(ignoreCase)];
        List<string> preferred = [.. PreferredFontFamilyNames
            .Select(name => installed.Find(actual => ignoreCase.Equals(actual, name)))
            .OfType<string>()];
        return installed.Count == 0
            ? [DefaultFontFamilyName]
            : [.. preferred, .. installed.Except(preferred).OrderBy(name => name, ignoreCase)];
    }
}
