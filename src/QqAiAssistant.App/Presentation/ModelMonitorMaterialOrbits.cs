using System.Windows;

namespace QqAiAssistant.App.Presentation;

internal static class ModelMonitorMaterialOrbits
{
    private const double OrbitSpeed = 5.5;
    internal const double TrefoilPeriodSeconds = 60;
    private const double EntrySeconds = 10;
    private const double StartSeconds = 2;
    private const int EntrySteps = 80;
    private const int SampleCount = 2048;
    private const int StartPhaseCount = 64;

    internal readonly record struct Body(Point Center, double Radius);
    internal readonly record struct Material(Point Rest, double Radius, IReadOnlyList<Body> Hosts, Rect Bounds);

    internal readonly record struct Track(Point Rest, Path? Orbit = null, int StartSample = 0,
        double PeriodSeconds = 1, int Revolutions = 1, Vector EntryOffset = default, Point[]? Entry = null)
    {
        public bool IsMoving => Orbit is not null;
        public double ApproachSeconds => EntrySeconds;
        private double CruiseSpeed => (Orbit?.Length ?? 0) * Revolutions / PeriodSeconds;

        public Point PositionAt(double seconds)
        {
            if (Orbit is null || seconds <= 0) return Rest;
            var elapsed = seconds < StartSeconds ? seconds * seconds / (2 * StartSeconds) : seconds - StartSeconds / 2;
            var orbitSeconds = elapsed - (EntrySeconds - StartSeconds / 2);
            var position = Orbit.PositionAtTurn(orbitSeconds / PeriodSeconds * Revolutions + StartSample / (double)SampleCount);
            if (seconds >= EntrySeconds) return position;

            // Move along the orbit during the approach. The positional correction
            // fades with zero velocity and acceleration at the join.
            var fromEnd = 1 - seconds / EntrySeconds;
            var remaining = fromEnd * fromEnd * fromEnd * (10 + fromEnd * (-15 + 6 * fromEnd));
            return position + EntryOffset * remaining;
        }

        internal Point SampleAt(int sample) => Orbit?.Samples[(StartSample + sample * Revolutions) % SampleCount] ?? Rest;
        internal double SampleError => (Orbit?.SampleError ?? 0) * Revolutions;
        internal Point EntryAt(int sample) => Entry?[sample] ?? Rest;
        internal double EntryError => (CruiseSpeed + EntryOffset.Length * 1.875 / EntrySeconds) * EntrySeconds / (2 * EntrySteps);
    }

    internal static Track[] Plan(IReadOnlyList<Material> materials, IReadOnlyList<Body> obstacles)
    {
        var tracks = materials.Select(material => new Track(material.Rest)).ToArray();
        var hostPaths = materials.Select(material => material.Hosts.Count is > 0 and <= 3
            ? HostPaths(material.Hosts, material.Radius).ToArray()
            : Array.Empty<Path>()).ToArray();
        // Integer revolutions maintain one repeating collision schedule. Short
        // tracks can make several turns while the longest track makes one.
        var period = hostPaths.SelectMany(paths => paths).Where(path => !path.IsTrefoil).Select(path => path.Length / OrbitSpeed)
            .DefaultIfEmpty(18).Max();
        period = Math.Max(18, period * 1.04);
        if (hostPaths.Any(paths => paths.Any(path => path.IsTrefoil)))
            period = Math.Ceiling(period / TrefoilPeriodSeconds) * TrefoilPeriodSeconds;
        var pending = Enumerable.Range(0, materials.Count)
            .OrderByDescending(index => materials[index].Hosts.Count)
            .ToList();

        // A bucket of small balls sharing a host set must be placed together. Treating
        // its other resting balls as permanent obstacles would prevent a shared ring.
        while (pending.Count > 0)
        {
            var first = pending[0];
            var hosts = materials[first].Hosts;
            int[] group = hosts.Count is > 0 and <= 3
                ? pending.Where(index => materials[index].Hosts.SequenceEqual(hosts)).ToArray()
                : [first];
            pending.RemoveAll(index => group.Contains(index));

            if (hosts.Count is > 0 and <= 3)
            {
                var outside = Enumerable.Range(0, materials.Count).Except(group).ToArray();
                var largest = group.MaxBy(index => materials[index].Radius);
                var paths = hostPaths[largest];
                if (!paths.Any(path => TryPlaceGroup(group, outside, path)))
                {
                    // A parked material can sit directly on another material's future
                    // orbit. Search for mutually clear tracks before giving up the orbit.
                    foreach (var path in paths)
                        if (TryPlaceWithMovingNeighbors(group, outside, path)) break;
                    pending.RemoveAll(index => tracks[index].IsMoving);
                }
            }
        }

        var allIndices = Enumerable.Range(0, materials.Count).ToArray();
        foreach (var index in allIndices)
        {
            if (tracks[index].IsMoving) continue;
            var material = materials[index];
            var outside = allIndices.Where(other => other != index).ToArray();
            foreach (var path in LocalPaths(material))
            {
                if (!TryPlaceGroup([index], outside, path)) continue;
                break;
            }
        }
        return tracks;

        bool TryPlaceGroup(int[] group, int[] outside, Path path)
        {
            var assigned = new List<int>(group.Length);
            foreach (var index in group)
            {
                var material = materials[index];
                if (Fits(path, material, obstacles) &&
                    GetCandidatePhases(index, path, outside.Concat(assigned)).FirstOrDefault() is { IsMoving: true } candidate)
                {
                    tracks[index] = candidate;
                    assigned.Add(index);
                    continue;
                }

                foreach (var placed in assigned) tracks[placed] = new Track(materials[placed].Rest);
                return false;
            }
            return true;
        }

        bool TryPlaceWithMovingNeighbors(int[] group, int[] outside, Path path)
        {
            if (group.Any(index => !Fits(path, materials[index], obstacles))) return false;

            var moving = outside.Where(index => tracks[index].IsMoving).ToList();
            var parked = outside.Where(index => !tracks[index].IsMoving).ToArray();
            var alternatives = new Dictionary<int, Path[]>();
            var attemptsLeft = 240;
            return PlaceNext(0);

            bool PlaceNext(int groupIndex)
            {
                if (attemptsLeft <= 0) return false;
                if (groupIndex < group.Length)
                    return TryAlternatives(group[groupIndex], [path], groupIndex + 1);

                foreach (var index in parked)
                {
                    if (tracks[index].IsMoving || moving.All(other => StayApart(
                            tracks[index], tracks[other], materials[index].Radius + materials[other].Radius))) continue;

                    if (!alternatives.TryGetValue(index, out var paths))
                    {
                        var material = materials[index];
                        paths = hostPaths[index].Concat(NeighborPaths(material))
                            .Where(alternative => Fits(alternative, material, obstacles)).ToArray();
                        alternatives.Add(index, paths);
                    }
                    return TryAlternatives(index, paths, group.Length);
                }
                return true;
            }

            bool TryAlternatives(int index, IEnumerable<Path> paths, int next)
            {
                foreach (var alternative in paths)
                {
                    foreach (var candidate in GetCandidatePhases(index, alternative, moving).Take(20))
                    {
                        if (--attemptsLeft < 0) return false;
                        tracks[index] = candidate;
                        moving.Add(index);
                        if (PlaceNext(next)) return true;
                        moving.RemoveAt(moving.Count - 1);
                        tracks[index] = new Track(materials[index].Rest);
                    }
                }
                return false;
            }
        }

        IEnumerable<Track> GetCandidatePhases(int index, Path path, IEnumerable<int> neighbors)
        {
            var material = materials[index];
            var otherIndices = neighbors.ToArray();
            var revolutions = path.IsTrefoil
                ? (int)Math.Round(period / TrefoilPeriodSeconds)
                : Math.Max(1, (int)(period * OrbitSpeed / path.Length));
            var phaseAtRest = -(EntrySeconds - StartSeconds / 2) * revolutions / period;
            var startSamples = Enumerable.Range(0, StartPhaseCount).Select(sample => sample * (SampleCount / StartPhaseCount))
                .Select(sample => (sample, offset: material.Rest - path.PositionAtTurn(phaseAtRest + sample / (double)SampleCount)))
                .OrderBy(phase => phase.offset.LengthSquared);
            foreach (var (sample, offset) in startSamples)
            {
                // Keep the connection gentle and local. On small layouts it is better
                // to stay near the current position than cross the stage to start a path.
                if (offset.LengthSquared > path.EntryLimit * path.EntryLimit) break;
                // While the trefoil is joining, its forward tangential speed stays
                // greater than the strongest possible positional correction.
                if (path.IsTrefoil && offset.Length * 1.875 / EntrySeconds > path.Length / TrefoilPeriodSeconds * 0.7) break;
                var candidate = new Track(material.Rest, path, sample, period, revolutions, offset);
                var entry = Enumerable.Range(0, EntrySteps + 1)
                    .Select(index => candidate.PositionAt(EntrySeconds * index / EntrySteps)).ToArray();
                candidate = candidate with { Entry = entry };
                if (!FitsApproach(candidate, material, obstacles)) continue;
                if (otherIndices.Any(other =>
                    !StayApart(candidate, tracks[other], material.Radius + materials[other].Radius))) continue;
                yield return candidate;
            }
        }
    }

    private static IEnumerable<Path> HostPaths(IReadOnlyList<Body> hosts, double radius)
    {
        if (hosts.Count == 1)
        {
            foreach (var gap in new[] { 12.0, 7.0, 3.0, 20.0, 30.0 })
                yield return new Path(hosts[0].Center, hosts[0].Radius + radius + gap, 1);
            yield break;
        }
        if (hosts.Count == 3)
        {
            foreach (var path in TrefoilPaths(hosts, radius)) yield return path;
            yield break;
        }

        var center = new Point(hosts.Average(host => host.Center.X), hosts.Average(host => host.Center.Y));
        var hostAxis = (hosts[1].Center - hosts[0].Center) / 10;
        if (hostAxis.LengthSquared < 1) yield break;
        var offset = new Vector(-hostAxis.Y, hostAxis.X);
        var towardRight = Unit(hostAxis + offset);
        var towardLeft = Unit(offset - hostAxis);
        foreach (var hub in new[] { center, center + offset, center - offset })
        {
            foreach (var gap in new[] { 10.0, 5.0, 16.0 })
            {
                var points = new List<Point> { hub };
                if (AppendLobe(points, hosts[0], radius + gap, hub, hub, towardLeft, towardRight, 1) &&
                    AppendLobe(points, hosts[1], radius + gap, hub, hub, towardRight, towardLeft, -1))
                    yield return new Path(points);
            }
        }
    }

    private static IEnumerable<Path> TrefoilPaths(IReadOnlyList<Body> hosts, double radius)
    {
        var ordered = hosts.OrderBy(host => host.Center.X).ToArray();
        var left = ordered[0];
        var upper = ordered[1];
        var right = ordered[2];
        var width = right.Center.X - left.Center.X;
        var rise = (left.Center.Y + right.Center.Y) / 2 - upper.Center.Y;
        if (width < 150 || rise < 125) yield break;

        var center = new Point((left.Center.X + upper.Center.X + right.Center.X) / 3,
            (left.Center.Y + upper.Center.Y + right.Center.Y) / 3);
        var upperAxis = upper.Center - center;
        var acrossAxis = (right.Center - left.Center) / Math.Sqrt(3);
        var occupiedRadius = hosts.Max(host => host.Radius) + radius;
        var verticalFit = Math.Clamp(1 + (occupiedRadius + 10) / upperAxis.Length, 1.40, 1.75);

        // The two harmonics are a single smooth periodic curve. For a second
        // harmonic stronger than the first, all three self-crossings are distinct.
        // The two viewport axes place the lobes on the three actual host centers.
        foreach (var (balance, xScale, yScale) in new[]
        {
            (1.48, 1.50, verticalFit + 0.03), (1.48, 1.42, verticalFit + 0.01),
            (1.56, 1.48, verticalFit + 0.03), (1.56, 1.40, verticalFit + 0.02),
            (1.64, 1.43, verticalFit + 0.02), (1.54, 1.55, verticalFit),
            (1.68, 1.50, verticalFit - 0.02), (1.70, 1.40, verticalFit + 0.07),
            (1.72, 1.38, verticalFit), (1.62, 1.62, verticalFit + 0.09)
        })
        {
            var up = upperAxis * (yScale / (1 + balance));
            var across = acrossAxis * (xScale / (1 + balance));
            yield return new Path(Position, Velocity, isTrefoil: true);

            Point Position(double turn)
            {
                var angle = Math.Tau * turn;
                var (sin, cos) = Math.SinCos(angle);
                var (sinDouble, cosDouble) = Math.SinCos(2 * angle);
                return center + up * (cos + balance * cosDouble) + across * (sin - balance * sinDouble);
            }

            Vector Velocity(double turn)
            {
                var angle = Math.Tau * turn;
                var (sin, cos) = Math.SinCos(angle);
                var (sinDouble, cosDouble) = Math.SinCos(2 * angle);
                return Math.Tau * (up * (-sin - 2 * balance * sinDouble) + across * (cos - 2 * balance * cosDouble));
            }
        }
    }

    private static bool AppendLobe(List<Point> points, Body host, double clearance, Point start, Point end,
        Vector startDirection, Vector endDirection, int orientation)
    {
        var radius = host.Radius + clearance;
        var startVector = start - host.Center;
        var endVector = end - host.Center;
        if (startVector.Length <= radius + 1 || endVector.Length <= radius + 1) return false;

        var first = Math.Atan2(startVector.Y, startVector.X) + orientation * Math.Acos(radius / startVector.Length);
        var last = Math.Atan2(endVector.Y, endVector.X) - orientation * Math.Acos(radius / endVector.Length);
        var sweep = orientation * ((orientation * (last - first) + 2 * Math.Tau) % Math.Tau);
        var entry = host.Center + Polar(radius, first);
        var exit = host.Center + Polar(radius, first + sweep);
        var entryHandle = (entry - start).Length / 3;
        var exitHandle = (end - exit).Length / 3;
        var entryDirection = Polar(1, first + orientation * Math.PI / 2);
        var exitDirection = Polar(1, first + sweep + orientation * Math.PI / 2);
        AppendCubic(points, start, start + startDirection * entryHandle, entry - entryDirection * entryHandle, entry);
        var count = SegmentCount(radius * Math.Abs(sweep));
        for (var i = 1; i <= count; i++)
            points.Add(host.Center + Polar(radius, first + sweep * i / count));
        AppendCubic(points, exit, exit + exitDirection * exitHandle, end - endDirection * exitHandle, end);
        return true;
    }

    private static void AppendCubic(List<Point> points, Point start, Point first, Point second, Point end)
    {
        var count = SegmentCount((first - start).Length + (second - first).Length + (end - second).Length);
        for (var i = 1; i <= count; i++)
        {
            var t = i / (double)count;
            var u = 1 - t;
            points.Add(new Point(
                u * u * u * start.X + 3 * u * u * t * first.X + 3 * u * t * t * second.X + t * t * t * end.X,
                u * u * u * start.Y + 3 * u * u * t * first.Y + 3 * u * t * t * second.Y + t * t * t * end.Y));
        }
    }

    private static int SegmentCount(double length) => Math.Max(8, (int)Math.Ceiling(length / 1.25));
    private static Vector Polar(double radius, double angle) => new(radius * Math.Cos(angle), radius * Math.Sin(angle));
    private static Vector Unit(Vector vector) => vector / vector.Length;

    private static IEnumerable<Path> LocalPaths(Material material)
    {
        foreach (var radius in new[] { 9.0, 5.0, 2.5 })
        {
            yield return new Path(material.Rest, radius, 0.75);
            foreach (var offset in new[] { new Vector(radius, 0), new Vector(-radius, 0),
                new Vector(0, radius * 0.75), new Vector(0, -radius * 0.75) })
                yield return new Path(material.Rest + offset, radius, 0.75);
        }
    }

    private static IEnumerable<Path> NeighborPaths(Material material)
    {
        foreach (var path in LocalPaths(material)) yield return path;

        // Preserve the material's own neighborhood while freeing space it was
        // parked on. The approach is checked along with every other track.
        foreach (var offset in new[] { 28.0, 49.0, 72.0, 96.0, 116.0 })
        {
            for (var direction = 0; direction < 8; direction++)
            {
                var angle = direction * Math.Tau / 8;
                var shift = new Vector(Math.Cos(angle), Math.Sin(angle)) * offset;
                yield return new Path(material.Rest + shift, 6, 0.75, entryLimit: 126);
            }
        }
    }

    private static bool Fits(Path path, Material material, IReadOnlyList<Body> obstacles)
    {
        var bounds = material.Bounds;
        if (bounds.IsEmpty) return false;
        var margin = path.SampleError;
        foreach (var point in path.Samples)
        {
            if (point.X < bounds.Left + margin || point.X > bounds.Right - margin ||
                point.Y < bounds.Top + margin || point.Y > bounds.Bottom - margin) return false;
            foreach (var obstacle in obstacles)
            {
                var clearance = material.Radius + obstacle.Radius + margin;
                if ((point - obstacle.Center).LengthSquared < clearance * clearance) return false;
            }
        }
        return true;
    }

    private static bool FitsApproach(Track track, Material material, IReadOnlyList<Body> obstacles)
    {
        var bounds = material.Bounds;
        var margin = track.EntryError;
        for (var index = 0; index <= EntrySteps; index++)
        {
            var point = track.EntryAt(index);
            if (point.X < bounds.Left + margin || point.X > bounds.Right - margin ||
                point.Y < bounds.Top + margin || point.Y > bounds.Bottom - margin) return false;
            foreach (var obstacle in obstacles)
            {
                var clearance = material.Radius + obstacle.Radius + margin;
                if ((point - obstacle.Center).LengthSquared < clearance * clearance) return false;
            }
        }
        return true;
    }

    private static bool StayApart(Track first, Track second, double clearance)
    {
        var entryClearance = clearance + first.EntryError + second.EntryError;
        for (var sample = 0; sample <= EntrySteps; sample++)
            if ((first.EntryAt(sample) - second.EntryAt(sample)).LengthSquared < entryClearance * entryClearance) return false;

        // Every point is at most half a sample from a checked phase. The sum of
        // the two maximum displacements also covers any close pass between samples.
        var padded = clearance + first.SampleError + second.SampleError;
        for (var sample = 0; sample < SampleCount; sample++)
            if ((first.SampleAt(sample) - second.SampleAt(sample)).LengthSquared < padded * padded) return false;
        return true;
    }

    internal sealed class Path
    {
        private const int ArcTableSize = 1024;
        private readonly Point[] _points;
        private readonly double[] _distance;
        private readonly Func<double, Point>? _position;
        private readonly double[]? _parameterRate;

        public Path(Point center, double radius, double aspectRatio, double entryLimit = 96)
            : this(turn => center + new Vector(radius * Math.Cos(Math.Tau * turn), radius * aspectRatio * Math.Sin(Math.Tau * turn)),
                turn => Math.Tau * new Vector(-radius * Math.Sin(Math.Tau * turn), radius * aspectRatio * Math.Cos(Math.Tau * turn)))
        {
            EntryLimit = entryLimit;
        }

        public Path(IEnumerable<Point> points)
        {
            _points = DistinctConsecutive(points).ToArray();
            _distance = new double[_points.Length];
            for (var i = 1; i < _points.Length; i++)
                _distance[i] = _distance[i - 1] + (_points[i] - _points[i - 1]).Length;
            Samples = Enumerable.Range(0, SampleCount).Select(sample => PositionAtTurn(sample / (double)SampleCount)).ToArray();
        }

        public Path(Func<double, Point> position, Func<double, Vector> velocity, bool isTrefoil = false)
        {
            _points = [];
            _position = position;
            IsTrefoil = isTrefoil;
            _distance = new double[ArcTableSize + 1];
            _parameterRate = new double[ArcTableSize + 1];
            var previousSpeed = velocity(0).Length;
            _parameterRate[0] = 1 / previousSpeed;
            for (var i = 1; i <= ArcTableSize; i++)
            {
                var currentSpeed = velocity(i / (double)ArcTableSize).Length;
                var middleSpeed = velocity((i - 0.5) / ArcTableSize).Length;
                _distance[i] = _distance[i - 1] + (previousSpeed + 4 * middleSpeed + currentSpeed) / (6 * ArcTableSize);
                _parameterRate[i] = 1 / currentSpeed;
                previousSpeed = currentSpeed;
            }
            Samples = Enumerable.Range(0, SampleCount).Select(sample => PositionAtTurn(sample / (double)SampleCount)).ToArray();
        }

        public Point[] Samples { get; }
        public bool IsTrefoil { get; }
        public double EntryLimit { get; } = 96;
        public double Length => _distance[^1];
        public double SampleError => Length * 1.0001 / (2 * SampleCount);

        public Point PositionAtTurn(double turns)
        {
            var distance = (turns - Math.Floor(turns)) * Length;
            var end = Array.BinarySearch(_distance, distance);
            if (end >= 0) return _position?.Invoke(end / (double)ArcTableSize) ?? _points[end];
            end = ~end;
            var start = end - 1;
            var interval = _distance[end] - _distance[start];
            var fraction = (distance - _distance[start]) / interval;
            if (_position is { } position && _parameterRate is { } rate)
            {
                // Invert the arc-length table with matching endpoint derivatives.
                // Only the parameter is interpolated. The position is evaluated
                // on the analytic curve even between adjacent knots.
                var square = fraction * fraction;
                var cube = square * fraction;
                var parameter = (start + 3 * square - 2 * cube) / ArcTableSize
                    + ((cube - 2 * square + fraction) * rate[start] + (cube - square) * rate[end]) * interval;
                return position(parameter);
            }
            return _points[start] + (_points[end] - _points[start]) * fraction;
        }
    }

    private static IEnumerable<Point> DistinctConsecutive(IEnumerable<Point> points)
    {
        Point? previous = null;
        foreach (var point in points)
        {
            if (previous.HasValue && (point - previous.Value).LengthSquared < 0.00000001) continue;
            previous = point;
            yield return point;
        }
    }
}
