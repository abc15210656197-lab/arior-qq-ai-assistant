using System.Windows;

namespace QqAiAssistant.App.Presentation;

internal static partial class ModelMonitorMaterialOrbits
{
    private const double BlendAngle = 0.32;
    private const double TangentRadiusScale = 1.016;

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
        return new Path(Position, Velocity, lobes.Length);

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
