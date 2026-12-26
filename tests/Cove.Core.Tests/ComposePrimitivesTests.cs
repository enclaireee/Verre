using System.Reflection;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Icons;
using Cove.Core.Physics;
using Cove.Core.Theme;
using Xunit;

namespace Cove.Core.Tests;

public sealed class ComposePrimitivesTests
{
    [Fact]
    public void CoveThemePalette_AllAccentPresets_MeetWcagContrastInBothDarkAndLightModes()
    {
        var sample = new ThemeSample(
            TopAverage: new RgbColor(40, 80, 140),
            BottomAverage: new RgbColor(20, 30, 50),
            AccentColor: new RgbColor(220, 160, 40),
            IsTopLight: false,
            IsBottomLight: false);

        foreach (ThemeModePreference mode in new[] { ThemeModePreference.DarkGlass, ThemeModePreference.LightGlass })
        {
            foreach (AccentPreset preset in Enum.GetValues<AccentPreset>())
            {
                var settings = new ThemeSettings { Mode = mode, Accent = preset, GlassOpacity = 0.78 };
                var palette = CoveThemePalette.Build(sample, settings);

                double ratio = palette.Accent.ToRgb().ContrastRatioWith(palette.AccentForeground.ToRgb());
                Assert.True(ratio >= 4.5, $"Mode={mode}, Preset={preset} had contrast {ratio:F2} < 4.5");

                // Center Cove must ALWAYS remain dark-calibrated with >= 4.5:1 accent contrast
                double notchRatio = palette.NotchAccent.ToRgb().ContrastRatioWith(palette.NotchAccentForeground.ToRgb());
                Assert.True(notchRatio >= 4.5, $"Notch contrast Mode={mode}, Preset={preset} had {notchRatio:F2} < 4.5");
                Assert.True(palette.NotchSurfaceBottom.ToRgb().RelativeLuminance < 0.02);

                // Primary text against glass tint must exceed WCAG AA (4.5:1)
                double textRatio = palette.TextPrimary.ToRgb().ContrastRatioWith(palette.GlassTint.ToRgb());
                Assert.True(textRatio >= 4.5, $"TextPrimary contrast Mode={mode} had {textRatio:F2} < 4.5");
            }
        }
    }

    [Fact]
    public void SvgPathParser_ParsesEveryBuiltInCoveIconCleanly()
    {
        var fields = typeof(CoveIconPaths)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .ToList();

        Assert.True(fields.Count >= 60);

        foreach (var field in fields)
        {
            string path = (string)field.GetRawConstantValue()!;
            var commands = SvgPathParser.Parse(path);
            Assert.NotEmpty(commands);
            Assert.Equal(SvgCommandKind.MoveTo, commands[0].Kind);
            foreach (var c in commands)
            {
                Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y), $"Icon {field.Name} had non-finite coords.");
                Assert.True(float.IsFinite(c.X1) && float.IsFinite(c.Y1), $"Icon {field.Name} had non-finite cp1.");
            }
        }
    }

    [Fact]
    public void SvgPathParser_HandlesRelativeCommandsImplicitRepeatsAndCompactArcFlags()
    {
        var cmds = SvgPathParser.Parse("m 2,3 4,-1 h 3 v -2 a 5,5 0 10 2,2 z");
        Assert.Equal(6, cmds.Length);
        Assert.Equal(SvgCommandKind.MoveTo, cmds[0].Kind);
        Assert.Equal((2f, 3f), (cmds[0].X, cmds[0].Y));

        // Implicit relative lineto after 'm'
        Assert.Equal(SvgCommandKind.LineTo, cmds[1].Kind);
        Assert.Equal((6f, 2f), (cmds[1].X, cmds[1].Y));

        // Relative h and v
        Assert.Equal((9f, 2f), (cmds[2].X, cmds[2].Y));
        Assert.Equal((9f, 0f), (cmds[3].X, cmds[3].Y));

        // Compact arc flags '10' -> LargeArc=true, Sweep=false
        Assert.Equal(SvgCommandKind.ArcTo, cmds[4].Kind);
        Assert.True(cmds[4].LargeArc);
        Assert.False(cmds[4].SweepClockwise);
        Assert.Equal((11f, 2f), (cmds[4].X, cmds[4].Y));

        Assert.Equal(SvgCommandKind.CloseFigure, cmds[5].Kind);
    }

    [Fact]
    public void SpringHandoff_AllPresetsProduceValidWinRtParameters()
    {
        SpringConfig[] presets =
        [
            SpringConfig.NotchOpen, SpringConfig.NotchClose,
            SpringConfig.FlyoutOpen, SpringConfig.FlyoutClose,
            SpringConfig.DockLift, SpringConfig.DockWave,
            SpringConfig.DockReflow, SpringConfig.DockSlide,
            SpringConfig.DockGlide, SpringConfig.SwitcherOpen,
            SpringConfig.SwitcherClose, SpringConfig.SelectionGlide,
            SpringConfig.SpotlightOpen, SpringConfig.SpotlightClose,
            SpringConfig.OsdMorph
        ];

        foreach (var cfg in presets)
        {
            var (period, zeta) = SpringHandoff.ToNaturalMotionTuning(cfg);
            Assert.InRange(period.TotalSeconds, SpringHandoff.MinPeriodSeconds, SpringHandoff.MaxPeriodSeconds);
            Assert.InRange(zeta, SpringHandoff.MinDampingRatio, SpringHandoff.MaxDampingRatio);
        }

        // Overdamped spring clamps cleanly without exceeding WinRT's 1.0 limit
        var (_, overdampedZeta) = SpringHandoff.ToNaturalMotionTuning(new SpringConfig(Stiffness: 100, Damping: 500, Mass: 1));
        Assert.Equal(SpringHandoff.MaxDampingRatio, overdampedZeta);
    }

    [Fact]
    public void TrackedSpring_MidFlightInterruption_PreservesExactInstantaneousPositionAndVelocity()
    {
        var tracked = new TrackedSpring(initialValue: 84.0, SpringConfig.NotchOpen, nowSeconds: 10.0);
        var openParams = tracked.Retarget(432.0, nowSeconds: 10.0, SpringConfig.NotchOpen);
        Assert.Equal(84f, openParams.InitialValue, precision: 3);
        Assert.Equal(0f, openParams.InitialVelocity, precision: 3);
        Assert.Equal(432f, openParams.FinalValue, precision: 3);

        // Interrupt 80ms into expansion (moving rapidly upward)
        var closeParams = tracked.Retarget(84.0, nowSeconds: 10.08, SpringConfig.NotchClose);

        // Verify parity with reference DampedSpring stepped directly over 80ms
        var reference = new DampedSpring(84.0, SpringConfig.NotchOpen);
        reference.SetTarget(432.0);
        reference.Step(0.04);
        reference.Step(0.04);

        Assert.Equal((float)reference.Value, closeParams.InitialValue, precision: 2);
        Assert.Equal((float)reference.Velocity, closeParams.InitialVelocity, precision: 1);
        Assert.True(closeParams.InitialVelocity > 200f, "Mid-flight upward velocity must be preserved on reversal.");
        Assert.Equal(84f, closeParams.FinalValue, precision: 3);
        Assert.False(closeParams.SnapImmediately);

        // Reduce Motion snaps immediately with zero velocity
        var reduced = tracked.Retarget(200.0, nowSeconds: 10.12, reduceMotion: true);
        Assert.True(reduced.SnapImmediately);
        Assert.Equal(200f, reduced.InitialValue, precision: 3);
        Assert.Equal(0f, reduced.InitialVelocity, precision: 3);
        Assert.Equal(200f, reduced.FinalValue, precision: 3);
    }

    [Fact]
    public void HitTestTree_RespectsLayerOrderRoundedCornersCaptureAndHoverDiff()
    {
        var tree = new HitTestTree();
        tree.Add(new HitNode("topbar.bg", ComposeLayers.TopBar, new RectF(0, 0, 1000, 32)));
        tree.Add(new HitNode("topbar.btn", ComposeLayers.TopBar, new RectF(10, 4, 80, 24), CornerRadius: 12));
        tree.Add(new HitNode("flyout.card", ComposeLayers.Flyout, new RectF(50, 20, 200, 200), CornerRadius: 12));
        tree.Add(new HitNode("ghost", ComposeLayers.NestedMenu, new RectF(0, 0, 500, 500), HitTestVisible: false));

        // Higher layer wins over lower layer, ignoring HitTestVisible=false
        Assert.Equal("flyout.card", tree.HitTest(60, 25)?.Id);

        // Rounded corner exclusion at extreme top-left corner (50.5, 20.5) of flyout.card falls through to topbar.btn
        Assert.Equal("topbar.btn", tree.HitTest(50.5f, 20.5f)?.Id);

        // Later insertion in same layer wins
        Assert.Equal("topbar.btn", tree.HitTest(25, 16)?.Id);

        // Hover diff tracks enter & leave transitions cleanly
        var t1 = tree.UpdateHover(25, 16);
        Assert.Null(t1.LeftId);
        Assert.Equal("topbar.btn", t1.EnteredId);

        var t2 = tree.UpdateHover(26, 16); // No change
        Assert.Null(t2.LeftId);
        Assert.Null(t2.EnteredId);

        // Pointer capture overrides coordinates
        tree.Capture("topbar.btn");
        Assert.Equal("topbar.btn", tree.HitTest(900, 900)?.Id);
        tree.Capture(null);

        var t3 = tree.UpdateHover(900, 900);
        Assert.Equal("topbar.btn", t3.LeftId);
        Assert.Null(t3.EnteredId);

        // Region extraction converts to physical pixels cleanly at 125% DPI
        var regions = new List<ScreenRect>();
        tree.CollectInteractiveRegionsPx(1.25, regions);
        Assert.Equal(3, regions.Count); // ghost is excluded
        Assert.Equal(new ScreenRect(0, 0, 1250, 40), regions[0]);
    }

    [Fact]
    public void DirtyTopicTracker_AccumulatesAndConsumesBitmasksAtomically()
    {
        var tracker = new DirtyTopicTracker();
        Assert.False(tracker.HasAny);

        Assert.True(tracker.Mark(DirtyTopics.Clock));       // clean -> dirty wakes loop
        Assert.False(tracker.Mark(DirtyTopics.Media));      // already dirty
        Assert.True(tracker.HasAny);

        Assert.True(tracker.ConsumeMatching(DirtyTopics.Clock | DirtyTopics.Audio, out var hit));
        Assert.Equal(DirtyTopics.Clock, hit);
        Assert.Equal(DirtyTopics.Media, tracker.Peek());

        var remaining = tracker.ConsumeAll();
        Assert.Equal(DirtyTopics.Media, remaining);
        Assert.False(tracker.HasAny);
    }

    [Fact]
    public void CoveIpcProtocol_RoundTripsSettingsPreviewOsdAndScreenshotLanded()
    {
        var s = new ShellSettings();
        s.TopBar.HeightPx = 36;
        s.Theme.Accent = AccentPreset.CoveWarm;
        string encodedS = Cove.Core.Ipc.CoveIpcProtocol.EncodeSettingsPreview(s);
        Assert.True(Cove.Core.Ipc.CoveIpcProtocol.TryDecodeSettingsPreview(encodedS, out var decodedS));
        Assert.Equal(36, decodedS!.TopBar.HeightPx);
        Assert.Equal(AccentPreset.CoveWarm, decodedS.Theme.Accent);

        var osd = new OsdNotification(OsdKind.Toast, "\uE790", "Copied #E6A95C", DurationMs: 1300);
        string encodedOsd = Cove.Core.Ipc.CoveIpcProtocol.EncodeOsd(osd);
        Assert.True(Cove.Core.Ipc.CoveIpcProtocol.TryDecodeOsd(encodedOsd, out var decodedOsd));
        Assert.Equal("Copied #E6A95C", decodedOsd!.Title);
        Assert.Equal(1300, decodedOsd.DurationMs);

        var shot = new ScreenshotLandingItem("id1", @"C:\Temp\shot.png", 640, 400, "Cove Capture", DateTimeOffset.UtcNow);
        string encodedShot = Cove.Core.Ipc.CoveIpcProtocol.EncodeScreenshotLanded(shot);
        Assert.True(Cove.Core.Ipc.CoveIpcProtocol.TryDecodeScreenshotLanded(encodedShot, out var decodedShot));
        Assert.Equal(@"C:\Temp\shot.png", decodedShot!.ImagePath);
        Assert.Equal(640, decodedShot.WidthPx);
    }
}
