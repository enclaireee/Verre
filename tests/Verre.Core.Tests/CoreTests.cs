using Verre.Core.Clipboard;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Dock;
using Verre.Core.Focus;
using Verre.Core.Lyrics;
using Verre.Core.Physics;
using Verre.Core.Spotlight;
using Verre.Core.Workspaces;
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

        // Near-achromatic falls back to legible SkyBlue, never muddy grey
        Assert.Equal(new RgbColor(91, 164, 255), darkSurfaceFromBlack);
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
        string temp = Path.Combine(Path.GetTempPath(), $"verre-frec-rm-{Guid.NewGuid():N}.json");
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
        string temp = Path.Combine(Path.GetTempPath(), $"verre-frec-{Guid.NewGuid():N}.json");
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

        var b64 = InlineToolEvaluator.TryEvaluate("b64 verre");
        Assert.NotNull(b64);
        Assert.Equal("dmVycmU=", b64!.CopyText);

        var unb64 = InlineToolEvaluator.TryEvaluate("unb64 dmVycmU=");
        Assert.NotNull(unb64);
        Assert.Equal("verre", unb64!.CopyText);
    }

    [Fact]
    public void SnippetStore_ExpandsTokensAndPersists()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"verre-snip-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SnippetStore(temp);
            store.Upsert(new SnippetItem("sig", ";sig", "Signature", "Best — {clipboard} ({date})"));
            string expanded = store.ExpandTokens("Best — {clipboard} ({date})", "Verre");
            Assert.Contains("Verre", expanded);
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
        string temp = Path.Combine(Path.GetTempPath(), $"verre-v2-mig-{Guid.NewGuid():N}.json");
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
        string temp = Path.Combine(Path.GetTempPath(), $"verre-custom-{Guid.NewGuid():N}.json");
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
        string dir = Path.Combine(Path.GetTempPath(), $"verre-corrupt-{Guid.NewGuid():N}");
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
        string dir = Path.Combine(Path.GetTempPath(), $"verre-reload-{Guid.NewGuid():N}");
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
        string dir = Path.Combine(Path.GetTempPath(), $"verre-atomic-{Guid.NewGuid():N}");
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
