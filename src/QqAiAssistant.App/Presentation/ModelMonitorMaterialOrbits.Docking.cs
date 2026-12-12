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

    // All guides run at exactly one turn per minute. Two travelers therefore
    // need checking only for their relative phase, including at self-crossings.
    // A 64-bit set represents the possible phases for one remaining traveler.
    internal static Dock[]? DockMaterials(Path[] paths, double diameter)
    {
        var count = paths.Length;
        if (count == 0) return [];
        if (paths[0].HostCount == 1 && paths.All(path => path == paths[0]))
        {
            // A lone circle has no crossing, so space it exactly even for counts
            // that don't divide the phase grid, such as six or seven.
            if (count > 1 && paths[0].Bounds.Width * Math.Sin(Math.PI / count) < diameter) return null;
            return paths.Select((path, i) => new Dock(path, 0.75 + i / (double)count)).ToArray();
        }
        var masks = new Dictionary<(Path, Path), ulong>();
        var allowed = new ulong[count, count];
        var chosen = new int[count];
        var desired = new int[count];
        for (var i = 0; i < count; i++)
        {
            var groupSize = paths.Count(path => path == paths[i]);
            var rank = paths.Take(i).Count(path => path == paths[i]);
            desired[i] = (int)Math.Round(Slots * rank / (double)groupSize);
            for (var j = 0; j < i; j++)
            {
                var pair = (paths[j], paths[i]);
                if (!masks.TryGetValue(pair, out var mask))
                    masks[pair] = mask = SafePhases(pair.Item1, pair.Item2, diameter);
                if (mask == 0) return null;
                allowed[j, i] = mask;
            }
        }

        // The first phase defines the common time origin. Try even spacing
        // first, then nearby alternatives, retaining a bounded search on resize.
        var attempts = 4096;
        if (!Place(1)) return null;
        var start = BestStart();
        return paths.Select((path, index) => new Dock(path, (chosen[index] + start) % Slots / (double)Slots)).ToArray();

        bool Place(int index)
        {
            if (index == count) return true;
            ulong options = ulong.MaxValue;
            for (var j = 0; j < index; j++)
                options &= Bits.RotateLeft(allowed[j, index], chosen[j]);
            while (options != 0 && --attempts >= 0)
            {
                var rotated = Bits.RotateRight(options, desired[index]);
                var forward = Bits.TrailingZeroCount(rotated);
                var backward = Bits.LeadingZeroCount(rotated) + 1;
                var slot = (desired[index] + (forward <= backward ? forward : Slots - backward)) % Slots;
                options &= ~(1UL << slot);
                chosen[index] = slot;
                if (Place(index + 1)) return true;
            }
            return false;
        }

        // Prefer an opening frame distributed across the lobes over one
        // concentrated along the straight connectors between two crossings.
        int BestStart()
        {
            var groups = Enumerable.Range(0, count).GroupBy(i => paths[i])
                .Where(group => group.Key.HostCount >= 2 && group.Count() >= 2).ToArray();
            if (groups.Length == 0) return Slots * 3 / 4;
            var best = 0;
            var bestScore = -1.0;
            for (var phase = 0; phase < Slots; phase++)
            {
                var score = 0.0;
                foreach (var group in groups)
                {
                    // A bounding box rewards a diagonal queue. Measure the
                    // area spanned by the travelers in both axes instead.
                    var points = group.Key.Samples;
                    var origin = points[(chosen[group.First()] + phase) % Slots * (SampleCount / Slots)];
                    double xx = 0, yy = 0, xy = 0;
                    foreach (var i in group)
                    {
                        var v = points[(chosen[i] + phase) % Slots * (SampleCount / Slots)] - origin;
                        xx += v.X * v.X;
                        yy += v.Y * v.Y;
                        xy += v.X * v.Y;
                    }
                    var bounds = group.Key.Bounds;
                    score += group.Count() == 2
                        ? (xx + yy) / (bounds.Width * bounds.Width + bounds.Height * bounds.Height)
                        : Math.Sqrt(Math.Max(0, xx * yy - xy * xy)) / (bounds.Width * bounds.Height);
                }
                if (score <= bestScore) continue;
                bestScore = score;
                best = phase;
            }
            return best;
        }
    }

    internal static Dock[] WidestDocks(Path[] paths)
    {
        var docks = new Dock[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var best = -1.0;
            for (var slot = 0; slot < Slots; slot++)
            {
                var nearest = double.PositiveInfinity;
                for (var j = 0; j < i && nearest > best; j++)
                {
                    var offset = (slot - (int)(docks[j].Phase * Slots) + Slots) % Slots * (SampleCount / Slots);
                    var a = paths[j].Samples;
                    var b = paths[i].Samples;
                    for (var sample = 0; sample < SampleCount && nearest > best; sample++)
                        nearest = Math.Min(nearest, (a[sample] - b[(sample + offset) % SampleCount]).LengthSquared);
                }
                if (nearest <= best) continue;
                best = nearest;
                docks[i] = new Dock(paths[i], slot / (double)Slots);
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
