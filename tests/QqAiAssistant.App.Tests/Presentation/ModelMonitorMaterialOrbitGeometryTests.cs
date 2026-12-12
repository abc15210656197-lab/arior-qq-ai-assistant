using System.Windows;
using Orbits = QqAiAssistant.App.Presentation.ModelMonitorMaterialOrbits;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorMaterialOrbitGeometryTests
{
    [Fact]
    public void Skipping_distant_samples_preserves_every_collision_decision()
    {
        var left = new Point(320, 480);
        var right = new Point(740, 480);
        Orbits.Path[] paths =
        [
            new(left, 86), new(right, 92, reverse: true), Orbits.FigureEight(left, right, 104, 1.18)!,
            Orbits.Trefoil(left, 420)
        ];
        foreach (var first in paths)
        foreach (var second in paths)
        foreach (var diameter in new[] { 2.0, 48.0, 72.0 })
        {
            var a = first.Samples;
            var b = second.Samples;
            var gap = diameter + first.SampleError + second.SampleError;
            ulong expected = 0;
            for (var phase = 0; phase < 64; phase++)
            {
                var offset = phase * a.Length / 64;
                var i = 0;
                for (; i < a.Length; i++)
                    if ((a[i] - b[(i + offset) % b.Length]).LengthSquared < gap * gap) break;
                if (i == a.Length) expected |= 1UL << phase;
            }
            Assert.Equal(expected, Orbits.SafePhases(first, second, diameter));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(7)]
    public void A_single_ring_is_evenly_spaced_and_circular_from_its_first_frame(int count)
    {
        Orbits.Body host = new(new Point(500, 300), 47);
        var radius = host.Radius + Orbits.CircleClearance;
        var ring = new Orbits.Path(host.Center, radius);
        var tracks = Assert.IsType<Orbits.Dock[]>(Orbits.DockMaterials(Enumerable.Repeat(ring, count).ToArray(), 62));
        Assert.All(tracks, track =>
        {
            Assert.Equal(1, track.Orbit.HostCount);
            Assert.Same(ring, track.Orbit);
            Assert.Equal(1, WindingCount(track, host.Center));
        });
        foreach (var second in new[] { 0.0, 0.4, 5, 18, 41, 68 })
        {
            var points = tracks.Select(track => track.At(second)).ToArray();
            var chord = 2 * radius * Math.Sin(Math.PI / count);
            for (var slot = 0; slot < count; slot++)
            {
                Assert.InRange((points[slot] - host.Center).Length, radius - 0.001, radius + 0.001);
                Assert.InRange((points[slot] - points[(slot + 1) % count]).Length, chord - 0.001, chord + 0.001);
            }
        }
        AssertSafe(new Rect(40, 100, 920, 510), [host], tracks, 31);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(0, 7)]
    [InlineData(12, 2)]
    public void Two_hosts_fully_fit_opposite_lobes_of_a_tight_figure_eight(double degrees, int count)
    {
        var hub = new Point(560, 358);
        var angle = degrees * Math.PI / 180;
        var axis = new Vector(Math.Cos(angle), Math.Sin(angle));
        Orbits.Body[] hosts = [new(hub - axis * 440, 46), new(hub + axis * 440, 46)];
        var bounds = new Rect(new Point(40, hosts[0].Center.Y - 80), new Point(1080, hosts[1].Center.Y + 80));
        var path = Assert.IsType<Orbits.Path>(Orbits.FigureEight(hosts[0].Center, hosts[1].Center, 78, 1));
        Assert.True(Orbits.FitsDock(path, bounds, 30, hosts));
        var tracks = Assert.IsType<Orbits.Dock[]>(Orbits.DockMaterials(Enumerable.Repeat(path, count).ToArray(), 60));
        Assert.All(tracks, track => AssertFigureEight(track, hosts));
        Assert.Equal(2, CountVisits(tracks[0], hub));
        AssertSafe(bounds, hosts, tracks, 30);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 4)]
    [InlineData(0, 7)]
    [InlineData(90, 2)]
    public void Three_hosts_have_three_smooth_crossings_with_a_full_lobe_around_each_center(double degrees, int count)
    {
        var left = new Point(600, 520);
        var angle = degrees * Math.PI / 180;
        var axis = new Vector(Math.Cos(angle), Math.Sin(angle)) * 420;
        var apex = left + axis / 2 + new Vector(axis.Y, -axis.X) * 0.72;
        Orbits.Body[] hosts = [new(left, 46), new(apex, 46), new(left + axis, 46)];
        var path = Orbits.Trefoil(left, axis);
        var bounds = new Rect(100, 70, 1200, 1100);
        Assert.True(Orbits.FitsDock(path, bounds, 31, hosts));
        var tracks = Assert.IsType<Orbits.Dock[]>(Orbits.DockMaterials(Enumerable.Repeat(path, count).ToArray(), 62));
        Assert.All(hosts, host => AssertHostInsideLobe(tracks[0], host));
        AssertTrefoilCrossings(path);
        AssertContinuousTrefoil(tracks[0], path);
        AssertSafe(bounds, hosts, tracks, 31);
    }

    [Fact]
    public void Mixed_pairs_and_three_host_materials_share_their_exact_guides_for_a_full_cycle()
    {
        Orbits.Body academic = new(new Point(510, 550), 46);
        Orbits.Body memory = new(new Point(720, 247.6), 46);
        Orbits.Body chat = new(new Point(930, 550), 43);
        Orbits.Body[] hosts = [academic, memory, chat];
        var trefoil = Orbits.Trefoil(academic.Center, 420);
        var left = Assert.IsType<Orbits.Path>(Orbits.FigureEight(academic.Center, memory.Center, 92, 1.18));
        var right = Assert.IsType<Orbits.Path>(Orbits.FigureEight(memory.Center, chat.Center, 92, 1.18));
        var tracks = Assert.IsType<Orbits.Dock[]>(Orbits.DockMaterials([trefoil, trefoil, left, right], 48));
        Assert.Same(tracks[0].Orbit, tracks[1].Orbit);
        Assert.NotEqual(tracks[0].Phase, tracks[1].Phase);
        AssertFigureEight(tracks[2], [academic, memory]);
        AssertFigureEight(tracks[3], [memory, chat]);
        Assert.Equal(0, WindingCount(tracks[2], chat.Center));
        Assert.Equal(0, WindingCount(tracks[3], academic.Center));
        Assert.All(hosts, host => AssertHostInsideLobe(tracks[0], host));
        AssertSafe(new Rect(60, 80, 1320, 810), hosts, tracks, 24);
    }

    [Fact]
    public void Insufficient_bounds_or_blocked_paths_request_a_new_layout_instead_of_parking_midway()
    {
        var host = new Orbits.Body(new Point(80, 220), 40);
        var ring = new Orbits.Path(host.Center, 80);
        Assert.False(Orbits.FitsDock(ring, new Rect(138, 190, 30, 60), 20, [host]));
        Assert.False(Orbits.FitsDock(ring, new Rect(0, 0, 400, 400), 20,
            [host, new Orbits.Body(new Point(80, 300), 20)]));
        Assert.Null(Orbits.DockMaterials([ring, ring, ring], 145));
    }


    private static Point[] Cycle(Orbits.Dock track) => Enumerable.Range(0, 2161)
        .Select(sample => track.Orbit.PositionAtTurn(sample / 2160.0)).ToArray();

    private static void AssertFigureEight(Orbits.Dock track, Orbits.Body[] hosts)
    {
        Assert.Equal(2, track.Orbit.HostCount);
        Assert.Equal(-WindingCount(track, hosts[0].Center), WindingCount(track, hosts[1].Center));
        foreach (var host in hosts) AssertHostInsideLobe(track, host);

        var guide = track.Orbit.GuidePoints;
        Assert.True(guide.Count > 100);
        Assert.Equal(guide[0], guide[^1]);
        var orbit = Assert.IsType<Orbits.Path>(track.Orbit);
        for (var i = 0; i < guide.Count - 1; i++)
        {
            Assert.Equal(orbit.PositionAtTurn(i / (double)(guide.Count - 1)), guide[i]);
            var incoming = guide[i] - guide[(i + guide.Count - 2) % (guide.Count - 1)];
            var outgoing = guide[i + 1] - guide[i];
            Assert.InRange((incoming * outgoing) / (incoming.Length * outgoing.Length), 0.98, 1.000001);
        }
    }

    private static void AssertHostInsideLobe(Orbits.Dock track, Orbits.Body host)
    {
        var winding = WindingCount(track, host.Center);
        Assert.Equal(1, Math.Abs(winding));
        for (var i = 0; i < 8; i++)
        {
            var angle = i * Math.Tau / 8;
            var point = host.Center + new Vector(Math.Cos(angle), Math.Sin(angle)) * host.Radius;
            Assert.Equal(winding, WindingCount(track, point));
        }
    }

    private static void AssertTrefoilCrossings(Orbits.Path path)
    {
        const int count = 512;
        var points = Enumerable.Range(0, count + 1).Select(index => path.PositionAtTurn(index / (double)count)).ToArray();
        var crossings = new List<Point>();
        for (var i = 0; i < count; i++)
        {
            for (var j = i + 2; j < count; j++)
            {
                if (i == 0 && j == count - 1) continue;
                var first = points[i + 1] - points[i];
                var second = points[j + 1] - points[j];
                var offset = points[j] - points[i];
                var determinant = Vector.CrossProduct(first, second);
                if (Math.Abs(determinant) < 0.01) continue;
                var t = Vector.CrossProduct(offset, second) / determinant;
                var u = Vector.CrossProduct(offset, first) / determinant;
                if (t < -0.0001 || t > 1.0001 || u < -0.0001 || u > 1.0001) continue;
                var crossing = points[i] + first * t;
                if (crossings.Any(prior => (crossing - prior).Length < 2)) continue;
                crossings.Add(crossing);
                AssertSmooth((i + t) / count);
                AssertSmooth((j + u) / count);
            }
        }
        Assert.Equal(3, crossings.Count);
        Assert.InRange(Math.Abs(Vector.CrossProduct(crossings[1] - crossings[0], crossings[2] - crossings[0])), 800, 36000);

        void AssertSmooth(double turn)
        {
            var point = path.PositionAtTurn(turn);
            var incoming = point - path.PositionAtTurn(turn - 0.0015);
            var outgoing = path.PositionAtTurn(turn + 0.0015) - point;
            Assert.InRange((incoming * outgoing) / (incoming.Length * outgoing.Length), 0.98, 1.000001);
        }
    }

    private static int WindingCount(Orbits.Dock track, Point center)
    {
        var points = Cycle(track);
        var angle = 0.0;
        for (var i = 1; i < points.Length; i++)
        {
            var previous = points[i - 1] - center;
            var current = points[i] - center;
            angle += Math.Atan2(Vector.CrossProduct(previous, current), previous * current);
        }
        return (int)Math.Round(angle / Math.Tau);
    }

    private static void AssertContinuousTrefoil(Orbits.Dock track, Orbits.Path path)
    {
        Assert.True(path.IsTrefoil);
        Assert.Equal(60, Orbits.PeriodSeconds, 7);
        var start = 0.0;
        Assert.InRange((track.At(start + 60) - track.At(start)).Length, 0, 0.000001);
        var count = (int)Math.Ceiling(path.Length);
        var turning = new double[count];
        var directions = Enumerable.Range(0, count)
            .Select(i => path.PositionAtTurn((i + 1.0) / count) - path.PositionAtTurn(i / (double)count)).ToArray();
        var arcStep = path.Length / count;
        for (var i = 0; i < count; i++)
        {
            var first = directions[i];
            var second = directions[(i + 1) % count];
            turning[i] = Math.Atan2(Vector.CrossProduct(first, second), first * second) / arcStep;
            Assert.InRange(first.Length / arcStep, 0.9998, 1.00001);
            Assert.InRange(Math.Abs(turning[i]), 0, 0.032);
        }
        for (var i = 0; i < count; i++)
            Assert.InRange(Math.Abs(turning[i] - turning[(i + 1) % count]) / arcStep, 0, 0.002);

        const double frame = 1.0 / 30;
        for (var time = 2.0; time < 60; time += frame)
        {
            var before = track.At(time) - track.At(time - frame);
            var after = track.At(time + frame) - track.At(time);
            Assert.InRange((before * after) / (before.Length * after.Length), 0.995, 1.000001);
        }
    }

    private static int CountVisits(Orbits.Dock track, Point center)
    {
        var points = Cycle(track).Select(point => (point - center).Length <= 2).ToArray();
        return Enumerable.Range(1, points.Length - 1).Count(index => points[index] && !points[index - 1]);
    }

    private static void AssertSafe(Rect bounds, Orbits.Body[] obstacles, Orbits.Dock[] tracks, double radius)
    {
        Assert.All(tracks, track => Assert.InRange((track.At(60) - track.At(0)).Length, 0, 0.000001));
        // Sample at a different interval from the phase solver, including the initial frame.
        for (var time = 0.0; time <= 63; time += 0.177)
        {
            for (var i = 0; i < tracks.Length; i++)
            {
                var point = tracks[i].At(time);
                Assert.True(bounds.Contains(point));
                Assert.All(obstacles, obstacle =>
                    Assert.True((point - obstacle.Center).Length >= radius + obstacle.Radius));
                for (var j = 0; j < i; j++)
                    Assert.True((point - tracks[j].At(time)).Length >= 2 * radius);
            }
        }
    }
}
