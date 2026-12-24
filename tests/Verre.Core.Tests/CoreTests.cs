using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Lyrics;
using Verre.Core.Physics;
using Xunit;

namespace Verre.Core.Tests;

public sealed class DampedSpringTests
{
    [Fact]
    public void Spring_ConvergesToTarget_AndSettles()
    {
        var spring = new DampedSpring(0.0, SpringConfig.NotchOpen);
        spring.SetTarget(1.0);

        for (int i = 0; i < 240; i++)
            spring.Step(1.0 / 120.0);

        Assert.True(spring.IsSettled);
        Assert.Equal(1.0, spring.Value, precision: 3);
        Assert.Equal(0.0, spring.Velocity, precision: 3);
    }

    [Fact]
    public void Spring_InterruptedMidFlight_ReversesSmoothlyWithoutTeleporting()
    {
        var spring = new DampedSpring(0.0, SpringConfig.NotchOpen);
        spring.SetTarget(1.0);

        for (int i = 0; i < 12; i++)
            spring.Step(1.0 / 120.0);

        double midValue = spring.Value;
        Assert.InRange(midValue, 0.1, 0.99);

        // Reverse target mid-flight with faster close config
        spring.SetTarget(0.0, SpringConfig.NotchClose);
        double nextValue = spring.Step(1.0 / 120.0);

        // Velocity continuity means it doesn't jump discontinuously to 0 on frame 1
        Assert.True(Math.Abs(nextValue - midValue) < 0.15);

        for (int i = 0; i < 240; i++)
            spring.Step(1.0 / 120.0);

        Assert.True(spring.IsSettled);
        Assert.Equal(0.0, spring.Value, precision: 3);
    }
}

public sealed class LrcParserTests
{
    [Fact]
    public void Parse_HandlesMultiTimestampsAndMilliseconds()
    {
        const string sample = """
            [ti:Sample Track]
            [00:12.50]First line
            [00:18.125][01:02.00]Chorus line
            [00:25.2]Third line
            """;

        var lines = LrcParser.Parse(sample);

        Assert.Equal(4, lines.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(12500), lines[0].Timestamp);
        Assert.Equal("First line", lines[0].Text);
        Assert.Equal(TimeSpan.FromMilliseconds(18125), lines[1].Timestamp);
        Assert.Equal("Chorus line", lines[1].Text);
        Assert.Equal(TimeSpan.FromMilliseconds(25200), lines[2].Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(62), lines[3].Timestamp);
    }

    [Fact]
    public void FindActiveLineIndex_BinarySearchReturnsLatestMatchingLine()
    {
        var lines = LrcParser.Parse("[00:10.00]A\n[00:20.00]B\n[00:30.00]C");
        var doc = new LyricsDocument(true, true, lines, "A\nB\nC");

        Assert.Equal(-1, doc.FindActiveLineIndex(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, doc.FindActiveLineIndex(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, doc.FindActiveLineIndex(TimeSpan.FromSeconds(19.9)));
        Assert.Equal(1, doc.FindActiveLineIndex(TimeSpan.FromSeconds(24)));
        Assert.Equal(2, doc.FindActiveLineIndex(TimeSpan.FromSeconds(99)));
    }
}

public sealed class SettingsAndThemeTests
{
    [Fact]
    public void JsonSettingsStore_RoundTripsCustomSettings()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"verre-test-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new JsonSettingsStore(tempFile);
            Assert.True(File.Exists(tempFile));
            Assert.Contains("\"$schema\"", File.ReadAllText(tempFile));

            var updated = store.Current;
            updated.TopBar.Style = TopBarVisualStyle.BareTransparent;
            updated.Dock.VisibilityMode = DockVisibilityMode.AlwaysAutoHide;
            updated.EnabledWidgets["workspaces"] = false;
            store.Save(updated);

            using var reloaded = new JsonSettingsStore(tempFile);
            Assert.Equal(TopBarVisualStyle.BareTransparent, reloaded.Current.TopBar.Style);
            Assert.Equal(DockVisibilityMode.AlwaysAutoHide, reloaded.Current.Dock.VisibilityMode);
            Assert.False(reloaded.Current.IsWidgetEnabled("workspaces"));
            Assert.True(reloaded.Current.IsWidgetEnabled("media-notch"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void RgbColor_RelativeLuminanceDistinguishesDarkAndLightWallpapers()
    {
        var dark = new RgbColor(18, 22, 30);
        var light = new RgbColor(235, 240, 248);

        Assert.True(dark.RelativeLuminance < 0.05);
        Assert.True(light.RelativeLuminance > 0.85);
    }
}
