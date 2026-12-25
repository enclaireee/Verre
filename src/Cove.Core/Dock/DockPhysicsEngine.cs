namespace Cove.Core.Dock;

/// <summary>
/// Input descriptor for a single slot along the dock strip (either an interactive tile or a divider).
/// </summary>
public readonly record struct DockSlotInput(
    double BaseWidth,
    bool IsInteractive,
    double Presence01 = 1.0);

/// <summary>
/// Analytical target geometry for a single dock slot computed by <see cref="DockPhysicsEngine"/>.
/// </summary>
public readonly record struct DockSlotLayout(
    double RestCenterX,
    double CenterX,
    double Scale,
    double LiftY,
    double EffectiveWidth);

/// <summary>
/// Complete analytical layout frame for the dock strip and its surrounding glass capsule.
/// All coordinates are in device-independent pixels relative to the dock's horizontal center (0.0).
/// </summary>
public readonly record struct DockLayoutFrame(
    double RestingTotalWidth,
    double ExpandedTotalWidth,
    double CapsuleLeft,
    double CapsuleWidth,
    int HoveredSlotIndex,
    DockSlotLayout[] Slots);

/// <summary>
/// Allocation-free summary header paired with a caller-owned <see cref="Span{DockSlotLayout}"/> buffer.
/// </summary>
public readonly record struct DockLayoutSummary(
    double RestingTotalWidth,
    double ExpandedTotalWidth,
    double CapsuleLeft,
    double CapsuleWidth,
    int HoveredSlotIndex,
    int SlotCount);

/// <summary>
/// Pure-C# macOS-grade dock wave physics engine.
/// Uses a C1-continuous raised-cosine influence kernel evaluated in resting strip space
/// (eliminating feedback jitter/oscillation) to compute smooth magnification, outward
/// neighbor displacement (zero icon overlap), vertical lift, and symmetric capsule breathing.
/// </summary>
public static class DockPhysicsEngine
{
    private const int StackAllocLimit = 64;

    /// <summary>
    /// Computes resting and cursor-magnified horizontal layout for all dock slots.
    /// Coordinates are centered around X = 0.0 so the glass capsule expands symmetrically.
    /// </summary>
    /// <param name="slots">Ordered slots (tiles and separators).</param>
    /// <param name="iconSize">Base icon size in DIPs.</param>
    /// <param name="itemSpacing">Base horizontal spacing between icons in DIPs.</param>
    /// <param name="horizontalPadding">Left/right glass capsule padding in DIPs.</param>
    /// <param name="cursorXFromCenter">Pointer X relative to the dock center (0.0), or NaN when inactive.</param>
    /// <param name="hoverStrength01">Smoothly animated hover engagement in [0..1].</param>
    /// <param name="magnificationStrength">Peak scale factor (e.g. 1.0 = off, 1.35 = +35%).</param>
    /// <param name="draggedSlotIndex">Optional index of slot currently being dragged (-1 when none).</param>
    public static DockLayoutFrame ComputeLayout(
        IReadOnlyList<DockSlotInput> slots,
        double iconSize,
        double itemSpacing,
        double horizontalPadding,
        double cursorXFromCenter,
        double hoverStrength01,
        double magnificationStrength,
        int draggedSlotIndex = -1)
    {
        int count = slots.Count;
        if (count == 0)
        {
            double emptyWidth = horizontalPadding * 2.0;
            return new DockLayoutFrame(0, 0, -emptyWidth / 2.0, emptyWidth, -1, Array.Empty<DockSlotLayout>());
        }

        Span<DockSlotInput> inputSpan = count <= StackAllocLimit
            ? stackalloc DockSlotInput[count]
            : new DockSlotInput[count];
        for (int i = 0; i < count; i++)
            inputSpan[i] = slots[i];

        var results = new DockSlotLayout[count];
        var summary = ComputeLayout(
            inputSpan,
            results,
            iconSize,
            itemSpacing,
            horizontalPadding,
            cursorXFromCenter,
            hoverStrength01,
            magnificationStrength,
            draggedSlotIndex);

        return new DockLayoutFrame(
            RestingTotalWidth: summary.RestingTotalWidth,
            ExpandedTotalWidth: summary.ExpandedTotalWidth,
            CapsuleLeft: summary.CapsuleLeft,
            CapsuleWidth: summary.CapsuleWidth,
            HoveredSlotIndex: summary.HoveredSlotIndex,
            Slots: results);
    }

    /// <summary>
    /// Zero-allocation 120Hz span overload writing slot geometries directly into <paramref name="outputSlots"/>.
    /// </summary>
    public static DockLayoutSummary ComputeLayout(
        ReadOnlySpan<DockSlotInput> slots,
        Span<DockSlotLayout> outputSlots,
        double iconSize,
        double itemSpacing,
        double horizontalPadding,
        double cursorXFromCenter,
        double hoverStrength01,
        double magnificationStrength,
        int draggedSlotIndex = -1)
    {
        int count = slots.Length;
        if (count == 0)
        {
            double emptyWidth = horizontalPadding * 2.0;
            return new DockLayoutSummary(0, 0, -emptyWidth / 2.0, emptyWidth, -1, 0);
        }

        if (outputSlots.Length < count)
            throw new ArgumentException("Output span must be at least as long as input slots.", nameof(outputSlots));

        double clampedHover = Math.Clamp(hoverStrength01, 0.0, 1.0);
        double maxGain = Math.Clamp(magnificationStrength - 1.0, 0.0, 0.65);
        double pitch = Math.Max(16.0, iconSize + itemSpacing);
        // Raised-cosine influence radius (~2.15 icon pitches on each side for a lush, continuous wave)
        double radius = pitch * 2.15;

        // 1. Compute resting widths on the stack (zero heap allocations for <= 64 slots)
        Span<double> restWidths = count <= StackAllocLimit
            ? stackalloc double[count]
            : new double[count];
        double totalRestWidth = 0.0;
        for (int i = 0; i < count; i++)
        {
            double p = Math.Clamp(slots[i].Presence01, 0.0, 1.0);
            double w = slots[i].BaseWidth * p;
            restWidths[i] = w;
            totalRestWidth += w;
        }

        // 2. Evaluate C1 raised-cosine magnification kernel in resting coordinate space (zero oscillation!)
        bool hasCursor = double.IsFinite(cursorXFromCenter) && clampedHover > 0.0005;
        bool magnifyEnabled = hasCursor && maxGain > 0.005;

        double runX = -totalRestWidth / 2.0;
        double totalExpandedWidth = 0.0;
        int hoveredIdx = -1;
        double closestDist = double.MaxValue;

        for (int i = 0; i < count; i++)
        {
            double restW = restWidths[i];
            double restCenter = runX + (restW / 2.0);
            runX += restW;

            double p = Math.Clamp(slots[i].Presence01, 0.0, 1.0);
            double weight = 0.0;

            if (hasCursor && slots[i].IsInteractive && p > 0.25)
            {
                double dx = Math.Abs(cursorXFromCenter - restCenter);
                if (dx < closestDist)
                {
                    closestDist = dx;
                    hoveredIdx = i;
                }

                if (magnifyEnabled && i != draggedSlotIndex && dx < radius)
                {
                    double normalized = dx / radius;
                    // Raised cosine bell: W(0)=1, W(1)=0, W'(0)=0, W'(1)=0 (silky C1 continuity)
                    weight = 0.5 * (Math.Cos(normalized * Math.PI) + 1.0);
                }
            }

            double scale = 1.0 + (maxGain * weight * clampedHover);
            // Extra horizontal breathing room proportional to icon enlargement so neighbors push apart cleanly
            double extraWidth = slots[i].IsInteractive
                ? iconSize * (scale - 1.0) * 0.94 * p
                : 0.0;

            double effW = restW + extraWidth;
            // Smooth upward rise synced to the wave curve (icon rises gracefully above the glass rim)
            double liftY = slots[i].IsInteractive
                ? -Math.Min(16.0, iconSize * 0.42 * (scale - 1.0) * 1.45)
                : 0.0;

            outputSlots[i] = new DockSlotLayout(
                RestCenterX: restCenter,
                CenterX: 0.0,
                Scale: scale,
                LiftY: liftY,
                EffectiveWidth: effW);
            totalExpandedWidth += effW;
        }

        // Only consider a tile hovered if the cursor is reasonably within its slot neighborhood
        if (hoveredIdx >= 0 && closestDist > pitch * 0.72)
            hoveredIdx = -1;

        // 3. Place expanded slots symmetrically centered around 0.0
        double expX = -totalExpandedWidth / 2.0;
        for (int i = 0; i < count; i++)
        {
            var cur = outputSlots[i];
            double center = expX + (cur.EffectiveWidth / 2.0);
            outputSlots[i] = cur with { CenterX = center };
            expX += cur.EffectiveWidth;
        }

        double capsuleWidth = totalExpandedWidth + (horizontalPadding * 2.0);
        return new DockLayoutSummary(
            RestingTotalWidth: totalRestWidth,
            ExpandedTotalWidth: totalExpandedWidth,
            CapsuleLeft: -capsuleWidth / 2.0,
            CapsuleWidth: capsuleWidth,
            HoveredSlotIndex: hoveredIdx,
            SlotCount: count);
    }

    /// <summary>
    /// Evaluates an authentic damped macOS-style vertical launch bounce curve at elapsed time <paramref name="elapsedSeconds"/>.
    /// Produces 2 crisp parabolic gravity hops (height decays smoothly, zero abrupt pop).
    /// Returns (offsetY &lt;= 0, squashScaleX, squashScaleY, isComplete).
    /// </summary>
    public static (double OffsetY, double ScaleX, double ScaleY, bool IsComplete) EvaluateLaunchBounce(
        double elapsedSeconds,
        double peakHeightDip = 18.0)
    {
        if (elapsedSeconds < 0 || !double.IsFinite(elapsedSeconds))
            return (0, 1.0, 1.0, false);

        const double hop1Duration = 0.34;
        const double hop2Duration = 0.26;
        const double settleDuration = 0.12;
        const double totalDuration = hop1Duration + hop2Duration + settleDuration;

        if (elapsedSeconds >= totalDuration)
            return (0, 1.0, 1.0, true);

        if (elapsedSeconds < hop1Duration)
        {
            double t = elapsedSeconds / hop1Duration; // [0..1]
            // Parabolic gravity arc: 4 * t * (1 - t)
            double arc = 4.0 * t * (1.0 - t);
            double offsetY = -peakHeightDip * arc;
            // Subtle vertical stretch near launch & landing
            double stretch = 0.045 * Math.Sin(t * Math.PI);
            return (offsetY, 1.0 - stretch * 0.5, 1.0 + stretch, false);
        }

        double t2 = elapsedSeconds - hop1Duration;
        if (t2 < hop2Duration)
        {
            double u = t2 / hop2Duration;
            double arc = 4.0 * u * (1.0 - u);
            double offsetY = -(peakHeightDip * 0.48) * arc;
            double stretch = 0.025 * Math.Sin(u * Math.PI);
            return (offsetY, 1.0 - stretch * 0.5, 1.0 + stretch, false);
        }

        // Gentle elastic landing squash that settles back to (1, 1)
        double s = (t2 - hop2Duration) / settleDuration; // [0..1]
        double squash = Math.Sin(s * Math.PI) * 0.055 * (1.0 - s * 0.4);
        return (0, 1.0 + squash, 1.0 - squash, false);
    }

    /// <summary>
    /// Computes the target slot index when dragging a pinned app horizontally to reorder it.
    /// </summary>
    public static int ComputeReorderIndex(
        double draggedCenterX,
        IReadOnlyList<double> pinnedRestCenters,
        int currentIndex)
    {
        if (pinnedRestCenters.Count <= 1)
            return Math.Clamp(currentIndex, 0, Math.Max(0, pinnedRestCenters.Count - 1));

        int bestIdx = currentIndex;
        double bestDist = double.MaxValue;
        for (int i = 0; i < pinnedRestCenters.Count; i++)
        {
            double d = Math.Abs(draggedCenterX - pinnedRestCenters[i]);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    public static int ComputeReorderIndex(
        double draggedCenterX,
        double[] pinnedRestCenters,
        int currentIndex) =>
        ComputeReorderIndex(draggedCenterX, pinnedRestCenters.AsSpan(), currentIndex);

    /// <summary>
    /// Zero-allocation span overload for computing the target pinned reorder index during drag.
    /// </summary>
    public static int ComputeReorderIndex(
        double draggedCenterX,
        ReadOnlySpan<double> pinnedRestCenters,
        int currentIndex)
    {
        if (pinnedRestCenters.Length <= 1)
            return Math.Clamp(currentIndex, 0, Math.Max(0, pinnedRestCenters.Length - 1));

        int bestIdx = currentIndex;
        double bestDist = double.MaxValue;
        for (int i = 0; i < pinnedRestCenters.Length; i++)
        {
            double d = Math.Abs(draggedCenterX - pinnedRestCenters[i]);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }
}
