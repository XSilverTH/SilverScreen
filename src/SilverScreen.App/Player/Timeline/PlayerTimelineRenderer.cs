using Cairo;
using SilverScreen.Core.Player;

namespace SilverScreen.Player.Timeline;

/// <summary>
///     Immutable snapshot of everything needed to paint a single timeline frame.
/// </summary>
internal readonly record struct PlayerTimelineRenderModel(
    double ProgressFraction,
    double? HoverFraction,
    double HoverProgress,
    double DragProgress,
    bool CanSeek,
    bool IsLive,
    TimeSpan Duration,
    IReadOnlyList<TimelineChapterSegment> Chapters,
    IReadOnlyList<SponsorBlockSegment> SponsorBlockSegments,
    bool ShowSponsorBlockSegments,
    IReadOnlyList<TimelineBufferRange> BufferedRanges,
    bool IsBuffering = false,
    double BufferingPulse = 0.0,
    double BufferOpacity = 1.0,
    TimelineHeatmapCurve? Heatmap = null);

/// <summary>
///     Pure Cairo renderer for the custom segmented timeline bar:
///     YouTube-style chapter gaps, hovered-chapter expansion, hover preview fill,
///     progress fill, SponsorBlock segments, live indicator, and animated thumb.
/// </summary>
internal static class PlayerTimelineRenderer
{
    public const double HorizontalPadding = 10.0;

    private const double IdleBarHeight = 4.0;
    private const double HoveredBarHeight = 5.5;
    private const double ActiveChapterHeight = 8.5;
    private const double DragActiveHeight = 9.5;
    private const double ChapterGapWidth = 2.5;
    private const double InnerCornerRadius = 1.5;

    private const double HoveredThumbRadius = 7.0;
    private const double DragThumbRadius = 8.5;
    private const double DragHaloExtraRadius = 4.5;

    private const double HeatmapRevealThreshold = 0.005;
    private const double HeatmapHoverMaxHeight = 24.0;
    private const double HeatmapDragMaxHeight = 26.0;
    private const double HeatmapIdleAirGap = 2.0;
    private const double HeatmapHoverAirGap = 3.0;
    private const double HeatmapDragAirGap = 4.5;
    private const double HeatmapActiveHeightScale = 1.06;
    private const double HeatmapInactiveHeightScale = 0.88;
    private const double HeatmapIntensityExponent = 1.32;
    private const double HeatmapStrokeExponent = 0.85;
    private const double HeatmapCatmullRomTension = 0.45;
    private const double HeatmapHaloLineWidth = 3.4;
    private const double HeatmapContourLineWidth = 1.75;

    public static void RenderHeatmap(Context cr, int width, int height, double barCenterY, in PlayerTimelineRenderModel model)
    {
        var trackWidth = width - HorizontalPadding * 2.0;
        if (trackWidth <= 0 || height <= 0 || !model.CanSeek || model.IsLive || model.Heatmap is not { } heatmap)
            return;

        var hover = Math.Clamp(model.HoverProgress, 0.0, 1.0);
        var drag = Math.Clamp(model.DragProgress, 0.0, 1.0);
        var interaction = Math.Max(hover, drag);
        if (interaction <= HeatmapRevealThreshold)
            return;

        var reveal = interaction;
        var opacityEnv = Math.Clamp(reveal * 1.15, 0.0, 1.0);
        var maxH = Lerp(0.0, Lerp(HeatmapHoverMaxHeight, HeatmapDragMaxHeight, drag), reveal);
        var airGap = Lerp(HeatmapIdleAirGap, Lerp(HeatmapHoverAirGap, HeatmapDragAirGap, drag), reveal);

        var progressFraction = Math.Clamp(model.ProgressFraction, 0.0, 1.0);
        var progressX = HorizontalPadding + progressFraction * trackWidth;
        var activeFraction = drag > 0.01 ? progressFraction : model.HoverFraction;

        var chapters = model.Chapters;
        var hasMultipleChapters = chapters.Count > 1;
        var halfGap = hasMultipleChapters ? ChapterGapWidth / 2.0 : 0.0;

        var baseBarHeight = Lerp(IdleBarHeight, HoveredBarHeight, interaction);
        var emphasizedBarHeight = Lerp(
            Lerp(IdleBarHeight, ActiveChapterHeight, hover),
            DragActiveHeight,
            drag);

        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];
            var isFirst = i == 0;
            var isLast = i == chapters.Count - 1;

            var segLeft = HorizontalPadding + chapter.StartFraction * trackWidth + (isFirst ? 0.0 : halfGap);
            var segRight = HorizontalPadding + chapter.EndFraction * trackWidth - (isLast ? 0.0 : halfGap);
            var segWidth = segRight - segLeft;
            if (segWidth <= 1.0)
                continue;

            var isEmphasized = !hasMultipleChapters ||
                               (activeFraction is { } af &&
                                interaction > 0.01 &&
                                af >= chapter.StartFraction &&
                                (af < chapter.EndFraction || (isLast && af <= chapter.EndFraction)));

            var segHeight = isEmphasized ? emphasizedBarHeight : baseBarHeight;
            var baselineY = barCenterY - segHeight / 2.0 - airGap;
            var chMaxH = maxH * (isEmphasized ? HeatmapActiveHeightScale : HeatmapInactiveHeightScale);

            var steps = Math.Max(10, (int)(segWidth / 2.6));
            var pts = new HeatmapPoint[steps + 1];
            for (var s = 0; s <= steps; s++)
            {
                var x = segLeft + s / (double)steps * segWidth;
                var f = (x - HorizontalPadding) / trackWidth;
                var val = heatmap.Sample(f);
                var y = baselineY - Math.Pow(val, HeatmapIntensityExponent) * chMaxH;
                pts[s] = new HeatmapPoint(x, y, val);
            }

            cr.Save();
            cr.Rectangle(segLeft, baselineY - chMaxH - 8.0, segWidth, chMaxH + 9.0);
            cr.Clip();

            // 1. Soft vertical white gradient fill (D1 · Contour + Soft Fill)
            TraceCatmullRom(cr, pts, HeatmapCatmullRomTension);
            cr.LineTo(segRight, baselineY);
            cr.LineTo(segLeft, baselineY);
            cr.ClosePath();

            using (var fillGrad = new LinearGradient(0.0, baselineY - chMaxH, 0.0, baselineY))
            {
                fillGrad.AddColorStopRgba(0.0, 1.0, 1.0, 1.0, (isEmphasized ? 0.34 : 0.20) * opacityEnv);
                fillGrad.AddColorStopRgba(1.0, 1.0, 1.0, 1.0, 0.02 * opacityEnv);
                cr.SetSource(fillGrad);
                cr.FillPreserve();
            }

            if (progressX > segLeft)
            {
                cr.Save();
                cr.Clip();
                using (var playedGrad = new LinearGradient(0.0, baselineY - chMaxH, 0.0, baselineY))
                {
                    playedGrad.AddColorStopRgba(0.0, 1.0, 1.0, 1.0, 0.16 * opacityEnv);
                    playedGrad.AddColorStopRgba(1.0, 1.0, 1.0, 1.0, 0.0);
                    cr.SetSource(playedGrad);
                    cr.Rectangle(
                        segLeft,
                        baselineY - chMaxH - 8.0,
                        Math.Min(segWidth, progressX - segLeft),
                        chMaxH + 9.0);
                    cr.Fill();
                }

                cr.Restore();
            }
            else
            {
                cr.NewPath();
            }

            // 2. Protective dark halo behind the contour stroke
            TraceCatmullRom(cr, pts, HeatmapCatmullRomTension);
            cr.LineCap = LineCap.Round;
            cr.LineJoin = LineJoin.Round;
            cr.LineWidth = HeatmapHaloLineWidth;
            cr.SetSourceRgba(0.0, 0.0, 0.0, 0.36 * opacityEnv);
            cr.Stroke();

            // 3. Intensity-weighted crisp monochrome white contour
            using (var strokeGrad = new LinearGradient(segLeft, 0.0, segRight, 0.0))
            {
                var stopStride = Math.Max(1, pts.Length / 16);
                var peakAlpha = isEmphasized ? 0.96 : 0.70;
                for (var s = 0; s < pts.Length; s += stopStride)
                {
                    var stop = Math.Clamp((pts[s].X - segLeft) / segWidth, 0.0, 1.0);
                    var baseA = Lerp(0.10, peakAlpha, Math.Pow(pts[s].Value, HeatmapStrokeExponent));
                    strokeGrad.AddColorStopRgba(stop, 1.0, 1.0, 1.0, baseA * opacityEnv);
                }

                var lastBaseA = Lerp(0.10, peakAlpha, Math.Pow(pts[^1].Value, HeatmapStrokeExponent));
                strokeGrad.AddColorStopRgba(1.0, 1.0, 1.0, 1.0, lastBaseA * opacityEnv);

                TraceCatmullRom(cr, pts, HeatmapCatmullRomTension);
                cr.LineCap = LineCap.Round;
                cr.LineJoin = LineJoin.Round;
                cr.LineWidth = HeatmapContourLineWidth;
                cr.SetSource(strokeGrad);
                cr.Stroke();
            }

            cr.Restore();
        }
    }

    public static void Render(Context cr, int width, int height, in PlayerTimelineRenderModel model)
    {
        var trackWidth = width - HorizontalPadding * 2.0;
        if (trackWidth <= 0 || height <= 0)
            return;

        var centerY = height / 2.0;
        var hover = Math.Clamp(model.HoverProgress, 0.0, 1.0);
        var drag = Math.Clamp(model.DragProgress, 0.0, 1.0);
        var interaction = Math.Max(hover, drag);

        var progressFraction = model.IsLive ? 1.0 : Math.Clamp(model.ProgressFraction, 0.0, 1.0);
        var progressX = HorizontalPadding + progressFraction * trackWidth;

        double? hoverX = model.HoverFraction is { } hf
            ? HorizontalPadding + Math.Clamp(hf, 0.0, 1.0) * trackWidth
            : null;

        var activeFraction = drag > 0.01 ? progressFraction : model.HoverFraction;
        var chapters = model.Chapters;
        var hasMultipleChapters = chapters.Count > 1 && !model.IsLive;

        var baseBarHeight = Lerp(IdleBarHeight, HoveredBarHeight, interaction);
        var emphasizedBarHeight = Lerp(
            Lerp(IdleBarHeight, ActiveChapterHeight, hover),
            DragActiveHeight,
            drag);

        var halfGap = hasMultipleChapters ? ChapterGapWidth / 2.0 : 0.0;
        var troughAlpha = model.CanSeek || model.IsLive
            ? Lerp(0.22, Lerp(0.28, 0.32, drag), interaction)
            : 0.16;

        var pulseWave = model.IsBuffering ? Math.Sin(model.BufferingPulse * Math.PI * 2.0) : 0.0;
        var bufferOpacity = Math.Clamp(model.BufferOpacity, 0.0, 1.0);
        var rawTargetBufferAlpha = Lerp(0.44, Lerp(0.50, 0.54, drag), interaction) + (model.IsBuffering ? 0.08 * pulseWave : 0.0);
        var targetBufferAlpha = Lerp(troughAlpha, rawTargetBufferAlpha, bufferOpacity);
        var bufferOverlayAlpha = ComputeOverlayAlpha(troughAlpha, targetBufferAlpha);
        var hasBufferedAhead = false;
        if (!model.IsLive && model.BufferedRanges.Count > 0)
        {
            for (var b = 0; b < model.BufferedRanges.Count; b++)
            {
                if (model.BufferedRanges[b].EndFraction > progressFraction + 1e-4)
                {
                    hasBufferedAhead = true;
                    break;
                }
            }
        }

        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];
            var isFirst = i == 0;
            var isLast = i == chapters.Count - 1;

            var segLeft = HorizontalPadding + chapter.StartFraction * trackWidth + (isFirst ? 0.0 : halfGap);
            var segRight = HorizontalPadding + chapter.EndFraction * trackWidth - (isLast ? 0.0 : halfGap);
            var segWidth = segRight - segLeft;
            if (segWidth <= 0.5)
                continue;

            var isEmphasized = !hasMultipleChapters ||
                               (activeFraction is { } af &&
                                interaction > 0.01 &&
                                af >= chapter.StartFraction &&
                                (af < chapter.EndFraction || (isLast && af <= chapter.EndFraction)));

            var segHeight = isEmphasized ? emphasizedBarHeight : baseBarHeight;
            var segY = centerY - segHeight / 2.0;
            var rLeft = isFirst ? segHeight / 2.0 : InnerCornerRadius;
            var rRight = isLast ? segHeight / 2.0 : InnerCornerRadius;

            cr.Save();
            AppendRoundedRect(cr, segLeft, segY, segWidth, segHeight, rLeft, rRight);
            cr.Clip();

            // 1. Trough background
            cr.SetSourceRgba(1.0, 1.0, 1.0, troughAlpha);
            cr.Rectangle(segLeft, segY, segWidth, segHeight);
            cr.Fill();

            // 2. Buffered range(s)
            if (!model.IsLive && model.BufferedRanges.Count > 0 && bufferOverlayAlpha > 0.001)
            {
                cr.SetSourceRgba(1.0, 1.0, 1.0, bufferOverlayAlpha);
                for (var b = 0; b < model.BufferedRanges.Count; b++)
                {
                    var range = model.BufferedRanges[b];
                    var startFrac = Math.Clamp(range.StartFraction, 0.0, 1.0);
                    var endFrac = Math.Clamp(range.EndFraction, 0.0, 1.0);
                    if (endFrac <= startFrac) continue;

                    var rangeStartX = HorizontalPadding + startFrac * trackWidth;
                    var rangeEndX = HorizontalPadding + endFrac * trackWidth;
                    if (rangeEndX - rangeStartX < 2.0 &&
                        model.Duration > TimeSpan.Zero &&
                        (endFrac - startFrac) * model.Duration.TotalSeconds > 0.5)
                    {
                        rangeEndX = Math.Min(HorizontalPadding + trackWidth, rangeStartX + 2.0);
                    }

                    var bufLeft = Math.Max(segLeft, rangeStartX);
                    var bufRight = Math.Min(segRight, rangeEndX);
                    if (bufRight <= bufLeft) continue;

                    if (bufRight < segRight - 0.5)
                    {
                        var capRadius = Math.Min(InnerCornerRadius, segHeight / 2.0);
                        AppendRoundedRect(cr, bufLeft, segY, bufRight - bufLeft, segHeight, 0.0, capRadius);
                    }
                    else
                    {
                        cr.Rectangle(bufLeft, segY, bufRight - bufLeft, segHeight);
                    }

                    cr.Fill();
                }
            }
            else if (!model.IsLive && model.IsBuffering && !hasBufferedAhead && segRight > progressX)
            {
                var sheenStart = Math.Max(segLeft, progressX);
                var sheenWidth = segRight - sheenStart;
                if (sheenWidth > 0.0)
                {
                    var sheenAlpha = 0.08 * (0.5 + 0.5 * pulseWave);
                    cr.SetSourceRgba(1.0, 1.0, 1.0, sheenAlpha);
                    cr.Rectangle(sheenStart, segY, sheenWidth, segHeight);
                    cr.Fill();
                }
            }

            // 3. Hover preview fill (between playhead and pointer when hovering ahead)
            if (model.CanSeek && hover > 0.01 && drag < 0.01 && hoverX is { } hx && hx > progressX)
            {
                var previewStart = Math.Max(segLeft, progressX);
                var previewEnd = Math.Min(segRight, hx);
                if (previewEnd > previewStart)
                {
                    cr.SetSourceRgba(1.0, 1.0, 1.0, 0.20 * hover);
                    cr.Rectangle(previewStart, segY, previewEnd - previewStart, segHeight);
                    cr.Fill();
                }
            }

            // 3. Progress fill
            if (model.IsLive)
            {
                cr.SetSourceRgba(0.90, 0.20, 0.20, 0.94);
                cr.Rectangle(segLeft, segY, segWidth, segHeight);
                cr.Fill();
            }
            else if (progressX > segLeft)
            {
                var fillEnd = Math.Min(segRight, progressX);
                var fillAlpha = model.CanSeek ? 0.96 : 0.55;
                cr.SetSourceRgba(1.0, 1.0, 1.0, fillAlpha);
                cr.Rectangle(segLeft, segY, fillEnd - segLeft, segHeight);
                cr.Fill();
            }

            // 4. SponsorBlock segments (clipped cleanly inside each chapter segment)
            if (model.ShowSponsorBlockSegments &&
                !model.IsLive &&
                model.Duration > TimeSpan.Zero &&
                model.SponsorBlockSegments.Count > 0)
            {
                var totalSeconds = model.Duration.TotalSeconds;
                foreach (var sb in model.SponsorBlockSegments)
                {
                    if (sb.Start >= model.Duration) continue;
                    var sbStartX = HorizontalPadding +
                                   Math.Clamp(sb.Start.TotalSeconds / totalSeconds, 0.0, 1.0) * trackWidth;
                    var sbEndX = HorizontalPadding +
                                 Math.Clamp(sb.End.TotalSeconds / totalSeconds, 0.0, 1.0) * trackWidth;
                    var clippedStart = Math.Max(segLeft, sbStartX);
                    var clippedEnd = Math.Min(segRight, Math.Max(sbStartX + 2.0, sbEndX));
                    if (clippedEnd <= clippedStart) continue;

                    var color = SponsorBlockCategories.GetColor(sb.Category);
                    cr.SetSourceRgba(
                        color.Red / 255.0,
                        color.Green / 255.0,
                        color.Blue / 255.0,
                        Math.Clamp(color.Opacity, 0.65, 0.95));
                    cr.Rectangle(clippedStart, segY, clippedEnd - clippedStart, segHeight);
                    cr.Fill();
                }
            }

            cr.Restore();
        }

        // 5. Live edge indicator dot
        if (model.IsLive)
        {
            var dotX = HorizontalPadding + trackWidth;
            cr.SetSourceRgba(0.90, 0.20, 0.20, 0.30);
            cr.Arc(dotX, centerY, 7.0, 0, Math.PI * 2.0);
            cr.Fill();

            cr.SetSourceRgba(0.96, 0.24, 0.24, 1.0);
            cr.Arc(dotX, centerY, 4.0, 0, Math.PI * 2.0);
            cr.Fill();
            return;
        }

        // 6. Animated scrubber thumb
        if (!model.CanSeek || interaction <= 0.01)
            return;

        var thumbRadius = Lerp(
            Lerp(0.0, HoveredThumbRadius, hover),
            DragThumbRadius,
            drag);

        if (thumbRadius <= 0.5)
            return;

        // Dragging outer halo ring
        if (drag > 0.01)
        {
            cr.SetSourceRgba(1.0, 1.0, 1.0, 0.26 * drag);
            cr.Arc(progressX, centerY, thumbRadius + DragHaloExtraRadius * drag, 0, Math.PI * 2.0);
            cr.Fill();
        }

        // Soft drop shadow
        cr.SetSourceRgba(0.0, 0.0, 0.0, 0.42 * interaction);
        cr.Arc(progressX, centerY + 1.25, thumbRadius + 0.75, 0, Math.PI * 2.0);
        cr.Fill();

        // Crisp white thumb
        cr.SetSourceRgba(1.0, 1.0, 1.0, 1.0);
        cr.Arc(progressX, centerY, thumbRadius, 0, Math.PI * 2.0);
        cr.Fill();
    }

    private static void AppendRoundedRect(
        Context cr,
        double x,
        double y,
        double w,
        double h,
        double rLeft,
        double rRight)
    {
        var maxR = Math.Min(w / 2.0, h / 2.0);
        var rl = Math.Clamp(rLeft, 0.0, maxR);
        var rr = Math.Clamp(rRight, 0.0, maxR);

        cr.NewSubPath();
        cr.Arc(x + w - rr, y + rr, rr, -Math.PI / 2.0, 0);
        cr.Arc(x + w - rr, y + h - rr, rr, 0, Math.PI / 2.0);
        cr.Arc(x + rl, y + h - rl, rl, Math.PI / 2.0, Math.PI);
        cr.Arc(x + rl, y + rl, rl, Math.PI, 3.0 * Math.PI / 2.0);
        cr.ClosePath();
    }

    private static double ComputeOverlayAlpha(double baseAlpha, double targetEffectiveAlpha)
    {
        var clampedTarget = Math.Clamp(targetEffectiveAlpha, 0.0, 1.0);
        if (clampedTarget <= baseAlpha)
            return 0.0;

        var denominator = Math.Max(0.001, 1.0 - baseAlpha);
        return Math.Clamp((clampedTarget - baseAlpha) / denominator, 0.0, 1.0);
    }

    private static void TraceCatmullRom(Context cr, HeatmapPoint[] pts, double tension)
    {
        if (pts.Length < 2)
            return;

        cr.MoveTo(pts[0].X, pts[0].Y);
        if (pts.Length == 2)
        {
            cr.LineTo(pts[1].X, pts[1].Y);
            return;
        }

        var factor = tension / 3.0;
        for (var i = 0; i < pts.Length - 1; i++)
        {
            var p0 = pts[Math.Max(0, i - 1)];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = pts[Math.Min(pts.Length - 1, i + 2)];

            var c1x = p1.X + (p2.X - p0.X) * factor;
            var c1y = p1.Y + (p2.Y - p0.Y) * factor;
            var c2x = p2.X - (p3.X - p1.X) * factor;
            var c2y = p2.Y - (p3.Y - p1.Y) * factor;
            cr.CurveTo(c1x, c1y, c2x, c2y, p2.X, p2.Y);
        }
    }

    private readonly record struct HeatmapPoint(double X, double Y, double Value);

    private static double Lerp(double a, double b, double t)
    {
        return a + (b - a) * t;
    }
}
