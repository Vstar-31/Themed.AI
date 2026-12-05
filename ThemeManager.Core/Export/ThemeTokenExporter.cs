using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ThemeManager.Core.Models;

namespace ThemeManager.Core.Export;

public enum TokenFormat
{
    CssVariables,
    Tailwind,
    StyleDictionary,
    WinUiResources,
    TokensStudio,
}

/// <summary>Exported text plus a suggested file name. <see cref="Warnings"/> lists anything that was replaced or left out.</summary>
public sealed record TokenExportResult(string Content, string FileName, string MediaType, IReadOnlyList<string> Warnings);

/// <summary>
/// Turns a <see cref="CozyTheme"/> into design-token files for other tools. Pure text in, text out: no file, UI or
/// window access. Output is deterministic (fixed order, invariant culture, LF line endings). Colors are validated and
/// every name or value that reaches the output is restricted to a safe character set, so a theme can never inject
/// markup or code into an exported file.
/// </summary>
public static class ThemeTokenExporter
{
    private static readonly (string Key, Func<CozyTheme, string> Get, string Default)[] ColorTokens =
    {
        ("background-base", t => t.BackgroundBase, CozyDefaults.Linen),
        ("background-alt", t => t.BackgroundAlt, CozyDefaults.Khaki),
        ("surface", t => t.Surface, CozyDefaults.Camel),
        ("accent-primary", t => t.AccentPrimary, CozyDefaults.Cocoa),
        ("accent-strong", t => t.AccentStrong, CozyDefaults.Espresso),
        ("text-primary", t => t.TextPrimary, CozyDefaults.TextPrimary),
        ("text-muted", t => t.TextMuted, CozyDefaults.TextMuted),
        ("border-subtle", t => t.BorderSubtle, CozyDefaults.BorderSubtle),
    };

    private static readonly Regex HexPattern = new(@"^#?([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$", RegexOptions.Compiled);
    private static readonly Regex NumberPattern = new(@"^-?\d{1,9}(\.\d{1,6})?$", RegexOptions.Compiled);
    private static readonly Regex SafeTextPattern = new(@"^[A-Za-z0-9 #%.,()/_+\-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex UnsafeNameChars = new(@"[^\p{L}\p{N} _.'\-]", RegexOptions.Compiled);

    private sealed record Token(string Key, string Kind, string Value);

    private sealed class Model
    {
        public string Name = "Untitled Theme";
        public string Slug = "theme";
        public List<Token> Colors = new();
        public List<Token> Scales = new();
        public List<Token> Custom = new();
        public List<string> Warnings = new();
    }

    public static IReadOnlyList<TokenFormat> Formats { get; } = Enum.GetValues<TokenFormat>();

    public static string DisplayName(TokenFormat format) => format switch
    {
        TokenFormat.CssVariables => "CSS variables",
        TokenFormat.Tailwind => "Tailwind config (v3)",
        TokenFormat.StyleDictionary => "Style Dictionary (DTCG JSON)",
        TokenFormat.WinUiResources => "WinUI resource dictionary",
        TokenFormat.TokensStudio => "Figma (Tokens Studio JSON)",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static TokenExportResult Export(CozyTheme theme, TokenFormat format)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var m = Build(theme);
        return format switch
        {
            TokenFormat.CssVariables => new(Css(m), $"{m.Slug}.tokens.css", "text/css", m.Warnings),
            TokenFormat.Tailwind => new(Tailwind(m), $"{m.Slug}.tailwind.js", "text/javascript", m.Warnings),
            TokenFormat.StyleDictionary => new(StyleDictionary(m), $"{m.Slug}.tokens.json", "application/json", m.Warnings),
            TokenFormat.WinUiResources => new(WinUi(m), $"{m.Slug}.Theme.xaml", "application/xaml+xml", m.Warnings),
            TokenFormat.TokensStudio => new(TokensStudio(m), $"{m.Slug}.tokens-studio.json", "application/json", m.Warnings),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
    }

    // ---- model -----------------------------------------------------------------------------------------------

    private static Model Build(CozyTheme theme)
    {
        var m = new Model { Name = CleanName(theme.Name) };
        m.Slug = Kebab(m.Name);
        if (m.Slug.Length == 0) m.Slug = "theme";

        foreach (var (key, get, def) in ColorTokens)
        {
            var raw = get(theme);
            if (TryHex(raw, out var hex)) m.Colors.Add(new(key, "color", hex));
            else
            {
                m.Warnings.Add($"{key}: \"{Shorten(raw)}\" is not a hex color; used the default {def}.");
                m.Colors.Add(new(key, "color", def));
            }
        }

        m.Scales.Add(new("radius", "number", Scale(theme.CornerRadiusScale, "corner radius scale", m.Warnings)));
        m.Scales.Add(new("density", "number", Scale(theme.DensityScale, "density scale", m.Warnings)));

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in (theme.CustomTokens ?? new()).OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var key = Kebab(kv.Key);
            if (key.Length == 0) { m.Warnings.Add($"custom token \"{Shorten(kv.Key)}\" has no usable name and was left out."); continue; }
            if (!seen.Add(key)) { m.Warnings.Add($"custom token \"{Shorten(kv.Key)}\" repeats the name \"{key}\" and was left out."); continue; }

            var value = (kv.Value ?? string.Empty).Trim();
            if (TryHex(value, out var hex)) m.Custom.Add(new(key, "color", hex));
            else if (NumberPattern.IsMatch(value)) m.Custom.Add(new(key, "number", value));
            else if (SafeTextPattern.IsMatch(value)) m.Custom.Add(new(key, "string", value));
            else m.Warnings.Add($"custom token \"{key}\" has a value with unsupported characters and was left out.");
        }
        return m;
    }

    private static bool TryHex(string? raw, out string hex)
    {
        hex = "";
        var match = HexPattern.Match((raw ?? string.Empty).Trim());
        if (!match.Success) return false;
        var digits = match.Groups[1].Value;
        if (digits.Length == 3) digits = $"{digits[0]}{digits[0]}{digits[1]}{digits[1]}{digits[2]}{digits[2]}";
        else if (digits.Length == 8) digits = digits[2..]; // AARRGGBB, same reading as CozyTheme.NormalizeHex
        hex = "#" + digits.ToUpperInvariant();
        return true;
    }

    private static string Scale(double value, string label, List<string> warnings)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
        {
            warnings.Add($"{label} is not a usable number; used 1.");
            value = 1;
        }
        return Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string CleanName(string? name)
    {
        var s = UnsafeNameChars.Replace(name ?? string.Empty, " ");
        s = Regex.Replace(s, @"\s+", " ").Trim().Replace("--", "-");
        if (s.Length > 80) s = s[..80].TrimEnd();
        return s.Length == 0 ? "Untitled Theme" : s;
    }

    private static string Kebab(string? s)
    {
        var k = Regex.Replace((s ?? string.Empty).ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        return k.Length > 48 ? k[..48].TrimEnd('-') : k;
    }

    private static string Pascal(string kebab) =>
        string.Concat(kebab.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    private static string Shorten(string? s)
    {
        var t = Regex.Replace(s ?? string.Empty, @"[\p{C}]", "?");
        return t.Length > 24 ? t[..24] + "..." : t;
    }

    // ---- writers ---------------------------------------------------------------------------------------------

    private static string Css(Model m)
    {
        var sb = new StringBuilder();
        sb.Append("/* ").Append(m.Name).Append(" - exported by Themed.AI */\n:root {\n");
        foreach (var t in m.Colors) sb.Append("  --theme-").Append(t.Key).Append(": ").Append(t.Value).Append(";\n");
        foreach (var t in m.Scales) sb.Append("  --theme-").Append(t.Key).Append("-scale: ").Append(t.Value).Append(";\n");
        foreach (var t in m.Custom) sb.Append("  --theme-custom-").Append(t.Key).Append(": ").Append(t.Value).Append(";\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string Tailwind(Model m)
    {
        var sb = new StringBuilder();
        sb.Append("/** ").Append(m.Name).Append(" - exported by Themed.AI. Tailwind v3 config. */\n");
        sb.Append("module.exports = {\n  theme: {\n    extend: {\n      colors: {\n        theme: {\n");
        foreach (var t in m.Colors) sb.Append("          '").Append(t.Key).Append("': '").Append(t.Value).Append("',\n");
        foreach (var t in m.Custom)
        {
            if (t.Kind == "color") sb.Append("          'custom-").Append(t.Key).Append("': '").Append(t.Value).Append("',\n");
            else m.Warnings.Add($"Tailwind: custom token \"{t.Key}\" is not a color and was left out.");
        }
        sb.Append("        },\n      },\n    },\n  },\n};\n");
        return sb.ToString();
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            write(w);
        return Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n") + "\n";
    }

    private static void JsonToken(Utf8JsonWriter w, string name, Token t, string valueProp, string typeProp, bool tokensStudio)
    {
        w.WriteStartObject(name);
        if (t.Kind == "number")
        {
            w.WriteNumber(valueProp, decimal.Parse(t.Value, CultureInfo.InvariantCulture));
            w.WriteString(typeProp, tokensStudio ? "other" : "number");
        }
        else
        {
            w.WriteString(valueProp, t.Value);
            w.WriteString(typeProp, t.Kind == "color" ? "color" : tokensStudio ? "other" : "string");
        }
        w.WriteEndObject();
    }

    private static void JsonGroups(Utf8JsonWriter w, Model m, string valueProp, string typeProp, bool tokensStudio)
    {
        w.WriteStartObject("color");
        foreach (var t in m.Colors) JsonToken(w, t.Key, t, valueProp, typeProp, tokensStudio);
        w.WriteEndObject();
        w.WriteStartObject("scale");
        foreach (var t in m.Scales) JsonToken(w, t.Key, t, valueProp, typeProp, tokensStudio);
        w.WriteEndObject();
        if (m.Custom.Count > 0)
        {
            w.WriteStartObject("custom");
            foreach (var t in m.Custom) JsonToken(w, t.Key, t, valueProp, typeProp, tokensStudio);
            w.WriteEndObject();
        }
    }

    private static string StyleDictionary(Model m) => Json(w =>
    {
        w.WriteStartObject();
        w.WriteStartObject("theme");
        w.WriteString("$description", m.Name);
        JsonGroups(w, m, "$value", "$type", tokensStudio: false);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    private static string TokensStudio(Model m) => Json(w =>
    {
        w.WriteStartObject();
        w.WriteStartObject("theme");
        JsonGroups(w, m, "value", "type", tokensStudio: true);
        w.WriteEndObject();
        w.WriteStartArray("$themes");
        w.WriteEndArray();
        w.WriteStartObject("$metadata");
        w.WriteStartArray("tokenSetOrder");
        w.WriteStringValue("theme");
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
    });

    private static string WinUi(Model m)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        sb.Append("<!-- ").Append(m.Name).Append(" - exported by Themed.AI -->\n");
        sb.Append("<ResourceDictionary\n    xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"\n    xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\n");
        foreach (var t in m.Colors) XamlColor(sb, "Theme" + Pascal(t.Key), t.Value);
        foreach (var t in m.Scales) sb.Append("  <x:Double x:Key=\"Theme").Append(Pascal(t.Key)).Append("Scale\">").Append(t.Value).Append("</x:Double>\n");
        foreach (var t in m.Custom)
        {
            var key = "ThemeCustom" + Pascal(t.Key);
            if (t.Kind == "color") XamlColor(sb, key, t.Value);
            else if (t.Kind == "number") sb.Append("  <x:Double x:Key=\"").Append(key).Append("\">").Append(t.Value).Append("</x:Double>\n");
            else sb.Append("  <x:String x:Key=\"").Append(key).Append("\">").Append(SecurityElement.Escape(t.Value)).Append("</x:String>\n");
        }
        sb.Append("</ResourceDictionary>\n");
        return sb.ToString();
    }

    private static void XamlColor(StringBuilder sb, string key, string hex)
    {
        sb.Append("  <Color x:Key=\"").Append(key).Append("Color\">#FF").Append(hex[1..]).Append("</Color>\n");
        sb.Append("  <SolidColorBrush x:Key=\"").Append(key).Append("Brush\" Color=\"{StaticResource ").Append(key).Append("Color}\" />\n");
    }
}
