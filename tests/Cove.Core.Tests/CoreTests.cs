using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Cove.Core.AiUsage;
using Cove.Core.Calendar;
using Cove.Core.Clipboard;
using Cove.Core.Clock;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Dock;
using Cove.Core.Focus;
using Cove.Core.Lyrics;
using Cove.Core.Notifications;
using Cove.Core.Physics;
using Cove.Core.Shell;
using Cove.Core.Spotlight;
using Cove.Core.Updates;
using Cove.Core.Workspaces;
using Xunit;

namespace Cove.Core.Tests;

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
        string tempFile = Path.Combine(Path.GetTempPath(), $"cove-test-{Guid.NewGuid():N}.json");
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

    [Fact]
    public void RgbColor_IdealForegroundGuaranteesHighContrastOnLightAndDarkAccents()
    {
        var monochromeLight = new RgbColor(232, 238, 248);
        var amber = new RgbColor(255, 184, 77);
        var deepBlue = new RgbColor(14, 108, 214);

        var monoFg = monochromeLight.IdealForeground();
        var amberFg = amber.IdealForeground();
        var blueFg = deepBlue.IdealForeground();

        Assert.True(monoFg.RelativeLuminance < 0.05);
        Assert.True(monochromeLight.ContrastRatioWith(monoFg) > 12.0);
        Assert.True(amber.ContrastRatioWith(amberFg) > 8.0);
        Assert.True(blueFg.RelativeLuminance > 0.9);
        Assert.True(deepBlue.ContrastRatioWith(blueFg) > 5.0);
    }

    [Fact]
    public void RgbColor_TuneAccentForSurfaceClampsExtremesAndNearGreyWallpapers()
    {
        var nearBlack = new RgbColor(10, 11, 12);
        var neonYellow = new RgbColor(255, 250, 20);

        var darkSurfaceFromBlack = nearBlack.TuneAccentForSurface(isLightSurface: false);
        var lightSurfaceFromYellow = neonYellow.TuneAccentForSurface(isLightSurface: true);

        // Near-achromatic falls back to signature Cove Warm, never muddy grey
        Assert.Equal(new RgbColor(230, 169, 92), darkSurfaceFromBlack);
        // Bright yellow clamped to legible luminance on light surface
        Assert.True(lightSurfaceFromYellow.RelativeLuminance < 0.45);
    }
}

public sealed class Phase1WorkspaceAndInputTests
{
    [Fact]
    public void HotkeyChord_ParsesAndFormatsCommonShortcuts()
    {
        Assert.True(HotkeyChord.TryParse("Alt+Space", out var spotlight));
        Assert.Equal(KeyModifiers.Alt, spotlight.Modifiers);
        Assert.Equal(0x20u, spotlight.VirtualKey);
        Assert.Equal("Alt+Space", spotlight.ToDisplayString());

        Assert.True(HotkeyChord.TryParse("Win+Alt+Left", out var snap));
        Assert.Equal(KeyModifiers.Win | KeyModifiers.Alt, snap.Modifiers);
        Assert.Equal(0x25u, snap.VirtualKey);

        Assert.True(HotkeyChord.TryParse("Alt+Shift+O", out var ocr));
        Assert.Equal(KeyModifiers.Alt | KeyModifiers.Shift, ocr.Modifiers);
        Assert.Equal((uint)'O', ocr.VirtualKey);

        Assert.False(HotkeyChord.TryParse("Alt+", out _));
        Assert.False(HotkeyChord.TryParse("", out _));
    }

    [Fact]
    public void WorkspaceStateMachine_SwitchesCloaksMovesAndRespectsSticky()
    {
        var sm = new WorkspaceStateMachine(maxWorkspaces: 9);
        var rules = new List<AppWorkspaceRule> { new("Code", 2) };

        Assert.Equal(1, sm.RegisterWindow(101, "chrome", rules));
        Assert.Equal(2, sm.RegisterWindow(202, "Code.exe", rules));
        Assert.Equal(1, sm.RegisterWindow(303, "notepad", rules));

        // Pin 303 as sticky across all workspaces
        Assert.True(sm.ToggleSticky(303));

        var plan = sm.SwitchTo(2);
        Assert.Equal(1, plan.PreviousWorkspace);
        Assert.Equal(2, plan.TargetWorkspace);
        Assert.Contains((nint)202, plan.WindowsToShow);
        Assert.Contains((nint)303, plan.WindowsToShow);
        Assert.Contains((nint)101, plan.WindowsToCloak);
        Assert.Equal((nint)202, plan.FocusCandidate);

        // Move window 202 to workspace 4
        var (oldWs, newWs) = sm.MoveWindow(202, 4);
        Assert.Equal(2, oldWs);
        Assert.Equal(4, newWs);
        Assert.Equal(4, sm.GetWorkspace(202));
    }

    [Fact]
    public void SnapGeometryCalculator_CyclesHalvesThirdsWithGaps()
    {
        var calc = new SnapGeometryCalculator();
        var workArea = new ScreenRect(0, 32, 1920, 1080);

        var r1 = calc.ComputeSnapRect(1, WindowSnapDirection.Left, workArea, gapOuterPx: 8, gapInnerPx: 8, nowTickMs: 1000);
        var r2 = calc.ComputeSnapRect(1, WindowSnapDirection.Left, workArea, gapOuterPx: 8, gapInnerPx: 8, nowTickMs: 1500);
        var r3 = calc.ComputeSnapRect(1, WindowSnapDirection.Left, workArea, gapOuterPx: 8, gapInnerPx: 8, nowTickMs: 2000);

        Assert.Equal(8, r1.Left);
        Assert.Equal(40, r1.Top);
        Assert.True(r2.Width > r1.Width); // 2/3 > 1/2
        Assert.True(r3.Width < r1.Width); // 1/3 < 1/2
    }

    [Fact]
    public void BspTilingEngine_ProducesNonOverlappingTilesWithExactGaps()
    {
        var workArea = new ScreenRect(0, 32, 1920, 1080);
        var tiles = BspTilingEngine.ComputeLayout([(nint)1, (nint)2, (nint)3], workArea, gapOuterPx: 10, gapInnerPx: 8);

        Assert.Equal(3, tiles.Count);
        Assert.Equal(10, tiles[0].Bounds.Left);
        Assert.Equal(42, tiles[0].Bounds.Top);
        Assert.Equal(1070, tiles[0].Bounds.Bottom);

        // Exact 8px horizontal gap between tile 0 and tiles 1/2
        Assert.Equal(tiles[0].Bounds.Right + 8, tiles[1].Bounds.Left);
        Assert.Equal(tiles[0].Bounds.Right + 8, tiles[2].Bounds.Left);

        // Exact 8px vertical gap between tile 1 and tile 2
        Assert.Equal(tiles[1].Bounds.Bottom + 8, tiles[2].Bounds.Top);
        Assert.Equal(1910, tiles[1].Bounds.Right);
        Assert.Equal(1070, tiles[2].Bounds.Bottom);
    }
}

public sealed class Phase2SpotlightAndSnippetTests
{
    [Fact]
    public void FuzzyMatcher_RanksPrefixAndAcronymMatchesAccurately()
    {
        var exact = FuzzyMatcher.Match("Chrome", "Chrome");
        var prefix = FuzzyMatcher.Match("Chr", "Chrome");
        var acronym = FuzzyMatcher.Match("vsc", "Visual Studio Code");
        var miss = FuzzyMatcher.Match("xyz", "Visual Studio Code");

        Assert.True(exact.IsMatch);
        Assert.True(prefix.IsMatch);
        Assert.True(acronym.IsMatch);
        Assert.False(miss.IsMatch);
        Assert.True(exact.Score > prefix.Score);
        Assert.Equal([0, 7, 14], acronym.MatchedIndices);
    }

    [Fact]
    public void FuzzyMatcher_SuppressesNoisyScatteredMatches_AndSupportsMultiWordQueries()
    {
        var antigravity = FuzzyMatcher.Match("ant", "Antigravity");
        var paintNoise = FuzzyMatcher.Match("ant", "Paint");
        var tapNoise = FuzzyMatcher.Match("ant", "Add a new TAP-Windows6 virtual network adapter");
        var chromeWord = FuzzyMatcher.Match("chrome", "Google Chrome");
        var multiWord = FuzzyMatcher.Match("power shell", "Windows PowerShell");

        Assert.True(antigravity.IsMatch);
        Assert.False(paintNoise.IsMatch);
        Assert.False(tapNoise.IsMatch);
        Assert.True(chromeWord.IsMatch);
        Assert.True(multiWord.IsMatch);
        Assert.True(antigravity.Score > 900);
        Assert.True(chromeWord.Score > 900);
    }

    [Fact]
    public void FrecencyStore_RemoveClearsForgottenItemBoost()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"cove-frec-rm-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new FrecencyStore(temp);
            store.RecordUse("app:administration", "chrome");
            Assert.True(store.GetBoost("app:administration", "chrome") > 0);
            Assert.True(store.Remove("app:administration"));
            Assert.Equal(0, store.GetBoost("app:administration", "chrome"));
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void FrecencyStore_BoostsRecentFrequentSelectionsAndDecaysOverTime()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"cove-frec-{Guid.NewGuid():N}.json");
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            using var store = new FrecencyStore(temp);
            store.RecordUse("app:chrome", "ch", t0);
            store.RecordUse("app:chrome", "ch", t0.AddMinutes(5));

            int immediate = store.GetBoost("app:chrome", "ch", t0.AddMinutes(10));
            int twoWeeksLater = store.GetBoost("app:chrome", "ch", t0.AddDays(14));

            Assert.True(immediate > 250);
            Assert.True(twoWeeksLater < immediate);
            Assert.InRange(twoWeeksLater, immediate * 0.42, immediate * 0.58);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void InlineToolEvaluator_ComputesMathUnitsCurrencyColorsAndDevTools()
    {
        var math = InlineToolEvaluator.TryEvaluate("(12 + 8) * 3 - sqrt(16)");
        Assert.NotNull(math);
        Assert.Equal("56", math!.CopyText);

        var pct = InlineToolEvaluator.TryEvaluate("20% of 450");
        Assert.NotNull(pct);
        Assert.Equal("90", pct!.CopyText);

        var hex = InlineToolEvaluator.TryEvaluate("0xFF + 1");
        Assert.NotNull(hex);
        Assert.Equal("256", hex!.CopyText);

        var css = InlineToolEvaluator.TryEvaluate("128px to rem");
        Assert.NotNull(css);
        Assert.Equal("8", css!.CopyText);

        var temp = InlineToolEvaluator.TryEvaluate("212f to c");
        Assert.NotNull(temp);
        Assert.Equal("100", temp!.CopyText);

        var color = InlineToolEvaluator.TryEvaluate("#5ba4ff");
        Assert.NotNull(color);
        Assert.Equal("#5BA4FF", color!.ColorHex);

        var b64 = InlineToolEvaluator.TryEvaluate("b64 cove");
        Assert.NotNull(b64);
        Assert.Equal("Y292ZQ==", b64!.CopyText);

        var unb64 = InlineToolEvaluator.TryEvaluate("unb64 Y292ZQ==");
        Assert.NotNull(unb64);
        Assert.Equal("cove", unb64!.CopyText);
    }

    [Fact]
    public void SnippetStore_ExpandsTokensAndPersists()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"cove-snip-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SnippetStore(temp);
            store.Upsert(new SnippetItem("sig", ";sig", "Signature", "Best — {clipboard} ({date})"));
            string expanded = store.ExpandTokens("Best — {clipboard} ({date})", "Cove");
            Assert.Contains("Cove", expanded);
            Assert.Contains(DateTime.Now.ToString("yyyy-MM-dd"), expanded);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void FocusTimerEngine_TransitionsFocusToBreakAndCountsSessions()
    {
        var timer = new FocusTimerEngine();
        timer.SetPreset(focusMinutes: 1, breakMinutes: 1);
        FocusPhase? finished = null;
        timer.PhaseCompleted += (_, p) => finished = p;

        timer.StartFocus();
        timer.Tick(TimeSpan.FromSeconds(30));
        Assert.Equal("00:30", timer.Snapshot.FormattedRemaining);
        Assert.Equal(0.5, timer.Snapshot.Progress01, precision: 2);

        timer.Tick(TimeSpan.FromSeconds(30));
        Assert.Equal(FocusPhase.Focus, finished);
        Assert.Equal(1, timer.CompletedSessions);
        Assert.Equal(FocusPhase.Break, timer.Phase);
        Assert.False(timer.IsRunning);
    }

    [Fact]
    public void SettingsV2_MigratesLegacyJsonCleanlyWithSuperUtilityDefaults()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"cove-v2-mig-{Guid.NewGuid():N}.json");
        try
        {
            // Write legacy v0.1 JSON missing all v2 sections
            File.WriteAllText(temp, """{ "topBar": { "heightPx": 34 } }""");
            using var store = new JsonSettingsStore(temp);

            Assert.Equal(34, store.Current.TopBar.HeightPx);
            Assert.True(store.Current.Workspaces.Enabled);
            Assert.True(store.Current.Workspaces.DockFilterCurrentWorkspace);
            Assert.True(store.Current.AltTab.ShowLiveThumbnails);
            Assert.True(store.Current.Spotlight.EnableEverythingIpc);
            Assert.True(store.Current.Clipboard.Enabled);
            Assert.True(store.Current.Osd.Enabled);
            Assert.Equal("Alt+Space", store.Current.Hotkeys.Bindings["spotlight"]);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void ColorConversion_RgbToHslProducesAccurateValues()
    {
        var (h, s, l) = InlineToolEvaluator.RgbToHsl(91, 164, 255);
        Assert.InRange(h, 212, 215);
        Assert.InRange(s, 0.95, 1.0);
        Assert.InRange(l, 0.66, 0.70);
    }

    [Fact]
    public void ShellSettings_NewDockAndTopBarCustomizationRoundTrips()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"cove-custom-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new JsonSettingsStore(temp);
            var s = store.Current;
            Assert.Equal(TopBarVisualStyle.FrostedRail, s.TopBar.Style);
            Assert.Equal(NotchVisualStyle.MacNotch, s.Notch.Style);
            Assert.Equal(DockVisualStyle.FloatingCapsule, s.Dock.Style);

            s.TopBar.IslandCornerRadiusPx = 15;
            s.TopBar.TopMarginPx = 6;
            s.TopBar.ShowLiveTelemetry = true;
            s.Notch.Style = NotchVisualStyle.FloatingPill;
            s.Notch.ShowPrivacyIndicators = false;
            s.Dock.Style = DockVisualStyle.MinimalIcons;
            s.Dock.MagnificationStrength = 1.35;
            s.Dock.ShowLauncherButton = false;
            s.Theme.Accent = AccentPreset.Sage;
            store.Save(s);

            using var reloaded = new JsonSettingsStore(temp);
            Assert.Equal(15, reloaded.Current.TopBar.IslandCornerRadiusPx);
            Assert.Equal(6, reloaded.Current.TopBar.TopMarginPx);
            Assert.True(reloaded.Current.TopBar.ShowLiveTelemetry);
            Assert.Equal(NotchVisualStyle.FloatingPill, reloaded.Current.Notch.Style);
            Assert.False(reloaded.Current.Notch.ShowPrivacyIndicators);
            Assert.Equal(DockVisualStyle.MinimalIcons, reloaded.Current.Dock.Style);
            Assert.Equal(1.35, reloaded.Current.Dock.MagnificationStrength, precision: 2);
            Assert.False(reloaded.Current.Dock.ShowLauncherButton);
            Assert.Equal(AccentPreset.Sage, reloaded.Current.Theme.Accent);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void JsonSettingsStore_CorruptJsonCreatesBackupAndFallsBackSafely()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cove-corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, "{ invalid json :::");
            using var store = new JsonSettingsStore(path);

            Assert.Equal(30, store.Current.TopBar.HeightPx);
            var backups = Directory.GetFiles(dir, "settings.json.corrupt-*.bak");
            Assert.Single(backups);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void JsonSettingsStore_ReloadPreservesCurrentSettingsWhenFileCorruptsMidSession()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cove-reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            using var store = new JsonSettingsStore(path);
            var custom = store.Current;
            custom.TopBar.HeightPx = 40;
            store.Save(custom);

            // Simulate an external editor mid-write truncation/corruption
            File.WriteAllText(path, "{ \"topBar\": ");
            store.Reload();

            Assert.Equal(40, store.Current.TopBar.HeightPx);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void JsonSettingsStore_RapidAtomicSavesLeaveNoTempFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cove-atomic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            using var store = new JsonSettingsStore(path);
            for (int h = 26; h <= 46; h += 2)
            {
                store.Current.TopBar.HeightPx = h;
                store.Save(store.Current);
            }

            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            using var reloaded = new JsonSettingsStore(path);
            Assert.Equal(46, reloaded.Current.TopBar.HeightPx);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DampedSpring_IgnoresNonFiniteInputsSafely()
    {
        var spring = new DampedSpring(double.NaN, SpringConfig.DockGlide);
        Assert.Equal(0.0, spring.Value);

        spring.SetTarget(double.PositiveInfinity);
        Assert.Equal(0.0, spring.Target);

        spring.SnapTo(double.NegativeInfinity);
        Assert.Equal(0.0, spring.Value);

        spring.SetTarget(120.0);
        for (int i = 0; i < 600; i++)
            spring.Step(1.0 / 120.0);

        Assert.True(spring.IsSettled);
        Assert.Equal(120.0, spring.Value);
    }
}

public sealed class DockPhysicsEngineTests
{
    [Fact]
    public void ComputeLayout_AtRest_IsSymmetricAndCenteredAroundZero()
    {
        var slots = Enumerable.Repeat(new DockSlotInput(46.0, IsInteractive: true), 5).ToArray();
        var frame = DockPhysicsEngine.ComputeLayout(
            slots, iconSize: 38, itemSpacing: 8, horizontalPadding: 12,
            cursorXFromCenter: double.NaN, hoverStrength01: 0.0, magnificationStrength: 1.32);

        Assert.Equal(230.0, frame.RestingTotalWidth, precision: 3);
        Assert.Equal(230.0, frame.ExpandedTotalWidth, precision: 3);
        Assert.Equal(254.0, frame.CapsuleWidth, precision: 3);
        Assert.Equal(-127.0, frame.CapsuleLeft, precision: 3);
        Assert.Equal(-1, frame.HoveredSlotIndex);

        // Middle icon is centered at 0.0; outer icons are perfectly symmetric
        Assert.Equal(0.0, frame.Slots[2].CenterX, precision: 3);
        Assert.Equal(-frame.Slots[4].CenterX, frame.Slots[0].CenterX, precision: 3);
        Assert.All(frame.Slots, s => Assert.Equal(1.0, s.Scale, precision: 3));
    }

    [Fact]
    public void ComputeLayout_HoveringCenter_MagnifiesPushesNeighborsApartAndExpandsCapsule()
    {
        var slots = Enumerable.Repeat(new DockSlotInput(46.0, IsInteractive: true), 7).ToArray();
        var rest = DockPhysicsEngine.ComputeLayout(
            slots, iconSize: 38, itemSpacing: 8, horizontalPadding: 12,
            cursorXFromCenter: double.NaN, hoverStrength01: 0.0, magnificationStrength: 1.35);

        var hovered = DockPhysicsEngine.ComputeLayout(
            slots, iconSize: 38, itemSpacing: 8, horizontalPadding: 12,
            cursorXFromCenter: 0.0, hoverStrength01: 1.0, magnificationStrength: 1.35);

        Assert.Equal(3, hovered.HoveredSlotIndex);
        Assert.Equal(1.35, hovered.Slots[3].Scale, precision: 3);
        Assert.True(hovered.Slots[3].LiftY < -4.0);

        // Neighbors also scale smoothly on the raised-cosine bell and are pushed outward (zero overlap!)
        Assert.InRange(hovered.Slots[2].Scale, 1.05, 1.34);
        Assert.Equal(hovered.Slots[2].Scale, hovered.Slots[4].Scale, precision: 4);
        Assert.True(hovered.Slots[2].CenterX < rest.Slots[2].CenterX);
        Assert.True(hovered.Slots[4].CenterX > rest.Slots[4].CenterX);

        // Capsule expands symmetrically to cradle all enlarged icons
        Assert.True(hovered.CapsuleWidth > rest.CapsuleWidth + 15.0);
        Assert.Equal(-hovered.CapsuleWidth / 2.0, hovered.CapsuleLeft, precision: 3);

        // Adjacent icons never collide (distance between centers >= sum of half-effective-widths)
        for (int i = 0; i < hovered.Slots.Length - 1; i++)
        {
            double gap = hovered.Slots[i + 1].CenterX - hovered.Slots[i].CenterX;
            double minRequired = (hovered.Slots[i].EffectiveWidth + hovered.Slots[i + 1].EffectiveWidth) / 2.0;
            Assert.True(gap >= minRequired - 0.001);
        }
    }

    [Fact]
    public void EvaluateLaunchBounce_ProducesTwoDecayingHopsAndCompletesCleanly()
    {
        var start = DockPhysicsEngine.EvaluateLaunchBounce(0.0, peakHeightDip: 18.0);
        var hop1Peak = DockPhysicsEngine.EvaluateLaunchBounce(0.17, peakHeightDip: 18.0);
        var hop2Peak = DockPhysicsEngine.EvaluateLaunchBounce(0.34 + 0.13, peakHeightDip: 18.0);
        var end = DockPhysicsEngine.EvaluateLaunchBounce(1.0, peakHeightDip: 18.0);

        Assert.False(start.IsComplete);
        Assert.Equal(0.0, start.OffsetY, precision: 3);
        Assert.Equal(-18.0, hop1Peak.OffsetY, precision: 2);
        Assert.InRange(hop2Peak.OffsetY, -9.5, -8.0); // Second hop decays to ~48%
        Assert.True(end.IsComplete);
        Assert.Equal(0.0, end.OffsetY, precision: 3);
        Assert.Equal(1.0, end.ScaleX, precision: 3);
        Assert.Equal(1.0, end.ScaleY, precision: 3);
    }

    [Fact]
    public void ComputeReorderIndex_PicksNearestPinnedSlotCleanly()
    {
        double[] centers = [-92.0, -46.0, 0.0, 46.0, 92.0];
        Assert.Equal(0, DockPhysicsEngine.ComputeReorderIndex(-120.0, centers, 2));
        Assert.Equal(1, DockPhysicsEngine.ComputeReorderIndex(-40.0, centers, 2));
        Assert.Equal(4, DockPhysicsEngine.ComputeReorderIndex(85.0, centers, 1));
    }
}

public sealed class Part1OptimizationTests
{
    [Fact]
    public void FocusTimerEngine_RaisesStateChangedOnAllLifecycleTransitions()
    {
        var timer = new FocusTimerEngine();
        timer.SetPreset(focusMinutes: 1, breakMinutes: 1);

        int stateEvents = 0;
        timer.StateChanged += (_, _) => stateEvents++;

        timer.StartFocus();
        Assert.True(timer.IsRunning);
        Assert.Equal(1, stateEvents);

        timer.TogglePause();
        Assert.False(timer.IsRunning);
        Assert.Equal(2, stateEvents);

        timer.TogglePause();
        Assert.True(timer.IsRunning);
        Assert.Equal(3, stateEvents);

        // Complete the focus phase via ticks; intermediate ticks must not fire StateChanged
        timer.Tick(TimeSpan.FromSeconds(30));
        Assert.Equal(3, stateEvents);
        timer.Tick(TimeSpan.FromSeconds(30));
        Assert.False(timer.IsRunning);
        Assert.Equal(4, stateEvents);

        timer.StartBreak();
        Assert.True(timer.IsRunning);
        Assert.Equal(5, stateEvents);

        timer.Reset();
        Assert.False(timer.IsRunning);
        Assert.Equal(6, stateEvents);
    }

    [Fact]
    public void JsonSettingsStore_NotifyPreviewDoesNotTouchDiskUntilPersistCurrent()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"cove-preview-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new JsonSettingsStore(tempFile);
            string initialJson = File.ReadAllText(tempFile);
            int events = 0;
            store.SettingsChanged += (_, _) => events++;

            var cur = store.Current;
            cur.TopBar.HeightPx = 42;
            store.NotifyPreview(cur);

            Assert.Equal(1, events);
            Assert.Equal(42, store.Current.TopBar.HeightPx);
            Assert.Equal(initialJson, File.ReadAllText(tempFile));

            store.PersistCurrent();
            Assert.Equal(1, events); // PersistCurrent does not re-broadcast SettingsChanged

            using var reloaded = new JsonSettingsStore(tempFile);
            Assert.Equal(42, reloaded.Current.TopBar.HeightPx);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ClockScheduleHelper_FormatDisplaysSeconds_HandlesStandardCustomAndEscapedLiterals()
    {
        // Null / empty / minute-only formats
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds(null));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds(""));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds("t"));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds("d"));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds("f"));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds("g"));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds("ddd MMM d  h:mm tt"));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds("HH:mm"));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds("HH:mm 'sec' \"fff\""));
        Assert.False(ClockScheduleHelper.FormatDisplaysSeconds(@"HH:mm \s \f"));

        // Standard & custom formats showing seconds or sub-seconds
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("T"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("G"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("F"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("O"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("s"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("HH:mm:ss"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("h:mm:s tt"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("HH:mm:ss.fff"));
        Assert.True(ClockScheduleHelper.FormatDisplaysSeconds("HH:mm.FF"));
    }

    [Fact]
    public void ClockScheduleHelper_ComputeNextTickDelay_AlignsToMinuteOrSecondBoundary()
    {
        var t = new DateTime(2026, 12, 25, 12, 34, 15, 200);

        // Minute-aligned: 45s - 200ms + 40ms = 44,840ms
        TimeSpan minDelay = ClockScheduleHelper.ComputeNextTickDelay(t, "ddd MMM d  h:mm tt");
        Assert.Equal(TimeSpan.FromMilliseconds(44_840), minDelay);

        // Near minute boundary clamps to >= 250ms
        var nearMin = new DateTime(2026, 12, 25, 12, 34, 59, 950);
        Assert.Equal(TimeSpan.FromMilliseconds(250), ClockScheduleHelper.ComputeNextTickDelay(nearMin, "HH:mm"));

        // Second-aligned: 1000ms - 200ms + 25ms = 825ms
        TimeSpan secDelay = ClockScheduleHelper.ComputeNextTickDelay(t, "HH:mm:ss");
        Assert.Equal(TimeSpan.FromMilliseconds(825), secDelay);

        // Near second boundary clamps to >= 150ms
        var nearSec = new DateTime(2026, 12, 25, 12, 34, 15, 950);
        Assert.Equal(TimeSpan.FromMilliseconds(150), ClockScheduleHelper.ComputeNextTickDelay(nearSec, "HH:mm:ss"));
    }
}

public sealed class Part3OptimizationTests
{
    [Fact]
    public void DockPhysicsEngine_SpanComputeLayout_MatchesListOverloadAcrossStates()
    {
        // 1. Empty slots
        var emptyList = DockPhysicsEngine.ComputeLayout(Array.Empty<DockSlotInput>(), 38, 8, 12, double.NaN, 0.0, 1.45);
        var emptySpan = DockPhysicsEngine.ComputeLayout(ReadOnlySpan<DockSlotInput>.Empty, Span<DockSlotLayout>.Empty, 38, 8, 12, double.NaN, 0.0, 1.45);
        Assert.Equal(emptyList.CapsuleWidth, emptySpan.CapsuleWidth, precision: 6);
        Assert.Equal(emptyList.HoveredSlotIndex, emptySpan.HoveredSlotIndex);
        Assert.Equal(0, emptySpan.SlotCount);

        // 2. Mixed interactive, separator, exiting, hovered & dragged slots
        var inputs = new DockSlotInput[]
        {
            new(46, true, 1.0),
            new(46, true, 1.0),
            new(15, false, 1.0),
            new(46, true, 0.6),
            new(46, true, 1.0),
            new(46, false, 0.2)
        };
        var outputs = new DockSlotLayout[inputs.Length];

        var listFrame = DockPhysicsEngine.ComputeLayout(
            inputs, iconSize: 40, itemSpacing: 8, horizontalPadding: 14,
            cursorXFromCenter: 18.5, hoverStrength01: 0.85, magnificationStrength: 1.42, draggedSlotIndex: 1);
        var spanSummary = DockPhysicsEngine.ComputeLayout(
            inputs.AsSpan(), outputs.AsSpan(), iconSize: 40, itemSpacing: 8, horizontalPadding: 14,
            cursorXFromCenter: 18.5, hoverStrength01: 0.85, magnificationStrength: 1.42, draggedSlotIndex: 1);

        Assert.Equal(listFrame.RestingTotalWidth, spanSummary.RestingTotalWidth, precision: 6);
        Assert.Equal(listFrame.ExpandedTotalWidth, spanSummary.ExpandedTotalWidth, precision: 6);
        Assert.Equal(listFrame.CapsuleLeft, spanSummary.CapsuleLeft, precision: 6);
        Assert.Equal(listFrame.CapsuleWidth, spanSummary.CapsuleWidth, precision: 6);
        Assert.Equal(listFrame.HoveredSlotIndex, spanSummary.HoveredSlotIndex);
        Assert.Equal(listFrame.Slots.Length, spanSummary.SlotCount);

        for (int i = 0; i < inputs.Length; i++)
        {
            Assert.Equal(listFrame.Slots[i].RestCenterX, outputs[i].RestCenterX, precision: 6);
            Assert.Equal(listFrame.Slots[i].CenterX, outputs[i].CenterX, precision: 6);
            Assert.Equal(listFrame.Slots[i].Scale, outputs[i].Scale, precision: 6);
            Assert.Equal(listFrame.Slots[i].LiftY, outputs[i].LiftY, precision: 6);
            Assert.Equal(listFrame.Slots[i].EffectiveWidth, outputs[i].EffectiveWidth, precision: 6);
        }

        // 3. Large dock (>64 slots) exercises heap fallback beyond stackalloc[64]
        var largeInputs = new DockSlotInput[72];
        for (int i = 0; i < largeInputs.Length; i++)
            largeInputs[i] = new DockSlotInput(44, IsInteractive: i % 10 != 5, Presence01: 1.0);
        var largeOut = new DockSlotLayout[largeInputs.Length];

        var largeList = DockPhysicsEngine.ComputeLayout(largeInputs, 36, 8, 12, 0.0, 1.0, 1.35);
        var largeSpan = DockPhysicsEngine.ComputeLayout(largeInputs.AsSpan(), largeOut.AsSpan(), 36, 8, 12, 0.0, 1.0, 1.35);
        Assert.Equal(largeList.CapsuleWidth, largeSpan.CapsuleWidth, precision: 6);
        Assert.Equal(largeList.HoveredSlotIndex, largeSpan.HoveredSlotIndex);
        Assert.Equal(72, largeSpan.SlotCount);
        for (int i = 0; i < largeInputs.Length; i++)
            Assert.Equal(largeList.Slots[i].CenterX, largeOut[i].CenterX, precision: 6);
    }

    [Fact]
    public void DockPhysicsEngine_ComputeReorderIndex_SpanArrayAndListParity()
    {
        double[] centers = [-100.0, -50.0, 0.0, 50.0, 100.0];
        IReadOnlyList<double> listView = centers;

        double[] probes = [-180.0, -76.0, -24.0, 12.0, 60.0, 220.0];
        foreach (double x in probes)
        {
            int fromList = DockPhysicsEngine.ComputeReorderIndex(x, listView, 2);
            int fromArray = DockPhysicsEngine.ComputeReorderIndex(x, centers, 2);
            int fromSpan = DockPhysicsEngine.ComputeReorderIndex(x, centers.AsSpan(), 2);
            Assert.Equal(fromList, fromArray);
            Assert.Equal(fromList, fromSpan);
        }

        Assert.Equal(0, DockPhysicsEngine.ComputeReorderIndex(50.0, ReadOnlySpan<double>.Empty, 3));
        Assert.Equal(0, DockPhysicsEngine.ComputeReorderIndex(50.0, new[] { 0.0 }.AsSpan(), 0));
    }

    [Fact]
    public void FuzzyMatcher_AcronymSubsequenceAndMultiToken_MaintainPrecisionAndBounds()
    {
        // Acronym hits & rejections
        var vsc = FuzzyMatcher.Match("vsc", "Visual Studio Code");
        Assert.True(vsc.IsMatch);
        Assert.Equal(new[] { 0, 7, 14 }, vsc.MatchedIndices);

        var wt = FuzzyMatcher.Match("wt", "Windows Terminal");
        Assert.True(wt.IsMatch);
        Assert.Equal(new[] { 0, 8 }, wt.MatchedIndices);

        // 4-char acronym allows at most 1 skipped word
        var fourSkip = FuzzyMatcher.Match("mswc", "Microsoft Store Windows Calendar");
        Assert.True(fourSkip.IsMatch);

        // Single-char query only matches prefix/substring
        Assert.True(FuzzyMatcher.Match("c", "Chrome").IsMatch);
        Assert.False(FuzzyMatcher.Match("z", "Chrome").IsMatch);

        // Query longer than target never matches
        Assert.False(FuzzyMatcher.Match("Visual Studio Code Insiders", "Code").IsMatch);

        // Multi-token with extra whitespace, reversed order, and overlapping tokens
        var multi = FuzzyMatcher.Match("  shell   windows  ", "Windows PowerShell");
        Assert.True(multi.IsMatch);
        Assert.True(multi.Score > 0);
        VerifyStrictlyAscendingInBounds(multi.MatchedIndices, "Windows PowerShell".Length);

        var overlap = FuzzyMatcher.Match("win wind", "Windows Terminal");
        Assert.True(overlap.IsMatch);
        VerifyStrictlyAscendingInBounds(overlap.MatchedIndices, "Windows Terminal".Length);

        // Multi-token fails cleanly when any token misses
        Assert.False(FuzzyMatcher.Match("windows nonexistent", "Windows Terminal").IsMatch);

        // Tight subsequence with boundary + consecutive pair succeeds; scattered noise fails
        var tight = FuzzyMatcher.Match("chr", "Google Chrome");
        Assert.True(tight.IsMatch);
        VerifyStrictlyAscendingInBounds(tight.MatchedIndices, "Google Chrome".Length);

        var subseq = FuzzyMatcher.Match("gch", "Google Chrome");
        Assert.True(subseq.IsMatch);
        VerifyStrictlyAscendingInBounds(subseq.MatchedIndices, "Google Chrome".Length);

        Assert.False(FuzzyMatcher.Match("gce", "Google Chrome Browser").IsMatch);
    }

    private static void VerifyStrictlyAscendingInBounds(int[] indices, int targetLength)
    {
        int prev = -1;
        foreach (int idx in indices)
        {
            Assert.InRange(idx, 0, targetLength - 1);
            Assert.True(idx > prev, $"Expected strictly ascending matched indices, saw {idx} after {prev}");
            prev = idx;
        }
    }
}

public sealed class WorkAreaRecoveryGuardTests
{
    [Fact]
    public void TryConsume_AllowsNormalBursts_BlocksStormAndRecoversAfterCooldown()
    {
        var guard = new WorkAreaRecoveryGuard(maxReappliesPerWindow: 3, windowMs: 1000, cooldownMs: 500);

        Assert.True(guard.TryConsume(100));
        Assert.True(guard.TryConsume(200));
        Assert.True(guard.TryConsume(300));

        // 4th attempt inside the 1000ms window trips the burst guard and enters 500ms cooldown
        Assert.False(guard.TryConsume(400));
        Assert.False(guard.TryConsume(899));

        // After cooldown expires (400 + 500 = 900), normal re-applies resume cleanly
        Assert.True(guard.TryConsume(900));
    }

    [Fact]
    public void TryConsume_SlidesWindowAndResetClearsCooldown()
    {
        var guard = new WorkAreaRecoveryGuard(maxReappliesPerWindow: 2, windowMs: 500, cooldownMs: 1000);

        Assert.True(guard.TryConsume(0));
        Assert.True(guard.TryConsume(100));
        // Sliding past the 500ms window frees prior ticks without tripping cooldown
        Assert.True(guard.TryConsume(601));

        // Trip cooldown then verify explicit Reset (e.g. on fresh wake) immediately clears it
        Assert.True(guard.TryConsume(650));
        Assert.False(guard.TryConsume(700));
        guard.Reset();
        Assert.True(guard.TryConsume(701));
    }

    [Fact]
    public void PostWakeCheckpoints_AreStrictlyIncreasingAndBounded()
    {
        Assert.NotEmpty(WorkAreaRecoveryGuard.PostWakeCheckpointsMs);
        int prev = 0;
        foreach (int ms in WorkAreaRecoveryGuard.PostWakeCheckpointsMs)
        {
            Assert.True(ms > prev, $"Expected strictly increasing checkpoint, saw {ms} after {prev}");
            prev = ms;
        }
        Assert.True(prev <= 5000);
    }
}

public sealed class Tier1FeaturesTests
{
    [Fact]
    public void AltTabFilterEngine_MatchesAppNameTitleAndExe_PreservingRankAndMruTies()
    {
        var windows = new WorkspaceWindowInfo[]
        {
            new(1, 101, "Visual Studio Code", "Cove — AltTabSwitcherWindow.cs", @"C:\VSCode\Code.exe", 1, false, false, true, false, false),
            new(2, 102, "Google Chrome", "fursonek/smooth - GitHub", @"C:\Chrome\chrome.exe", 1, false, false, false, false, false),
            new(3, 103, "Windows Terminal", "pwsh — Cove", @"C:\WT\WindowsTerminal.exe", 1, false, false, false, false, false),
            new(4, 104, "Spotify", "Lo-Fi Beats", @"C:\Spotify\Spotify.exe", 2, false, false, false, false, true)
        };

        // Empty query returns input untouched
        Assert.Equal(4, AltTabFilterEngine.Filter(windows, "").Count);

        // App name hit ranks first
        var spot = AltTabFilterEngine.Filter(windows, "spot");
        Assert.Single(spot);
        Assert.Equal(4, spot[0].Handle);

        // Title hit matches GitHub tab in Chrome
        var gh = AltTabFilterEngine.Filter(windows, "smooth");
        Assert.Single(gh);
        Assert.Equal(2, gh[0].Handle);

        // Shared token ("cove") matches both VS Code and Terminal
        var cove = AltTabFilterEngine.Filter(windows, "cove");
        Assert.Equal(2, cove.Count);

        // Non-matching query returns empty
        Assert.Empty(AltTabFilterEngine.Filter(windows, "zzzznotfound"));
    }

    [Fact]
    public void OtpCodeExtractor_ExtractsValid2FaCodes_AndRejectsFalsePositives()
    {
        var google = OtpCodeExtractor.TryExtract("Google", "G-482910 is your Google verification code.");
        Assert.NotNull(google);
        Assert.Equal("482910", google!.RawCode);
        Assert.Equal("482 910", google.DisplayCode);

        var split = OtpCodeExtractor.TryExtract("GitHub", "Your login code: 123-456. Do not share.");
        Assert.NotNull(split);
        Assert.Equal("123456", split!.RawCode);
        Assert.Equal("123 456", split.DisplayCode);

        var reverse = OtpCodeExtractor.TryExtract("Slack", "84920148 is your security code for sign in");
        Assert.NotNull(reverse);
        Assert.Equal("84920148", reverse!.RawCode);

        var indo = OtpCodeExtractor.TryExtract("Bank", "Kode verifikasi OTP Anda: 904122");
        Assert.NotNull(indo);
        Assert.Equal("904122", indo!.RawCode);

        // False positives MUST be rejected
        Assert.Null(OtpCodeExtractor.TryExtract("Calendar", "Team meeting in 2026 at 14:30"));
        Assert.Null(OtpCodeExtractor.TryExtract("Billing", "Your verification receipt for $482910 USD was paid"));
        Assert.Null(OtpCodeExtractor.TryExtract("News", "Check out https://example.com/verify/482910 for details"));
        Assert.Null(OtpCodeExtractor.TryExtract("Chat", "Hey call me back around 5551234"));
    }

    [Fact]
    public void ScreenshotDetector_ClassifiesKnownCaptureAppsAndSizes()
    {
        Assert.True(ScreenshotDetector.IsLikelyScreenshot("SnippingTool", 800, 500));
        Assert.True(ScreenshotDetector.IsLikelyScreenshot("ScreenClippingHost.exe", 640, 360));
        Assert.True(ScreenshotDetector.IsLikelyScreenshot("Cove", 400, 300));
        Assert.True(ScreenshotDetector.IsLikelyScreenshot("explorer", 1920, 1080));
        Assert.False(ScreenshotDetector.IsLikelyScreenshot("explorer", 64, 64));
        Assert.False(ScreenshotDetector.IsLikelyScreenshot("SnippingTool", 24, 24));
        Assert.False(ScreenshotDetector.IsLikelyScreenshot("Photoshop", 1200, 800));

        string fname = ScreenshotDetector.BuildFriendlyFileName(new DateTimeOffset(2026, 12, 26, 13, 5, 9, TimeSpan.Zero));
        Assert.Equal("Screenshot_2026-12-26_13-05-09.png", fname);
    }

    [Fact]
    public void DockMediaMatcher_MatchesActiveSmtcSessionToDockApp()
    {
        var spotifySnap = new MediaSnapshot(
            HasSession: true,
            IsPlaying: true,
            Title: "Track",
            Artist: "Artist",
            Album: "",
            SourceAppId: "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify",
            Position: TimeSpan.Zero,
            Duration: TimeSpan.FromMinutes(3),
            ThumbnailBytes: null,
            SampledAtUtc: DateTimeOffset.UtcNow);

        var spotifyApp = new DockAppInfo("spotify", "Spotify", @"C:\Apps\Spotify.exe", null, true, true, false, [1]);
        var notepadApp = new DockAppInfo("notepad", "Notepad", @"C:\Windows\notepad.exe", null, true, true, false, [2]);

        Assert.True(DockMediaMatcher.Matches(spotifyApp, spotifySnap));
        Assert.False(DockMediaMatcher.Matches(notepadApp, spotifySnap));
        Assert.False(DockMediaMatcher.Matches(spotifyApp, MediaSnapshot.Empty));
    }

    [Fact]
    public void TrayIconPacketParser_ParsesValidPacketAndSurvivesMalformedInput()
    {
        byte[] buf = new byte[8 + 952];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), TrayIconPacketParser.ShellTraySignature);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)TrayNotifyMessage.Add);

        var nic = buf.AsSpan(8);
        BinaryPrimitives.WriteUInt32LittleEndian(nic[0..4], 952); // cbSize
        BinaryPrimitives.WriteUInt32LittleEndian(nic[4..8], 0x00123456); // hWnd
        BinaryPrimitives.WriteUInt32LittleEndian(nic[8..12], 7); // uID
        var flags = TrayNotifyFlags.Message | TrayNotifyFlags.Icon | TrayNotifyFlags.Tip | TrayNotifyFlags.Guid;
        BinaryPrimitives.WriteUInt32LittleEndian(nic[12..16], (uint)flags);
        BinaryPrimitives.WriteUInt32LittleEndian(nic[16..20], 0x0401); // callback
        BinaryPrimitives.WriteUInt32LittleEndian(nic[20..24], 0x00ABCDEF); // hIcon

        byte[] tipBytes = Encoding.Unicode.GetBytes("Discord\0");
        tipBytes.CopyTo(nic[24..]);

        var expectedGuid = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        expectedGuid.TryWriteBytes(nic[936..952]);

        Assert.True(TrayIconPacketParser.TryParse(buf, out var pkt));
        Assert.Equal(TrayNotifyMessage.Add, pkt.Message);
        Assert.Equal(0x00123456u, pkt.OwnerHwnd32);
        Assert.Equal(7u, pkt.IconId);
        Assert.Equal(0x0401u, pkt.CallbackMessage);
        Assert.Equal(0x00ABCDEFu, pkt.IconHandle32);
        Assert.Equal("Discord", pkt.Tooltip);
        Assert.Equal(expectedGuid, pkt.IconGuid);

        // Stable key uses GUID when present
        string key = TrayIconPacketParser.BuildStableKey("Discord", expectedGuid, 7, 123);
        Assert.StartsWith("discord:guid:", key);

        // Short / invalid signature packets return false without throwing
        Assert.False(TrayIconPacketParser.TryParse(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(TrayIconPacketParser.TryParse(new byte[16], out _));
        Assert.False(TrayIconPacketParser.TryParse(new byte[1024], out _));
    }

    [Fact]
    public void ShellSettings_Tier1OptionsRoundTripCleanly()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"cove-tier1-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new JsonSettingsStore(temp);
            var s = store.Current;
            s.TopBar.EnableSystemTrayHost = false;
            s.TopBar.PinnedTrayIcons = ["discord:id:1", "tailscale:guid:abc"];
            s.Notch.EnableOtpDetection = false;
            s.Notch.EnableScreenshotLanding = false;
            s.Notch.ScreenshotLandingDurationMs = 12000;
            s.Dock.ShowHoverWindowPreviews = false;
            s.Dock.EnableDockMediaControls = false;
            store.Save(s);

            using var reloaded = new JsonSettingsStore(temp);
            Assert.False(reloaded.Current.TopBar.EnableSystemTrayHost);
            Assert.Equal(2, reloaded.Current.TopBar.PinnedTrayIcons.Count);
            Assert.False(reloaded.Current.Notch.EnableOtpDetection);
            Assert.False(reloaded.Current.Notch.EnableScreenshotLanding);
            Assert.Equal(12000, reloaded.Current.Notch.ScreenshotLandingDurationMs);
            Assert.False(reloaded.Current.Dock.ShowHoverWindowPreviews);
            Assert.False(reloaded.Current.Dock.EnableDockMediaControls);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

public sealed class Tier2FeaturesTests
{
    [Fact]
    public void QuickAddParser_ParsesNaturalLanguageEventsAccurately()
    {
        // Saturday, Dec 26, 2026 at 10:00 AM local
        var now = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.FromHours(7));

        var dentist = QuickAddParser.TryParse("Dentist at 3 pm tomorrow", now);
        Assert.NotNull(dentist);
        Assert.Equal("Dentist", dentist!.Title);
        Assert.Equal(new DateTime(2026, 12, 27, 15, 0, 0), dentist.StartLocal.DateTime);
        Assert.False(dentist.IsAllDay);

        var standup = QuickAddParser.TryParse("Standup 14:30", now);
        Assert.NotNull(standup);
        Assert.Equal("Standup", standup!.Title);
        Assert.Equal(new DateTime(2026, 12, 26, 14, 30, 0), standup.StartLocal.DateTime);

        // Time already passed today -> schedules tomorrow automatically
        var pastTime = QuickAddParser.TryParse("Morning Coffee at 8am", now);
        Assert.NotNull(pastTime);
        Assert.Equal(new DateTime(2026, 12, 27, 8, 0, 0), pastTime!.StartLocal.DateTime);

        var inDays = QuickAddParser.TryParse("Ship release in 3 days at 11:15am", now);
        Assert.NotNull(inDays);
        Assert.Equal("Ship release", inDays!.Title);
        Assert.Equal(new DateTime(2026, 12, 29, 11, 15, 0), inDays.StartLocal.DateTime);
    }

    [Fact]
    public void IcsCalendarParser_ParsesUnfoldedEventsDurationsAndWeeklyRRule()
    {
        string ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:ev-1
            SUMMARY:Weekly Design
              Sync
            DTSTART:20261228T090000
            DURATION:PT45M
            RRULE:FREQ=WEEKLY;BYDAY=MO,WE;COUNT=3
            END:VEVENT
            BEGIN:VEVENT
            UID:ev-2
            SUMMARY:New Year\, 2027
            DTSTART;VALUE=DATE:20270101
            END:VEVENT
            END:VCALENDAR
            """;

        var events = IcsCalendarParser.Parse(
            ics,
            "Work",
            new DateTime(2026, 12, 27),
            new DateTime(2027, 1, 10));

        Assert.Equal(4, events.Count);
        Assert.Equal("Weekly Design Sync", events[0].Title);
        Assert.Equal(TimeSpan.FromMinutes(45), events[0].EndLocal - events[0].StartLocal);
        Assert.Contains(events, e => e.IsAllDay && e.Title == "New Year, 2027");
    }

    [Fact]
    public void CalendarAndTodoStore_PersistsEventsTodosAndComputesNextUpcomingEvent()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cove-cal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string settingsPath = Path.Combine(dir, "settings.json");
        try
        {
            using var settings = new JsonSettingsStore(settingsPath);
            using var store = new CalendarAndTodoStore(settings, dir);

            var now = new DateTimeOffset(2026, 12, 26, 14, 0, 0, TimeSpan.FromHours(7));
            var added = store.AddQuickEvent("Call Alex at 14:10", now);
            Assert.NotNull(added);

            var next = store.GetNextUpcomingEvent(now, TimeSpan.FromMinutes(15));
            Assert.NotNull(next);
            Assert.Equal("Call Alex", next!.Title);

            var todo = store.AddTodo("Ship Tier 2");
            Assert.NotNull(todo);
            Assert.False(todo!.IsCompleted);
            store.ToggleTodo(todo.Id);
            Assert.True(store.GetTodos().Single().IsCompleted);

            // Verify persistence across reload
            using var reloaded = new CalendarAndTodoStore(settings, dir);
            Assert.Single(reloaded.GetTodos());
            Assert.True(reloaded.GetTodos()[0].IsCompleted);
            Assert.Single(reloaded.GetEventsInRange(now.Date, now.Date.AddDays(1)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AiUsageParser_ParsesOpenSchemaClaudeFormatAndComputesPace()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var resetsAt = nowUtc.AddHours(2); // 2h left out of a 5h (300m) window -> 60% elapsed

        string openJson = $$"""
            {
              "name": "Budget",
              "windows": [
                {
                  "label": "Tokens",
                  "used": 160,
                  "of": 200,
                  "resets_at": "{{resetsAt:O}}",
                  "minutes": 300
                }
              ]
            }
            """;

        var parsed = AiUsageParser.ParseJson(openJson, "Custom", nowUtc);
        Assert.Single(parsed);
        Assert.Equal("Budget", parsed[0].Name);
        var win = Assert.Single(parsed[0].Windows);
        Assert.Equal(80.0, win.UsedPercent, precision: 1);
        Assert.Equal(20.0, win.RemainingPercent, precision: 1);
        Assert.True(win.IsOverPace); // 80% used in 60% elapsed -> projected 133% -> fast pace!
        Assert.Equal("160 / 200", win.DetailValue);

        string claudeJson = $$"""
            {
              "name": "Claude Pro",
              "five_hour": { "utilization": 0.25, "resets_at": "{{resetsAt:O}}" },
              "seven_day": { "utilization": 42, "resets_at": "{{nowUtc.AddDays(3):O}}" }
            }
            """;
        var claude = AiUsageParser.ParseJson(claudeJson, "Claude", nowUtc);
        Assert.Single(claude);
        Assert.Equal(2, claude[0].Windows.Count);
        Assert.Equal(75.0, claude[0].Windows[0].RemainingPercent, precision: 1);
        Assert.False(claude[0].Windows[0].IsOverPace);

        // Corrupt JSON returns empty without throwing
        Assert.Empty(AiUsageParser.ParseJson("{ bad json", "Custom", nowUtc));
    }

    [Fact]
    public void GitHubReleaseParser_ValidatesSemVerDraftsSha256AndVersionOutput()
    {
        byte[] samplePayload = Encoding.UTF8.GetBytes("cove-release-binary");
        string expectedSha = Convert.ToHexString(SHA256.HashData(samplePayload)).ToLowerInvariant();

        string releaseJson = $$"""
            {
              "tag_name": "v2.4.0",
              "name": "Cove 2.4.0",
              "draft": false,
              "prerelease": false,
              "body": "Tier 2 features",
              "html_url": "https://github.com/enclaireee/Verre/releases/tag/v2.4.0",
              "published_at": "2026-12-26T12:00:00Z",
              "assets": [
                {
                  "name": "Cove.exe",
                  "browser_download_url": "https://github.com/enclaireee/Verre/releases/download/v2.4.0/Cove.exe",
                  "digest": "sha256:{{expectedSha}}"
                }
              ]
            }
            """;

        var rel = GitHubReleaseParser.ParseLatestRelease(releaseJson, "2.3.0");
        Assert.NotNull(rel);
        Assert.Equal("2.4.0", rel!.Version);
        Assert.Equal(expectedSha, rel.ExpectedSha256);

        // Older or equal version returns null
        Assert.Null(GitHubReleaseParser.ParseLatestRelease(releaseJson, "2.4.0"));
        Assert.Null(GitHubReleaseParser.ParseLatestRelease(releaseJson, "2.5.0"));

        // Draft/prerelease returns null
        Assert.Null(GitHubReleaseParser.ParseLatestRelease(releaseJson.Replace("\"draft\": false", "\"draft\": true"), "2.3.0"));
        Assert.Null(GitHubReleaseParser.ParseLatestRelease(releaseJson.Replace("\"prerelease\": false", "\"prerelease\": true"), "2.3.0"));

        // SHA-256 & --version probe checks
        Assert.True(GitHubReleaseParser.VerifySha256Hex(samplePayload, expectedSha));
        Assert.False(GitHubReleaseParser.VerifySha256Hex(samplePayload, "deadbeef"));
        Assert.True(GitHubReleaseParser.MatchesExpectedVersionOutput("Cove 2.4.0\r\n", "2.4.0"));
        Assert.False(GitHubReleaseParser.MatchesExpectedVersionOutput("Cove 2.3.0\r\n", "2.4.0"));
    }

    [Fact]
    public void ShellSettings_Tier2OptionsRoundTripCleanly()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"cove-tier2-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new JsonSettingsStore(temp);
            var s = store.Current;
            s.Dock.MiddleClickAction = DockMiddleClickAction.CloseApp;
            s.Calendar.ShowNextEventInNotch = false;
            s.Calendar.NextEventLeadMinutes = 20;
            s.Calendar.IcsSources = ["https://example.com/cal.ics"];
            s.AiUsage.Enabled = true;
            s.AiUsage.ShowUsedInsteadOfRemaining = true;
            s.AiUsage.CustomSources = [@"C:\temp\usage.json"];
            s.Startup.CheckForUpdates = false;
            store.Save(s);

            using var reloaded = new JsonSettingsStore(temp);
            Assert.Equal(DockMiddleClickAction.CloseApp, reloaded.Current.Dock.MiddleClickAction);
            Assert.False(reloaded.Current.Calendar.ShowNextEventInNotch);
            Assert.Equal(20, reloaded.Current.Calendar.NextEventLeadMinutes);
            Assert.Single(reloaded.Current.Calendar.IcsSources);
            Assert.True(reloaded.Current.AiUsage.Enabled);
            Assert.True(reloaded.Current.AiUsage.ShowUsedInsteadOfRemaining);
            Assert.Single(reloaded.Current.AiUsage.CustomSources);
            Assert.False(reloaded.Current.Startup.CheckForUpdates);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
