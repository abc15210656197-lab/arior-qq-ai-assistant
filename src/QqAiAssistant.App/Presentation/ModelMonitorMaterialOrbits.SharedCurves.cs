using System.Windows;

namespace QqAiAssistant.App.Presentation;

internal static partial class ModelMonitorMaterialOrbits
{
    private const double BlendAngle = 0.32;
    private const double TangentRadiusScale = 1.016;

    internal static Path? ReadingTrefoilGuide(IReadOnlyList<Body> hosts, Rect bounds) =>
        TrefoilPaths(hosts, 18.0, null).FirstOrDefault(path => bounds.Contains(path.Bounds));

    private static IEnumerable<Path> DoublePaths(IReadOnlyList<Body> hosts, double radius,
        IReadOnlyList<Body>[]? satellites)
    {
        var baseline = hosts[1].Center - hosts[0].Center;
        var width = baseline.Length;
        if (width < 1) yield break;
        var frame = new OrbitFrame(hosts[0].Center, baseline / width);
        foreach (var (stretch, gap, widthFraction) in new[]
        {
            (1.38, 13.0, 0.245), (1.25, 10.0, 0.235), (1.12, 8.0, 0.220),
            (1.52, 6.0, 0.225), (1.38, 5.0, 0.195), (1.25, 4.0, 0.185),
            (1.12, 3.0, 0.170), (1.00, 2.5, 0.160),
            (1.36, 7.0, 0.0), (1.20, 5.0, 0.0), (1.08, 3.5, 0.0), (1.00, 2.5, 0.0),
            (1.00, 8.0, 0.0), (1.00, 16.0, 0.0), (1.12, 23.0, 0.0)
        })
        {
            var projection = frame with { Stretch = stretch };
            Body[] lobes =
            [
                GetLobe(hosts, 0, radius, satellites, projection, gap, width * widthFraction),
                GetLobe(hosts, 1, radius, satellites, projection, gap, width * widthFraction)
            ];
            if (CreateSharedOrbit(projection, lobes, [1, -1]) is { } path) yield return path;
        }
    }

    private static IEnumerable<Path> TrefoilPaths(IReadOnlyList<Body> hosts, double radius,
        IReadOnlyList<Body>[]? satellites)
    {
        // Use the most balanced apex first. The baseline still follows the hosts
        // when the monitor is resized or the triangle is turned sideways.
        var axes = Enumerable.Range(0, hosts.Count).Select(apex =>
        {
            var ends = Enumerable.Range(0, hosts.Count).Where(index => index != apex).ToArray();
            var balance = Math.Abs((hosts[ends[0]].Center - hosts[apex].Center).Length -
                (hosts[ends[1]].Center - hosts[apex].Center).Length);
            return (Apex: apex, Left: ends[0], Right: ends[1], Balance: balance);
        }).OrderBy(axis => axis.Balance);

        foreach (var (apex, first, second, _) in axes)
        {
            var left = first;
            var right = second;
            var baseline = hosts[right].Center - hosts[left].Center;
            var width = baseline.Length;
            if (width < 1) continue;
            var signedRise = Vector.CrossProduct(baseline, hosts[apex].Center - hosts[left].Center) / width;
            if (Math.Abs(signedRise) < 1) continue;
            if (signedRise > 0)
            {
                (left, right) = (right, left);
                baseline = -baseline;
            }

            var frame = new OrbitFrame(hosts[left].Center, baseline / width);
            foreach (var (stretch, gap, allowance) in new[]
            {
                (1.30, 11.0, 28.0), (1.42, 8.0, 23.0), (1.50, 6.0, 20.0),
                (1.58, 4.0, 18.0), (1.65, 3.0, 15.0), (1.72, 3.0, 15.0),
                (1.30, 4.0, 15.0), (1.42, 3.0, 14.0), (1.25, 3.0, 10.0),
                (1.14, 8.0, 20.0), (1.22, 5.0, 34.0), (1.48, 4.0, 40.0)
            })
            {
                var projection = frame with { Stretch = stretch };
                var baseLength = width / stretch;
                var tip = projection.ToLocal(hosts[apex].Center);
                var perimeter = baseLength + ((Vector)tip).Length + (tip - new Point(baseLength, 0)).Length;
                var inradius = baseLength * Math.Abs(signedRise) / perimeter;
                // When the inward tangents reach past the triangle's incenter,
                // the shallow bridge sits above the crossing of the two diagonals.
                var minimumRadius = inradius + allowance;
                Body[] lobes =
                [
                    GetLobe(hosts, apex, radius, satellites, projection, gap, minimumRadius),
                    GetLobe(hosts, left, radius, satellites, projection, gap, minimumRadius),
                    GetLobe(hosts, right, radius, satellites, projection, gap, minimumRadius)
                ];
                if (CreateSharedOrbit(projection, lobes, [1, 1, 1]) is { } path) yield return path;
            }
        }
    }

    private static Body GetLobe(IReadOnlyList<Body> hosts, int index, double radius, IReadOnlyList<Body>[]? satellites,
        OrbitFrame frame, double gap, double minimumRadius)
    {
        var host = hosts[index];
        var center = frame.ToLocal(host.Center);
        if (satellites is null || satellites[index].Count == 0)
            return new Body(center, Math.Max(minimumRadius, host.Radius + radius + gap));

        // Give the outer cap room on the side where the host's own satellites
        // sit. Center the lobe on their combined envelope to keep its inward
        // flank and crossover clear even when the satellites sit off-axis.
        var disks = satellites[index].Select(satellite => new Body(frame.ToLocal(satellite.Center), satellite.Radius))
            .Append(new Body(center, host.Radius)).ToArray();
        var left = disks.Min(disk => disk.Center.X - disk.Radius);
        var right = disks.Max(disk => disk.Center.X + disk.Radius);
        var top = disks.Min(disk => disk.Center.Y - disk.Radius);
        var bottom = disks.Max(disk => disk.Center.Y + disk.Radius);
        center = new Point((left + right) / 2, (top + bottom) / 2);
        var occupied = disks.Max(disk => (disk.Center - center).Length + disk.Radius);
        return new Body(center, Math.Max(minimumRadius, occupied + radius + gap));
    }

    private static Path? CreateSharedOrbit(OrbitFrame frame, Body[] lobes, int[] directions)
    {
        var links = new OrbitLink[lobes.Length];
        for (var i = 0; i < lobes.Length; i++)
        {
            var next = (i + 1) % lobes.Length;
            if (!TryInwardTangent(lobes[i], directions[i], lobes[next], directions[next], out links[i])) return null;
        }

        if (!TryLinkCrossing(links[0], links[1], out var firstCrossing)) return null;
        if (lobes.Length == 3)
        {
            if (!TryLinkCrossing(links[1], links[2], out var secondCrossing) ||
                !TryLinkCrossing(links[2], links[0], out var diagonalCrossing)) return null;
            var bridgeWidth = (secondCrossing - firstCrossing).Length;
            var crossingHeight = Cross(links[1].Direction, diagonalCrossing - firstCrossing);
            // Leave a visible triangular opening between the three crossings.
            if (crossingHeight < 16 || bridgeWidth * frame.Stretch * crossingHeight < 800) return null;
        }

        var segments = new List<Curve>(4 * lobes.Length);
        for (var i = 0; i < lobes.Length; i++)
        {
            var previous = (i + links.Length - 1) % links.Length;
            var incoming = links[previous];
            var outgoing = links[i];
            var lobe = lobes[i];
            var orientation = directions[i];
            var entryRadial = incoming.End - lobe.Center;
            var exitRadial = outgoing.Start - lobe.Center;
            var entry = Math.Atan2(entryRadial.Y, entryRadial.X);
            var exit = Math.Atan2(exitRadial.Y, exitRadial.X);
            var sweep = (orientation * (exit - entry) + Math.Tau) % Math.Tau;
            if (sweep <= Math.PI) return null;

            var startAngle = entry + orientation * incoming.EndTrim / lobe.Radius;
            var endAngle = exit - orientation * outgoing.StartTrim / lobe.Radius;
            var start = lobe.Center + Polar(lobe.Radius, startAngle);
            var end = lobe.Center + Polar(lobe.Radius, endAngle);
            var startTangent = Polar(1, startAngle + orientation * Math.PI / 2);
            var endTangent = Polar(1, endAngle + orientation * Math.PI / 2);
            var startLength = 2 * incoming.EndTrim;
            var endLength = 2 * outgoing.StartTrim;
            segments.Add(SmoothJoin(incoming.StraightEnd, start,
                incoming.Direction * startLength, startTangent * startLength,
                default, -Polar(startLength * startLength / lobe.Radius, startAngle), startLength));

            var arc = orientation * (sweep - (incoming.EndTrim + outgoing.StartTrim) / lobe.Radius);
            segments.Add(new Curve(lobe.Radius * Math.Abs(arc),
                t => lobe.Center + Polar(lobe.Radius, startAngle + arc * t),
                t => Polar(lobe.Radius * arc, startAngle + arc * t + Math.PI / 2)));

            segments.Add(SmoothJoin(end, outgoing.StraightStart,
                endTangent * endLength, outgoing.Direction * endLength,
                -Polar(endLength * endLength / lobe.Radius, endAngle), default, endLength));
            var run = outgoing.StraightEnd - outgoing.StraightStart;
            segments.Add(new Curve(run.Length, t => outgoing.StraightStart + t * run, _ => run));
        }

        var length = segments.Sum(segment => segment.Length);
        var ends = new double[segments.Count + 1];
        for (var i = 0; i < segments.Count; i++) ends[i + 1] = ends[i] + segments[i].Length / length;
        ends[^1] = 1;
        return new Path(Position, Velocity, lobes.Length) { EntryLimit = lobes.Length == 2 ? 128 : 96 };

        Point Position(double turn)
        {
            var (segment, parameter, _) = SegmentAt(turn);
            return frame.FromLocal(segments[segment].Position(parameter));
        }

        Vector Velocity(double turn)
        {
            var (segment, parameter, span) = SegmentAt(turn);
            return frame.FromLocal(segments[segment].Velocity(parameter)) / span;
        }

        (int Segment, double Parameter, double Span) SegmentAt(double turn)
        {
            var index = Array.BinarySearch(ends, turn);
            index = index >= 0 ? Math.Min(index, segments.Count - 1) : ~index - 1;
            var span = ends[index + 1] - ends[index];
            return (index, (turn - ends[index]) / span, span);
        }
    }

    private static bool TryInwardTangent(Body from, int fromSign, Body to, int toSign, out OrbitLink link)
    {
        var between = to.Center - from.Center;
        var length = between.Length;
        // A slightly larger construction circle lets each smooth join bend in
        // the same direction as its cap from the instant it leaves the straight.
        var fromRadius = fromSign * from.Radius * TangentRadiusScale;
        var toRadius = toSign * to.Radius * TangentRadiusScale;
        link = default;
        if (length <= Math.Abs(fromRadius - toRadius) + 1) return false;

        var axis = between / length;
        var projection = (fromRadius - toRadius) / length;
        var normal = axis * projection - Perpendicular(axis) * Math.Sqrt(1 - projection * projection);
        var start = from.Center + normal * fromRadius;
        var end = to.Center + normal * toRadius;
        var startTrim = from.Radius * BlendAngle;
        var endTrim = to.Radius * BlendAngle;
        if (startTrim + endTrim > (end - start).Length * 0.65) return false;
        link = new OrbitLink(start, end, Perpendicular(normal), startTrim, endTrim);
        return true;
    }

    private static bool TryLinkCrossing(OrbitLink first, OrbitLink second, out Point crossing)
    {
        var determinant = Cross(first.Direction, second.Direction);
        crossing = default;
        if (Math.Abs(determinant) < 0.001) return false;
        var offset = second.StraightStart - first.StraightStart;
        var firstDistance = Cross(offset, second.Direction) / determinant;
        var secondDistance = Cross(offset, first.Direction) / determinant;
        if (firstDistance <= 0 || firstDistance >= (first.StraightEnd - first.StraightStart).Length ||
            secondDistance <= 0 || secondDistance >= (second.StraightEnd - second.StraightStart).Length) return false;
        crossing = first.StraightStart + first.Direction * firstDistance;
        return true;
    }

    private readonly record struct OrbitFrame(Point Origin, Vector Axis, double Stretch = 1)
    {
        public Point ToLocal(Point point)
        {
            var offset = point - Origin;
            return new Point(offset * Axis / Stretch, offset * Perpendicular(Axis));
        }

        public Point FromLocal(Point point) => Origin + FromLocal((Vector)point);
        public Vector FromLocal(Vector vector) => Axis * (vector.X * Stretch) + Perpendicular(Axis) * vector.Y;
    }

    private readonly record struct OrbitLink(Point Start, Point End, Vector Direction, double StartTrim, double EndTrim)
    {
        public Point StraightStart => Start + Direction * StartTrim;
        public Point StraightEnd => End - Direction * EndTrim;
    }

    private readonly record struct Curve(double Length, Func<double, Point> Position, Func<double, Vector> Velocity);

    // Match position, tangent and normal acceleration on both sides of each
    // transition. The straight runs and the circular caps then meet at C2 joins.
    private static Curve SmoothJoin(Point start, Point end, Vector vStart, Vector vEnd,
        Vector aStart, Vector aEnd, double length)
    {
        var delta = end - start;
        var c3 = 10 * delta - 6 * vStart - 4 * vEnd - 1.5 * aStart + 0.5 * aEnd;
        var c4 = -15 * delta + 8 * vStart + 7 * vEnd + 1.5 * aStart - aEnd;
        var c5 = 6 * delta - 3 * (vStart + vEnd) + (aEnd - aStart) / 2;
        return new Curve(length,
            t => start + t * (vStart + t * (aStart / 2 + t * (c3 + t * (c4 + t * c5)))),
            t => vStart + t * (aStart + t * (3 * c3 + t * (4 * c4 + t * (5 * c5)))));
    }

    private static Vector Perpendicular(Vector vector) => new(-vector.Y, vector.X);
    private static Vector Polar(double radius, double angle) => new(radius * Math.Cos(angle), radius * Math.Sin(angle));
    private static double Cross(Vector first, Vector second) => Vector.CrossProduct(first, second);
}
