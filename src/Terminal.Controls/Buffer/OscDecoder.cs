using System.Globalization;
using System.Text;
using System.Windows.Media;

namespace Terminal.Buffer;

internal readonly record struct OscCommand(string Command, string Value);

internal readonly record struct OscTaskbarProgress(int State, int Progress);

internal enum OscClipboardKind
{
    Invalid,
    Query,
    Set
}

internal readonly record struct OscClipboardPayload(
    OscClipboardKind Kind,
    string SelectionTargets,
    string? Text = null);

internal enum OscPaletteChangeKind
{
    Query,
    Set
}

internal readonly record struct OscPaletteChange(
    int Index,
    OscPaletteChangeKind Kind,
    Color Color = default);

internal readonly record struct OscPaletteReset(bool ResetAll, int[] Indices);

internal enum OscShellPayloadKind
{
    Unknown,
    CommandLine,
    Property,
    Zone
}

internal readonly record struct OscShellPayload(
    OscShellPayloadKind Kind,
    string? Value = null,
    string? PropertyName = null,
    ShellCommandZoneType? ZoneType = null,
    int? ExitCode = null);

internal static class OscDecoder
{
    public static OscCommand Decode(string payload)
    {
        (string command, string value) = Split(payload, ';');
        return new OscCommand(command, value);
    }

    private static (string Head, string Tail) Split(string text, char separator)
    {
        int index = text.IndexOf(separator);
        return index < 0 ? (text, string.Empty) : (text[..index], text[(index + 1)..]);
    }

    public static bool TryDecodeTaskbarProgress(string value, out OscTaskbarProgress progress)
    {
        progress = default;
        string[] parts = value.Split(';');
        if (parts.Length < 2 || !int.TryParse(parts[1], out int state) || state is < 0 or > 4)
        {
            return false;
        }

        int percentage = parts.Length >= 3 && int.TryParse(parts[2], out int raw) ? Math.Clamp(raw, 0, 100) : 0;
        progress = new OscTaskbarProgress(state, percentage);
        return true;
    }

    public static OscClipboardPayload DecodeClipboard(string value)
    {
        if (!value.Contains(';'))
        {
            return default;
        }

        (string targets, string payload) = Split(value, ';');
        string normalizedTargets = targets.Length == 0 ? "c" : targets;
        if (payload == "?")
        {
            return new OscClipboardPayload(OscClipboardKind.Query, normalizedTargets);
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(NormalizeBase64(payload));
            return new OscClipboardPayload(
                OscClipboardKind.Set,
                normalizedTargets,
                Encoding.UTF8.GetString(decoded));
        }
        catch (FormatException)
        {
            return default;
        }
    }

    public static OscPaletteChange[] DecodePaletteChanges(string value, int paletteLength)
    {
        string[] parts = value.Split(';');
        var changes = new List<OscPaletteChange>();
        for (int index = 0; index + 1 < parts.Length; index += 2)
        {
            if (!int.TryParse(parts[index], out int paletteIndex) ||
                paletteIndex < 0 ||
                paletteIndex >= paletteLength)
            {
                continue;
            }

            string colorSpec = parts[index + 1];
            if (colorSpec == "?")
            {
                changes.Add(new OscPaletteChange(paletteIndex, OscPaletteChangeKind.Query));
            }
            else if (TryParseColor(colorSpec, out Color color))
            {
                changes.Add(new OscPaletteChange(paletteIndex, OscPaletteChangeKind.Set, color));
            }
        }

        return changes.ToArray();
    }

    public static OscPaletteReset DecodePaletteReset(string value, int paletteLength)
    {
        if (value.Length == 0)
        {
            return new OscPaletteReset(ResetAll: true, []);
        }

        var indices = new List<int>();
        foreach (string part in value.Split(';'))
        {
            if (int.TryParse(part, out int paletteIndex) &&
                paletteIndex >= 0 &&
                paletteIndex < paletteLength)
            {
                indices.Add(paletteIndex);
            }
        }

        return new OscPaletteReset(ResetAll: false, indices.ToArray());
    }

    public static bool TryDecodeCurrentDirectory(string value, out string path)
    {
        path = value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out Uri? directoryUri) && directoryUri.IsFile)
        {
            string decoded = Uri.UnescapeDataString(directoryUri.AbsolutePath);
            path = decoded.Length >= 3 && decoded[0] == '/' && char.IsLetter(decoded[1]) && decoded[2] == ':'
                ? decoded[1..]
                : decoded;
        }

        return true;
    }

    /// <summary>
    /// ConEmu の OSC 9;9（作業フォルダーの申告）を読む。<paramref name="value"/> は OSC 9 の本体（<c>9;"C:\path"</c> の形）。
    /// Windows Terminal の手順や oh-my-posh の <c>osc99</c> はプロンプトのたびにこれを出す。デスクトップ通知と読むと、
    /// プロンプトのたびに通知が出てしまう（kitty 0.51.0 も同じ理由で作業フォルダーとして読む）。
    /// パスは引用符で囲まれていても、いなくても受け付ける。
    /// <paramref name="isConEmuDirectory"/> は本体が <c>9;</c> で始まるか（そうなら通知にしない）。返り値は絶対パスとして読めたか。
    /// </summary>
    public static bool TryDecodeConEmuCurrentDirectory(string value, out string path, out bool isConEmuDirectory)
    {
        path = string.Empty;
        isConEmuDirectory = value.StartsWith("9;", StringComparison.Ordinal);
        if (!isConEmuDirectory)
        {
            return false;
        }

        string raw = value[2..].Trim();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            raw = raw[1..^1];
        }

        if (raw.Length == 0 || !System.IO.Path.IsPathFullyQualified(raw))
        {
            return false;
        }

        path = raw;
        return true;
    }

    public static OscShellPayload DecodeShellIntegration(string value)
    {
        (string type, string parameters) = Split(value, ';');

        if (type == "E")
        {
            return new OscShellPayload(
                OscShellPayloadKind.CommandLine,
                Value: DecodeShellEscapes(parameters));
        }

        if (type == "P")
        {
            int equals = parameters.IndexOf('=');
            if (equals > 0)
            {
                return new OscShellPayload(
                    OscShellPayloadKind.Property,
                    Value: DecodeShellEscapes(parameters[(equals + 1)..]),
                    PropertyName: parameters[..equals]);
            }

            return default;
        }

        ShellCommandZoneType? zoneType = type switch
        {
            "A" => ShellCommandZoneType.PromptStart,
            "B" => ShellCommandZoneType.CommandStart,
            "C" => ShellCommandZoneType.CommandExecuted,
            "D" => ShellCommandZoneType.CommandDone,
            _ => null
        };
        if (zoneType is null)
        {
            return default;
        }

        bool hasExitCode = int.TryParse(Split(parameters, ';').Head, out int exitCode) && type == "D";
        return new OscShellPayload(OscShellPayloadKind.Zone, ZoneType: zoneType, ExitCode: hasExitCode ? exitCode : null);
    }

    public static bool TryParseColor(string spec, out Color color)
    {
        string[] components = [];
        int digits = spec.Length - 1;
        if (spec.StartsWith("rgb:", StringComparison.OrdinalIgnoreCase))
        {
            components = spec[4..].Split('/');
        }
        else if (spec.StartsWith('#') && digits is (3 or 6 or 9 or 12))
        {
            int length = digits / 3;
            components = [spec.Substring(1, length), spec.Substring(1 + length, length), spec.Substring(1 + (length * 2), length)];
        }

        if (components.Length == 3 &&
            TryParseHexColorComponent(components[0], out byte red) &&
            TryParseHexColorComponent(components[1], out byte green) &&
            TryParseHexColorComponent(components[2], out byte blue))
        {
            color = Color.FromRgb(red, green, blue);
            return true;
        }

        color = default;
        return false;
    }

    public static string FormatColor(Color color)
    {
        return $"rgb:{color.R:x2}{color.R:x2}/{color.G:x2}{color.G:x2}/{color.B:x2}{color.B:x2}";
    }

    public static string DecodeShellEscapes(string encoded)
    {
        if (encoded.IndexOf('\\') < 0)
        {
            return encoded;
        }

        var builder = new StringBuilder(encoded.Length);
        for (int index = 0; index < encoded.Length; index++)
        {
            char current = encoded[index];
            if (current == '\\' && index + 1 < encoded.Length)
            {
                char next = encoded[index + 1];
                if (next == '\\')
                {
                    builder.Append('\\');
                    index++;
                    continue;
                }

                if (next == 'x' && index + 3 < encoded.Length &&
                    byte.TryParse(
                        encoded.AsSpan(index + 2, 2),
                        NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture,
                        out byte code))
                {
                    builder.Append((char)code);
                    index += 3;
                    continue;
                }
            }

            builder.Append(current);
        }

        return builder.ToString();
    }

    private static bool TryParseHexColorComponent(string hex, out byte value)
    {
        if (hex.Length is < 1 or > 4 ||
            !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint raw))
        {
            value = 0;
            return false;
        }

        uint max = (1u << (hex.Length * 4)) - 1;
        value = (byte)Math.Round(raw * 255d / max);
        return true;
    }

    private static string NormalizeBase64(string payload)
    {
        int remainder = payload.Length % 4;
        return remainder == 0
            ? payload
            : payload.PadRight(payload.Length + (4 - remainder), '=');
    }
}
