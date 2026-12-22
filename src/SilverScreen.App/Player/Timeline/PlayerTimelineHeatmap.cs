using SilverScreen.Core.Domain;

namespace SilverScreen.Player.Timeline;

/// <summary>
///     Normalized, variance-checked replay intensity curve ready for timeline rendering.
///     Preserves relative intensity proportions (scaling by peak rather than min-max stretching)
///     and suppresses flat/low-variance curves.
/// </summary>
public sealed class TimelineHeatmapCurve
{
    public const double MinPeakIntensity = 1e-4;
    public const double MinNormalizedRange = 0.08;
    public const double MinNormalizedStdDev = 0.025;

    private readonly double[] _fractions;
    private readonly double[] _values;

    private TimelineHeatmapCurve(double[] fractions, double[] values)
    {
        _fractions = fractions;
        _values = values;
    }

    public int SampleCount => _values.Length;

    public static TimelineHeatmapCurve? TryCreate(
        IReadOnlyList<YouTubeReplayHeatmapSegment>? segments,
        TimeSpan duration)
    {
        if (segments is null || segments.Count < 2 || duration <= TimeSpan.Zero)
            return null;

        var totalSeconds = duration.TotalSeconds;
        var points = new List<(double Fraction, double Raw)>(segments.Count);
        var ordered = true;
        var maxRaw = 0.0;
        var minRaw = double.PositiveInfinity;

        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.Duration <= TimeSpan.Zero || !double.IsFinite(seg.Intensity) || seg.Intensity < 0.0)
                continue;

            var raw = Math.Clamp(seg.Intensity, 0.0, 1.0);
            var midSeconds = seg.Start.TotalSeconds + seg.Duration.TotalSeconds * 0.5;
            var fraction = Math.Clamp(midSeconds / totalSeconds, 0.0, 1.0);

            if (points.Count > 0 && fraction < points[^1].Fraction)
                ordered = false;

            if (raw > maxRaw) maxRaw = raw;
            if (raw < minRaw) minRaw = raw;
            points.Add((fraction, raw));
        }

        if (points.Count < 2 || maxRaw <= MinPeakIntensity)
            return null;

        if (!ordered)
            points.Sort(static (a, b) => a.Fraction.CompareTo(b.Fraction));

        var normalizedRange = 1.0 - minRaw / maxRaw;
        if (normalizedRange < MinNormalizedRange)
            return null;

        var count = points.Count;
        var fractions = new double[count];
        var values = new double[count];
        var sum = 0.0;

        for (var i = 0; i < count; i++)
        {
            fractions[i] = points[i].Fraction;
            var normalized = Math.Clamp(points[i].Raw / maxRaw, 0.0, 1.0);
            values[i] = normalized;
            sum += normalized;
        }

        var mean = sum / count;
        var varianceSum = 0.0;
        for (var i = 0; i < count; i++)
        {
            var diff = values[i] - mean;
            varianceSum += diff * diff;
        }

        var stdDev = Math.Sqrt(varianceSum / count);
        if (stdDev < MinNormalizedStdDev)
            return null;

        return new TimelineHeatmapCurve(fractions, values);
    }

    public double Sample(double fraction)
    {
        var f = Math.Clamp(fraction, 0.0, 1.0);
        if (f <= _fractions[0])
            return _values[0];

        var last = _fractions.Length - 1;
        if (f >= _fractions[last])
            return _values[last];

        var low = 0;
        var high = last;
        while (low + 1 < high)
        {
            var mid = low + (high - low) / 2;
            if (_fractions[mid] <= f)
                low = mid;
            else
                high = mid;
        }

        var span = _fractions[high] - _fractions[low];
        if (span <= 1e-9)
            return _values[high];

        var t = (f - _fractions[low]) / span;
        return _values[low] + (_values[high] - _values[low]) * t;
    }
}
