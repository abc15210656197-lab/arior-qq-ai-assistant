using System.Windows;
using Bits = System.Numerics.BitOperations;

namespace QqAiAssistant.App.Presentation;

internal static partial class ModelMonitorMaterialOrbits
{
    // Place directly on an arc-length parametrized guide. There is no off-guide
    // entry animation: static, paused and first-frame positions use this same clock.
    internal readonly record struct Dock(Path Orbit, double Phase)
    {
        public Point At(double seconds) => Orbit.PositionAtTurn(seconds / PeriodSeconds + Phase);
    }

    // Construct the same smooth three-lobe guide at any scale, including below
    // the minimum opening used when searching for curves in arbitrary triangles.
    internal static Path Trefoil(Point left, double span) => Trefoil(left, new Vector(span, 0));

    internal static Path Trefoil(Point left, Vector baselineVector)
    {
        const double baseline = 400;
        const double stretch = 1.3;
        const double radius = baseline * 0.264;
        var frame = new OrbitFrame(left, baselineVector / baseline, stretch);
        return CreateSharedOrbit(frame,
        [
            new(new Point(baseline / (2 * stretch), -baseline * 0.72), radius),
            new(new Point(0, 0), radius),
            new(new Point(baseline / stretch, 0), radius)
        ], [1, 1, 1])!;
    }

    internal static Path? FigureEight(Point first, Point second, double radius, double stretch)
    {
        var axis = second - first;
        var length = axis.Length;
        if (length < 1) return null;
        return CreateSharedOrbit(new OrbitFrame(first, axis / length, stretch),
            [new(new Point(), radius), new(new Point(length / stretch, 0), radius)], [1, -1]);
    }

    internal static bool FitsDock(Path path, Rect bounds, double radius, IReadOnlyList<Body> obstacles)
    {
        if (!path.FitsCoarse(bounds, radius, obstacles)) return false;
        bounds.Inflate(-path.SampleError, -path.SampleError);
        return bounds.Contains(path.Bounds) && obstacles.All(body =>
            ClearsCircle(path, body.Center, radius + body.Radius + path.SampleError));
    }

    private const int Slots = 64;

    // One guide, one clock. A bit in the mask means that a relative phase
    // clears the other ball during the whole minute, including all crossings.
    internal static Dock[]? DockMaterials(Path path, int count, double diameter)
    {
        if (count == 0) return [];
        if (count == 1) return [new Dock(path, 0.75)];
        if (path.HostCount == 1)
        {
            if (path.Bounds.Width * Math.Sin(Math.PI / count) < diameter) return null;
            return Enumerable.Range(0, count).Select(i => new Dock(path, 0.75 + i / (double)count)).ToArray();
        }

        var safe = SafePhases(path, path, diameter);
        var slots = SpreadPhases(count, safe);
        if (slots is null) return null;
        var start = BestStart(path, slots);
        return slots.Select(slot => new Dock(path, (slot + start) % Slots / (double)Slots)).ToArray();
    }

    // The first collision-free assignment can leave an entire lobe empty.
    // Minimize the variance of the gaps (their sum is always one turn).
    // Cyclic symmetry lets us put the longest gap first and start at slot 0.
    private static int[]? SpreadPhases(int count, ulong safe)
    {
        if (Bits.PopCount(safe) < count - 1) return null;
        var current = new int[count];
        int[]? best = null;
        var bestCost = int.MaxValue;
        for (var longest = (Slots + count - 1) / count; longest < Slots; longest++)
        {
            if ((safe & (1UL << longest)) == 0) continue;
            current[1] = longest;
            Search(2, safe & Bits.RotateLeft(safe, longest), longest * longest);
        }
        return best;

        void Search(int index, ulong available, int cost)
        {
            var last = current[index - 1];
            var remaining = Slots - last;
            var gaps = count - index + 1;
            // Equal gaps give a lower bound, even before accounting for crossings.
            if (cost + remaining * remaining / gaps >= bestCost) return;
            if (index == count)
            {
                bestCost = cost + remaining * remaining;
                best ??= new int[count];
                current.CopyTo(best, 0);
                return;
            }

            var earliest = Math.Max(last + 1, Slots - (gaps - 1) * current[1]);
            if (earliest >= Slots) return;
            var options = available & (ulong.MaxValue << earliest);
            while (options != 0)
            {
                var slot = Bits.TrailingZeroCount(options);
                var gap = slot - last;
                if (gap > current[1]) break;
                current[index] = slot;
                options &= options - 1;
                Search(index + 1, options & Bits.RotateLeft(safe, slot), cost + gap * gap);
            }
        }
    }

    // Prefer equal occupancy of the two lobes at rest. Within that constraint,
    // maximize the area covered in both axes to avoid a row on a connector.
    private static int BestStart(Path path, int[] slots)
    {
        var best = 0;
        var smallestImbalance = int.MaxValue;
        var bestScore = -1.0;
        var bounds = path.Bounds;
        var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var points = path.Samples;
        for (var phase = 0; phase < Slots; phase++)
        {
            double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
            var balance = 0;
            foreach (var slot in slots)
            {
                var v = points[(slot + phase) % Slots * (SampleCount / Slots)] - center;
                if (path.HostCount == 2) balance += Math.Sign(v.X);
                x += v.X;
                y += v.Y;
                xx += v.X * v.X;
                yy += v.Y * v.Y;
                xy += v.X * v.Y;
            }
            var imbalance = Math.Abs(balance);
            xx -= x * x / slots.Length;
            yy -= y * y / slots.Length;
            xy -= x * y / slots.Length;
            var score = slots.Length == 2 ? xx + yy : xx * yy - xy * xy;
            if (imbalance > smallestImbalance || imbalance == smallestImbalance && score <= bestScore) continue;
            smallestImbalance = imbalance;
            bestScore = score;
            best = phase;
        }
        return best;
    }

    internal static Dock[] WidestDocks(Path path, int count)
    {
        var docks = new Dock[count];
        var points = path.Samples;
        for (var i = 0; i < count; i++)
        {
            var best = -1.0;
            for (var slot = 0; slot < Slots; slot++)
            {
                var nearest = double.PositiveInfinity;
                for (var j = 0; j < i && nearest > best; j++)
                {
                    var offset = (slot - (int)(docks[j].Phase * Slots) + Slots) % Slots * (SampleCount / Slots);
                    for (var sample = 0; sample < SampleCount && nearest > best; sample++)
                        nearest = Math.Min(nearest, (points[sample] - points[(sample + offset) % SampleCount]).LengthSquared);
                }
                if (nearest <= best) continue;
                best = nearest;
                docks[i] = new Dock(path, slot / (double)Slots);
            }
        }
        return docks;
    }

    internal static ulong SafePhases(Path first, Path second, double diameter)
    {
        var a = first.Samples;
        var b = second.Samples;
        var gap = diameter + first.SampleError + second.SampleError;
        var bounds = first.Bounds;
        bounds.Inflate(gap, gap);
        if (!bounds.IntersectsWith(second.Bounds)) return ulong.MaxValue;
        var squared = gap * gap;
        // By the triangle inequality, separation can decrease by at most
        // this much per sample, including across the end of either loop.
        var maxApproach = first.MaxSampleStep + second.MaxSampleStep;
        ulong mask = 0;
        for (var slot = 0; slot < Slots; slot++)
        {
            var offset = slot * (SampleCount / Slots);
            var i = 0;
            while (i < SampleCount)
            {
                var other = b[(i + offset) % SampleCount];
                var dx = a[i].X - other.X;
                var dy = a[i].Y - other.Y;
                var distanceSquared = dx * dx + dy * dy;
                if (distanceSquared < squared) break;
                // Only skip points that cannot possibly reach the collision radius.
                var safeSteps = maxApproach > 0 ? (Math.Sqrt(distanceSquared) - gap) / maxApproach : SampleCount;
                i += (int)Math.Clamp(safeSteps, 1, SampleCount);
            }
            if (i >= SampleCount) mask |= 1UL << slot;
        }
        return mask;
    }
}
