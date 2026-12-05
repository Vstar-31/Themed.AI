using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ThemeManager.Core.Export;
using ThemeManager.Core.Models;

namespace ThemeManager.Tests;

public sealed class ThemeTokenExporterTests
{
    private static CozyTheme Sample(string name = "Warm Linen")
    {
        var t = CozyDefaults.CreateDefault();
        t.Name = name;
        return t;
    }

    [Fact]
    public void Css_ExactOutputForDefaultTheme()
    {
        var r = ThemeTokenExporter.Export(Sample(), TokenFormat.CssVariables);
        const string expected =
            "/* Warm Linen - exported by Themed.AI */\n:root {\n" +
            "  --theme-background-base: #F7F3EE;\n  --theme-background-alt: #E8DDD1;\n  --theme-surface: #C6AA92;\n" +
            "  --theme-accent-primary: #6A4937;\n  --theme-accent-strong: #3D2A21;\n  --theme-text-primary: #241A15;\n" +
            "  --theme-text-muted: #5D5048;\n  --theme-border-subtle: #CDBEAE;\n" +
            "  --theme-radius-scale: 1;\n  --theme-density-scale: 1;\n}\n";
        Assert.Equal(expected, r.Content);
        Assert.Equal("warm-linen.tokens.css", r.FileName);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void Tailwind_PutsColorsUnderThemeKey()
    {
        var r = ThemeTokenExporter.Export(Sample(), TokenFormat.Tailwind);
        Assert.Contains("module.exports = {", r.Content);
        Assert.Contains("          'accent-primary': '#6A4937',\n", r.Content);
        Assert.Equal("warm-linen.tailwind.js", r.FileName);
    }

    [Fact]
    public void WinUi_IsValidXamlWithColorBrushAndScaleResources()
    {
        var r = ThemeTokenExporter.Export(Sample(), TokenFormat.WinUiResources);
        var doc = XDocument.Parse(r.Content);
        Assert.Equal("ResourceDictionary", doc.Root!.Name.LocalName);
        Assert.Contains("<Color x:Key=\"ThemeBackgroundBaseColor\">#FFF7F3EE</Color>", r.Content);
        Assert.Contains("<SolidColorBrush x:Key=\"ThemeBackgroundBaseBrush\" Color=\"{StaticResource ThemeBackgroundBaseColor}\" />", r.Content);
        Assert.Contains("<x:Double x:Key=\"ThemeRadiusScale\">1</x:Double>", r.Content);
    }

    [Fact]
    public void StyleDictionary_UsesDtcgValueAndType()
    {
        var r = ThemeTokenExporter.Export(Sample(), TokenFormat.StyleDictionary);
        using var doc = JsonDocument.Parse(r.Content);
        var theme = doc.RootElement.GetProperty("theme");
        Assert.Equal("Warm Linen", theme.GetProperty("$description").GetString());
        var bg = theme.GetProperty("color").GetProperty("background-base");
        Assert.Equal("#F7F3EE", bg.GetProperty("$value").GetString());
        Assert.Equal("color", bg.GetProperty("$type").GetString());
        var radius = theme.GetProperty("scale").GetProperty("radius");
        Assert.Equal(1m, radius.GetProperty("$value").GetDecimal());
        Assert.Equal("number", radius.GetProperty("$type").GetString());
    }

    [Fact]
    public void TokensStudio_UsesSetNameAndMetadata()
    {
        var r = ThemeTokenExporter.Export(Sample(), TokenFormat.TokensStudio);
        using var doc = JsonDocument.Parse(r.Content);
        var surface = doc.RootElement.GetProperty("theme").GetProperty("color").GetProperty("surface");
        Assert.Equal("#C6AA92", surface.GetProperty("value").GetString());
        Assert.Equal("color", surface.GetProperty("type").GetString());
        Assert.Equal("theme", doc.RootElement.GetProperty("$metadata").GetProperty("tokenSetOrder")[0].GetString());
    }

    [Theory]
    [InlineData("abc", "#AABBCC")]
    [InlineData("#80112233", "#112233")]
    [InlineData("  #a1b2c3 ", "#A1B2C3")]
    public void Hex_IsNormalized(string input, string expected)
    {
        var t = Sample();
        t.Surface = input;
        var r = ThemeTokenExporter.Export(t, TokenFormat.CssVariables);
        Assert.Contains($"--theme-surface: {expected};", r.Content);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void InvalidColor_FallsBackToDefaultAndNeverReachesOutput()
    {
        var t = Sample();
        t.AccentPrimary = "red;}</style><script>x()</script>";
        foreach (var format in ThemeTokenExporter.Formats)
        {
            var r = ThemeTokenExporter.Export(t, format);
            Assert.DoesNotContain("<script", r.Content);
            Assert.DoesNotContain("x()", r.Content);
            Assert.DoesNotContain("red;}", r.Content);
            Assert.Contains("6A4937", r.Content);
            Assert.Contains(r.Warnings, w => w.StartsWith("accent-primary:"));
        }
    }

    [Fact]
    public void ThemeName_CannotBreakOutOfComments()
    {
        var t = Sample("x */ body{display:none} /* <script>alert(1)</script> -- y");
        var css = ThemeTokenExporter.Export(t, TokenFormat.CssVariables).Content;
        Assert.Equal(1, CountOf(css, "*/"));
        Assert.DoesNotContain("<script", css);
        var xaml = ThemeTokenExporter.Export(t, TokenFormat.WinUiResources).Content;
        XDocument.Parse(xaml);
        Assert.DoesNotContain("--", xaml.Split('\n')[1].Replace("<!--", "").Replace("-->", ""));
        JsonDocument.Parse(ThemeTokenExporter.Export(t, TokenFormat.StyleDictionary).Content).Dispose();
    }

    [Theory]
    [InlineData("***")]
    [InlineData("")]
    public void EmptyNames_BecomeUntitled(string name)
    {
        var r = ThemeTokenExporter.Export(Sample(name), TokenFormat.CssVariables);
        Assert.Equal("untitled-theme.tokens.css", r.FileName);
    }

    [Fact]
    public void CustomTokens_AreSortedClassifiedAndFiltered()
    {
        var t = Sample();
        t.CustomTokens = new Dictionary<string, string>
        {
            ["Brand Color"] = "#ff00aa",
            ["Corner"] = "2.5",
            ["Font"] = "Segoe UI",
            ["bad"] = "red;}",
            [""] = "x",
            ["brand-color"] = "#000",
        };
        var r = ThemeTokenExporter.Export(t, TokenFormat.CssVariables);
        Assert.Contains("  --theme-custom-brand-color: #FF00AA;\n  --theme-custom-corner: 2.5;\n  --theme-custom-font: Segoe UI;\n", r.Content);
        Assert.DoesNotContain("red;}", r.Content);
        Assert.Equal(3, r.Warnings.Count);

        var xaml = ThemeTokenExporter.Export(t, TokenFormat.WinUiResources).Content;
        XDocument.Parse(xaml);
        Assert.Contains("<x:Double x:Key=\"ThemeCustomCorner\">2.5</x:Double>", xaml);
        Assert.Contains("<x:String x:Key=\"ThemeCustomFont\">Segoe UI</x:String>", xaml);
    }

    [Fact]
    public void Tailwind_LeavesOutNonColorCustomTokensWithAWarning()
    {
        var t = Sample();
        t.CustomTokens = new Dictionary<string, string> { ["corner"] = "2.5", ["brand"] = "#112233" };
        var r = ThemeTokenExporter.Export(t, TokenFormat.Tailwind);
        Assert.Contains("'custom-brand': '#112233',", r.Content);
        Assert.DoesNotContain("corner", r.Content);
        Assert.Contains(r.Warnings, w => w.Contains("Tailwind: custom token \"corner\""));
    }

    [Fact]
    public void Numbers_UseInvariantCulture()
    {
        var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = comma;
            var t = Sample();
            t.CornerRadiusScale = 1.5;
            Assert.Contains("--theme-radius-scale: 1.5;", ThemeTokenExporter.Export(t, TokenFormat.CssVariables).Content);
            using var doc = JsonDocument.Parse(ThemeTokenExporter.Export(t, TokenFormat.StyleDictionary).Content);
            Assert.Equal(1.5m, doc.RootElement.GetProperty("theme").GetProperty("scale").GetProperty("radius").GetProperty("$value").GetDecimal());
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-2.0)]
    public void BadScales_FallBackToOne(double value)
    {
        var t = Sample();
        t.DensityScale = value;
        var r = ThemeTokenExporter.Export(t, TokenFormat.CssVariables);
        Assert.Contains("--theme-density-scale: 1;", r.Content);
        Assert.Contains(r.Warnings, w => w.StartsWith("density scale"));
    }

    [Fact]
    public void Output_IsDeterministicWithLfLineEndingsAndDoesNotChangeTheTheme()
    {
        var t = Sample();
        t.CustomTokens = new Dictionary<string, string> { ["b"] = "#111111", ["a"] = "#222222" };
        foreach (var format in ThemeTokenExporter.Formats)
        {
            var one = ThemeTokenExporter.Export(t, format).Content;
            var two = ThemeTokenExporter.Export(t, format).Content;
            Assert.Equal(one, two);
            Assert.DoesNotContain("\r", one);
        }
        Assert.Equal("b", t.CustomTokens.Keys.First());
    }

    private static int CountOf(string text, string needle)
    {
        int count = 0, i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { count++; i += needle.Length; }
        return count;
    }
}
