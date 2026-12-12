using System.Windows;

namespace QqAiAssistant.App.Presentation;

internal static partial class ModelMonitorMaterialOrbits
{
    internal const double PeriodSeconds = 60;
    internal const double CircleClearance = 40;
    private const int SampleCount = 2048;
    internal readonly record struct Body(Point Center, double Radius);
    private static bool ClearsCircle(Path path, Point center, double clearance)
    {
        var bounds = path.Bounds;
        bounds.Inflate(clearance, clearance);
        if (!bounds.Contains(center)) return true;
        var squared = clearance * clearance;
        return path.Samples.All(point => (point - center).LengthSquared >= squared);
    }

    internal sealed class Path
    {
        private const int ArcTableSize = 1024;
        private const int GuideSampleCount = 512;
        private readonly Lazy<(double[] Distance, double[] ParameterRate)>? _arc;
        private readonly double _circumference;
        private readonly Lazy<(Point[] Points, Rect Bounds, double MaxStep)> _sample;
        private readonly Func<double, Point> _position;
        private IReadOnlyList<Point>? _guidePoints;

        public Path(Point center, double radius, bool reverse = false)
        {
            // A circle is already parametrized by arc length.
            _position = turn => center + Polar(radius, (reverse ? -Math.Tau : Math.Tau) * turn);
            HostCount = 1;
            _circumference = Math.Tau * radius;
            _sample = new(BuildSamples);
        }

        public Path(Func<double, Point> position, Func<double, Vector> velocity, int hostCount)
        {
            _position = position;
            HostCount = hostCount;
            _arc = new(() => BuildArc(velocity));
            _sample = new(BuildSamples);
        }

        private static (double[] Distance, double[] ParameterRate) BuildArc(Func<double, Vector> velocity)
        {
            var distance = new double[ArcTableSize + 1];
            var parameterRate = new double[ArcTableSize + 1];
            var previousSpeed = velocity(0).Length;
            parameterRate[0] = 1 / previousSpeed;
            for (var i = 1; i <= ArcTableSize; i++)
            {
                var currentSpeed = velocity(i / (double)ArcTableSize).Length;
                var middleSpeed = velocity((i - 0.5) / ArcTableSize).Length;
                distance[i] = distance[i - 1] + (previousSpeed + 4 * middleSpeed + currentSpeed) / (6 * ArcTableSize);
                parameterRate[i] = 1 / currentSpeed;
                previousSpeed = currentSpeed;
            }
            return (distance, parameterRate);
        }

        private (Point[] Points, Rect Bounds, double MaxStep) BuildSamples()
        {
            var points = new Point[SampleCount];
            var bounds = Rect.Empty;
            var maxSquared = 0.0;
            var previous = PositionAtTurn(1 - 1.0 / SampleCount);
            for (var i = 0; i < SampleCount; i++)
            {
                var point = points[i] = PositionAtTurn(i / (double)SampleCount);
                maxSquared = Math.Max(maxSquared, (point - previous).LengthSquared);
                bounds.Union(point);
                previous = point;
            }
            return (points, bounds, Math.Sqrt(maxSquared));
        }

        public Point[] Samples => _sample.Value.Points;
        public Rect Bounds => _sample.Value.Bounds;
        public IReadOnlyList<Point> GuidePoints => _guidePoints ??= Array.AsReadOnly(Enumerable.Range(0, GuideSampleCount + 1)
            .Select(sample => Samples[sample * (SampleCount / GuideSampleCount) % SampleCount]).ToArray());
        public int HostCount { get; }
        public bool IsTrefoil => HostCount == 3;
        public double Length => _arc is null ? _circumference : _arc.Value.Distance[^1];
        public double MaxSampleStep => _sample.Value.MaxStep;
        public double SampleError => Length * 1.0001 / (2 * SampleCount);

        public bool FitsCoarse(Rect bounds, double radius, IReadOnlyList<Body> obstacles)
        {
            const int count = 32;
            for (var sample = 0; sample < count; sample++)
            {
                var point = _position(sample / (double)count);
                if (!bounds.Contains(point)) return false;
                foreach (var obstacle in obstacles)
                {
                    var clearance = radius + obstacle.Radius;
                    if ((point - obstacle.Center).LengthSquared < clearance * clearance) return false;
                }
            }
            return true;
        }

        public Point PositionAtTurn(double turns)
        {
            if (_arc is null) return _position(turns - Math.Floor(turns));
            var (arc, rate) = _arc.Value;
            var distance = (turns - Math.Floor(turns)) * arc[^1];
            var end = Array.BinarySearch(arc, distance);
            if (end >= 0) return _position(end / (double)ArcTableSize);
            end = ~end;
            var start = end - 1;
            var interval = arc[end] - arc[start];
            var fraction = (distance - arc[start]) / interval;
            // Invert the arc-length table with matching endpoint derivatives.
            // Evaluate the analytic curve at the resulting parameter.
            var square = fraction * fraction;
            var cube = square * fraction;
            var parameter = (start + 3 * square - 2 * cube) / ArcTableSize
                + ((cube - 2 * square + fraction) * rate[start] + (cube - square) * rate[end]) * interval;
            return _position(parameter);
        }
    }
}
