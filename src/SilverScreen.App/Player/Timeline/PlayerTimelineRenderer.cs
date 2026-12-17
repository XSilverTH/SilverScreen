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
    bool ShowSponsorBlockSegments);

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
            ? Lerp(0.24, Lerp(0.32, 0.40, drag), interaction)
            : 0.16;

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

            // 2. Hover preview fill (between playhead and pointer when hovering ahead)
            if (model.CanSeek && hover > 0.01 && drag < 0.01 && hoverX is { } hx && hx > progressX)
            {
                var previewStart = Math.Max(segLeft, progressX);
                var previewEnd = Math.Min(segRight, hx);
                if (previewEnd > previewStart)
                {
                    cr.SetSourceRgba(1.0, 1.0, 1.0, 0.28 * hover);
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

    private static double Lerp(double a, double b, double t)
    {
        return a + (b - a) * t;
    }
}
