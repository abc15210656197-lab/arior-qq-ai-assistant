using System.Windows;
using Orbits = QqAiAssistant.App.Presentation.ModelMonitorMaterialOrbits;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorMaterialOrbitGeometryTests
{
    private static readonly Rect WideBounds = new(40, 100, 920, 510);

    [Fact]
    public void Six_materials_stay_evenly_spaced_on_one_parent_ring_from_start_to_full_lap()
    {
        Orbits.Body host = new(new Point(500, 300), 47);
        var radius = host.Radius + Orbits.CircleClearance;
        var materials = Enumerable.Range(0, 6).Select(slot =>
            new Orbits.Material(Orbits.CircleSlot(host.Center, radius, slot, 6),
                slot == 5 ? 31 : 29, [host], WideBounds)).ToArray();

        var tracks = Orbits.Plan(materials, [host]);

        Assert.All(tracks, track =>
        {
            Assert.Equal(1, track.HostCount);
            Assert.Same(tracks[0].Orbit, track.Orbit);
            Assert.Equal(60, track.PeriodSeconds / track.Revolutions, 7);
            Assert.InRange((track.PositionAt(4) - track.PositionAt(64)).Length, 0, 0.00001);
        });
        foreach (var second in new[] { 0.0, 0.4, 5, 18, 41, 68 })
        {
            var positions = tracks.Select(track => track.PositionAt(second)).ToArray();
            for (var slot = 0; slot < positions.Length; slot++)
            {
                Assert.InRange((positions[slot] - host.Center).Length, radius - 0.001, radius + 0.001);
                Assert.InRange((positions[slot] - positions[(slot + 1) % positions.Length]).Length,
                    radius - 0.2, radius + 0.2);
            }
        }
    }

    [Fact]
    public void Materials_with_one_host_orbit_the_host_at_separate_phases()
    {
        Orbits.Body host = new(new Point(500, 300), 47);
        Orbits.Body unrelated = new(new Point(170, 285), 45);
        Orbits.Material[] materials =
        [
            new(new Point(500, 388), 30, [host], WideBounds),
            new(new Point(500, 212), 30, [host], WideBounds),
            new(new Point(800, 440), 30, [], WideBounds)
        ];
        Orbits.Body[] obstacles = [host, unrelated];

        var tracks = Orbits.Plan(materials, obstacles);

        Assert.All(tracks, track => Assert.True(track.IsMoving));
        Assert.All(tracks.Take(2), track =>
        {
            Assert.Equal(1, WindingCount(track, host.Center));
            foreach (var position in Cycle(track))
                Assert.InRange((position - host.Center).Length, 78, 102);
        });
        Assert.All(Cycle(tracks[2]), position => Assert.InRange((position - materials[2].Rest).Length, 0, 18));
        Assert.Equal(0, WindingCount(tracks[2], host.Center));
        AssertSafe(materials, obstacles, tracks);
    }

    [Fact]
    public void Two_hosts_produce_two_joined_lobes_on_their_link()
    {
        Orbits.Body[] hosts = [new(new Point(310, 300), 44), new(new Point(690, 300), 44)];
        Orbits.Material[] materials = [new(new Point(500, 338), 30, hosts, WideBounds)];

        var tracks = Orbits.Plan(materials, hosts);

        AssertFigureEight(tracks[0], hosts);
        Assert.Equal(2, CountVisits(tracks[0], new Point(500, 300)));
        AssertSafe(materials, hosts, tracks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public void Two_shared_materials_can_circle_edge_hosts_in_a_tight_rotated_band(double degrees)
    {
        var hub = new Point(560, 358);
        var angle = degrees * Math.PI / 180;
        var axis = new Vector(Math.Cos(angle), Math.Sin(angle));
        var normal = new Vector(-axis.Y, axis.X);
        Orbits.Body[] hosts = [new(hub - axis * 440, 46), new(hub + axis * 440, 46)];
        var bounds = new Rect(new Point(40, hosts[0].Center.Y - 80), new Point(1080, hosts[1].Center.Y + 80));
        Orbits.Material[] materials =
        [
            new(hub - axis * 77 + normal * 43, 30, hosts, bounds),
            new(hub + axis * 77 - normal * 43, 30, [hosts[1], hosts[0]], bounds)
        ];

        var tracks = Orbits.Plan(materials, hosts);

        Assert.All(tracks, track => AssertFigureEight(track, hosts));
        AssertSafe(materials, hosts, tracks);
    }

    [Fact]
    public void Edge_host_figure_eight_clears_materials_parked_across_its_lobes()
    {
        Orbits.Body[] hosts = [new(new Point(145, 300), 43), new(new Point(1055, 300), 43)];
        Orbits.Body[] obstacles = [.. hosts, new(new Point(350, 540), 46), new(new Point(850, 540), 46)];
        var bounds = new Rect(31, 114, 1138, 515);
        Orbits.Material[] materials =
        [
            new(new Point(600, 308), 30, hosts, bounds),
            new(new Point(145, 413), 29, [], bounds),
            new(new Point(1055, 187), 29, [], bounds),
            new(new Point(480, 515), 30, [], bounds),
            new(new Point(720, 515), 30, [], bounds),
            new(new Point(1080, 525), 30, [], bounds)
        ];

        var tracks = Orbits.Plan(materials, obstacles);

        AssertFigureEight(tracks[0], hosts);
        Assert.True(tracks[1].IsMoving);
        Assert.True(tracks[2].IsMoving);
        AssertSafe(materials, obstacles, tracks);
    }

    [Fact]
    public void Three_hosts_have_three_distinct_smooth_crossings_and_each_lobe_wraps_a_host()
    {
        Orbits.Body[] hosts =
        [
            new(new Point(260, 498), 44),
            new(new Point(500, 233), 44),
            new(new Point(740, 498), 44)
        ];
        Orbits.Material[] materials = [new(new Point(500, 418), 30, hosts, WideBounds)];

        var tracks = Orbits.Plan(materials, hosts);

        Assert.True(tracks[0].IsMoving);
        Assert.All(hosts, host => Assert.Equal(1, Math.Abs(WindingCount(tracks[0], host.Center))));
        var path = Assert.IsType<Orbits.Path>(tracks[0].Orbit);
        AssertTrefoilCrossings(path);
        AssertContinuousTrefoil(tracks[0], path);
        AssertSafe(materials, hosts, tracks);
    }

    [Fact]
    public void Trefoil_wraps_three_hosts_when_the_triangle_is_turned_sideways()
    {
        Orbits.Body[] hosts =
        [
            new(Turn(new Point(260, 498)), 44),
            new(Turn(new Point(500, 233)), 44),
            new(Turn(new Point(740, 498)), 44)
        ];
        Orbits.Material[] materials = [new(Turn(new Point(500, 418)), 30, hosts, new Rect(150, 20, 670, 760))];

        var tracks = Orbits.Plan(materials, hosts);

        Assert.Equal(3, tracks[0].HostCount);
        foreach (var host in hosts) AssertHostInsideLobe(tracks[0], host);
        var path = Assert.IsType<Orbits.Path>(tracks[0].Orbit);
        AssertTrefoilCrossings(path);
        AssertContinuousTrefoil(tracks[0], path);
        AssertSafe(materials, hosts, tracks);

        static Point Turn(Point point) => new(900 - point.Y, point.X - 100);
    }

    [Fact]
    public void Three_host_orbit_coordinates_with_materials_initially_parked_on_its_path()
    {
        Orbits.Body left = new(new Point(510, 540.2), 43);
        Orbits.Body middle = new(new Point(720, 237.8), 43);
        Orbits.Body right = new(new Point(930, 540.2), 43);
        Orbits.Body[] hosts = [left, middle, right];
        Orbits.Body[] obstacles =
        [
            .. hosts,
            new(new Point(259.2, 728), 48),
            new(new Point(1180.8, 728), 48)
        ];
        Orbits.Material[] materials =
        [
            Material(720, 447.4, 31, hosts),
            Material(172.8, 606.8, 30, []),
            Material(433.6, 713.1, 30, []),
            Material(615, 397, 30, [left, middle]),
            Material(998, 590, 29, [right]),
            Material(1267.2, 295.2, 30, []),
            Material(1267.2, 459.2, 30, [])
        ];

        var tracks = Orbits.Plan(materials, obstacles);

        Assert.All(hosts, host => Assert.Equal(1, Math.Abs(WindingCount(tracks[0], host.Center))));
        AssertContinuousTrefoil(tracks[0], Assert.IsType<Orbits.Path>(tracks[0].Orbit));
        AssertSafe(materials, obstacles, tracks);

        static Orbits.Material Material(double x, double y, double radius, Orbits.Body[] orbitHosts) =>
            new(new Point(x, y), radius, orbitHosts,
                new Rect(new Point(radius + 1, 83 + radius), new Point(1439 - radius, 819 - radius)));
    }

    [Fact]
    public void Mixed_pairs_and_three_host_materials_share_their_exact_guides_for_a_full_cycle()
    {
        Orbits.Body academic = new(new Point(510, 501), 46);
        Orbits.Body memory = new(new Point(720, 278.4), 46);
        Orbits.Body chat = new(new Point(930, 501), 43);
        Orbits.Body[] hosts = [academic, memory, chat];
        Orbits.Material[] materials =
        [
            Material(565.54, 351.04, 31, [academic, memory]),
            Material(477.78, 580.74, 30, [academic]),
            Material(687, 431.8, 30, hosts),
            Material(753, 431.8, 30, [chat, memory, academic]),
            Material(432.06, 464.66, 29, [academic]),
            Material(873.01, 352.41, 30, [memory, chat]),
            Material(987.13, 561.21, 30, [chat])
        ];

        var tracks = Orbits.Plan(materials, hosts);

        AssertFigureEight(tracks[0], [academic, memory]);
        AssertFigureEight(tracks[5], [memory, chat]);
        Assert.Equal(0, WindingCount(tracks[0], chat.Center));
        Assert.Equal(0, WindingCount(tracks[5], academic.Center));
        Assert.NotSame(tracks[0].Orbit, tracks[5].Orbit);
        Assert.Equal(3, tracks[2].HostCount);
        Assert.Same(tracks[2].Orbit, tracks[3].Orbit);
        Assert.NotEqual(tracks[2].StartSample, tracks[3].StartSample);
        Assert.All(hosts, host => AssertHostInsideLobe(tracks[2], host));
        foreach (var index in new[] { 0, 2, 3, 5 })
            Assert.Equal(60, tracks[index].PeriodSeconds / tracks[index].Revolutions, 7);
        AssertSafe(materials, hosts, tracks);

        static Orbits.Material Material(double x, double y, double radius, Orbits.Body[] orbitHosts) =>
            new(new Point(x, y), radius, orbitHosts,
                new Rect(new Point(radius + 1, 83 + radius), new Point(1439 - radius, 959 - radius)));
    }

    [Fact]
    public void Limited_space_parks_a_material_when_no_safe_orbit_wraps_its_host()
    {
        Orbits.Body host = new(new Point(80, 220), 40);
        var fixedAnchor = new Point(150, 310);
        Orbits.Material[] materials =
        [
            new(new Point(150, 220), 20, [host], new Rect(138, 190, 30, 60)),
            new(fixedAnchor, 20, [], new Rect(fixedAnchor, fixedAnchor))
        ];
        Orbits.Body[] obstacles = [host];

        var tracks = Orbits.Plan(materials, obstacles);

        Assert.False(tracks[0].IsMoving);
        Assert.Equal(materials[0].Rest, tracks[0].PositionAt(100));
        Assert.Equal(0, WindingCount(tracks[0], host.Center));
        Assert.False(tracks[1].IsMoving);
        Assert.Equal(fixedAnchor, tracks[1].PositionAt(100));
        AssertSafe(materials, obstacles, tracks);
    }

    private static Point[] Cycle(Orbits.Track track) => Enumerable.Range(0, 541)
        .Select(sample => track.Orbit?.PositionAtTurn(sample / 540.0) ?? track.Rest).ToArray();

    private static void AssertFigureEight(Orbits.Track track, Orbits.Body[] hosts)
    {
        Assert.Equal(2, track.HostCount);
        Assert.Equal(-WindingCount(track, hosts[0].Center), WindingCount(track, hosts[1].Center));
        foreach (var host in hosts) AssertHostInsideLobe(track, host);

        var guide = track.GuidePoints;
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

    private static void AssertHostInsideLobe(Orbits.Track track, Orbits.Body host)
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

    private static int WindingCount(Orbits.Track track, Point center)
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

    private static void AssertContinuousTrefoil(Orbits.Track track, Orbits.Path path)
    {
        Assert.True(path.IsTrefoil);
        Assert.Equal(60, track.PeriodSeconds / track.Revolutions, 7);
        var start = track.ApproachSeconds;
        Assert.InRange((track.PositionAt(start + 60) - track.PositionAt(start)).Length, 0, 0.000001);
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
        for (var time = 2.0; time < start + 0.4; time += frame)
        {
            var before = track.PositionAt(time) - track.PositionAt(time - frame);
            var after = track.PositionAt(time + frame) - track.PositionAt(time);
            Assert.InRange((before * after) / (before.Length * after.Length), 0.995, 1.000001);
        }
    }

    private static int CountVisits(Orbits.Track track, Point center)
    {
        var points = Cycle(track).Select(point => (point - center).Length <= 2).ToArray();
        return Enumerable.Range(1, points.Length - 1).Count(index => points[index] && !points[index - 1]);
    }

    private static void AssertSafe(Orbits.Material[] materials, Orbits.Body[] obstacles, Orbits.Track[] tracks)
    {
        for (var i = 0; i < materials.Length; i++)
        {
            Assert.Equal(materials[i].Rest, tracks[i].PositionAt(0));
            var circling = tracks[i].ApproachSeconds + 3;
            var shift = tracks[i].PositionAt(circling + tracks[i].PeriodSeconds) - tracks[i].PositionAt(circling);
            Assert.InRange(shift.Length, 0, 0.000001);
            if (tracks[i].IsMoving && tracks[i].HostCount == 0)
            {
                const double step = 0.05;
                var maxSpeed = Enumerable.Range(0, (int)(tracks[i].PeriodSeconds / step))
                    .Max(frame => (tracks[i].PositionAt(circling + (frame + 1) * step) -
                        tracks[i].PositionAt(circling + frame * step)).Length / step);
                Assert.InRange(maxSpeed, 3, 5.51);
            }
        }

        // Sample a different step from the planner through both the startup and the entire cycle.
        for (var time = 0.0; time <= tracks.Max(track => track.ApproachSeconds + track.PeriodSeconds) + 3; time += 0.177)
        {
            for (var i = 0; i < materials.Length; i++)
            {
                var point = tracks[i].PositionAt(time);
                Assert.True(materials[i].Bounds.Contains(point));
                Assert.All(obstacles, obstacle =>
                    Assert.True((point - obstacle.Center).Length >= materials[i].Radius + obstacle.Radius));
                for (var j = 0; j < i; j++)
                    Assert.True((point - tracks[j].PositionAt(time)).Length >= materials[i].Radius + materials[j].Radius);
            }
        }
    }
}
