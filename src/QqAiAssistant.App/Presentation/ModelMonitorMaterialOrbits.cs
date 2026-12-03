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
        public int HostCount => Orbit?.HostCount ?? 0;
        public IReadOnlyList<Point> GuidePoints => Orbit?.GuidePoints ?? [];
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

        internal double SampleError => (Orbit?.SampleError ?? 0) * Revolutions;
        internal Point EntryAt(int sample) => Entry?[sample] ?? Rest;
        internal double EntryError => (CruiseSpeed + EntryOffset.Length * 1.875 / EntrySeconds) * EntrySeconds / (2 * EntrySteps);
    }

    internal static Track[] Plan(IReadOnlyList<Material> materials, IReadOnlyList<Body> obstacles,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        obstacles = obstacles.Concat(materials.SelectMany(material => material.Hosts)).Distinct().ToArray();
        materials = materials.Select(material => material with
        {
            Hosts = material.Hosts.OrderBy(host => host.Center.X).ThenBy(host => host.Center.Y).ThenBy(host => host.Radius).ToArray()
        }).ToArray();
        var tracks = materials.Select(material => new Track(material.Rest)).ToArray();
        var freeToDepart = GetDepartureClearance(materials, obstacles);
        var fits = new Dictionary<(Path Path, double Radius, Rect Bounds), bool>();
        var hostPathCache = new Dictionary<(int Count, Body First, Body Second, Body Third, double Radius, Rect Bounds), Path[]>();
        var fittingHostPaths = Enumerable.Range(0, materials.Count).Select(GetFittingHostPaths).ToArray();
        var neighborPaths = new Dictionary<int, CachedCandidates<Path>>();
        var parkingClearance = new Dictionary<(Path Path, int Index, double Clearance), bool>();
        var approachCandidates = new Dictionary<(int Index, Path Path), CachedCandidates<Track>>();
        var sharedPhaseClearance = new Dictionary<(Path Path, int Separation, double Clearance), bool>();
        var enclosedNeighborClearance = new Dictionary<(Path Path, Path Neighbor, double Clearance), bool>();
        var sharedGroupSearch = new SearchBudget(1024);
        var sharedGroupRecovery = new SearchBudget(4096);
        var sharedSingleSearch = new SearchBudget(8192);
        // Integer revolutions maintain one repeating collision schedule. Short
        // tracks can make several turns while the longest track makes one.
        var period = fittingHostPaths.SelectMany(paths => paths).Where(path => !path.IsTrefoil).Select(path => path.Length / OrbitSpeed)
            .DefaultIfEmpty(18).Max();
        period = Math.Max(18, period * 1.04);
        if (fittingHostPaths.Any(paths => paths.Any(path => path.IsTrefoil)))
            period = Math.Ceiling(period / TrefoilPeriodSeconds) * TrefoilPeriodSeconds;
        var pending = Enumerable.Range(0, materials.Count)
            .Where(index => freeToDepart[index])
            .OrderByDescending(index => materials[index].Hosts.Count)
            .ToList();

        // A bucket of small balls sharing a host set must be placed together. Treating
        // its other resting balls as permanent obstacles would prevent a shared ring.
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = pending[0];
            var hosts = materials[first].Hosts;
            int[] group = hosts.Count is > 0 and <= 3
                ? pending.Where(index => materials[index].Hosts.SequenceEqual(hosts)).ToArray()
                : [first];
            pending.RemoveAll(index => group.Contains(index));

            if (hosts.Count is > 0 and <= 3)
            {
                group = group.Where(index => tracks[index].HostCount != hosts.Count)
                    .OrderByDescending(index => materials[index].Radius).ToArray();
                if (group.Length == 0) continue;

                if (!PlaceHostedGroup(group) && group.Length > 1 && hosts.Count > 1)
                {
                    // A group may have room for several materials on different paths
                    // even when a common path cannot carry the whole group.
                    foreach (var index in group)
                        if (tracks[index].HostCount != hosts.Count) PlaceHostedGroup([index], recoveringGroup: true);
                }
            }
        }

        var allIndices = Enumerable.Range(0, materials.Count).ToArray();
        foreach (var index in allIndices)
        {
            if (tracks[index].IsMoving || !freeToDepart[index]) continue;
            var material = materials[index];
            var outside = allIndices.Where(other => other != index).ToArray();
            foreach (var path in LocalPaths(material))
            {
                if (!TryPlaceGroup([index], outside, path)) continue;
                break;
            }
        }
        return tracks;

        Path[] GetFittingHostPaths(int index)
        {
            var material = materials[index];
            var hosts = material.Hosts;
            if (hosts.Count is < 1 or > 3 || !freeToDepart[index]) return [];
            var key = (hosts.Count, hosts[0], hosts.Count > 1 ? hosts[1] : default,
                hosts.Count > 2 ? hosts[2] : default, material.Radius, material.Bounds);
            if (!hostPathCache.TryGetValue(key, out var paths))
            {
                paths = HostPaths(hosts, material.Radius).Where(path => FitsMaterial(path, index)).ToArray();
                hostPathCache.Add(key, paths);
            }
            return paths;
        }

        bool FitsMaterial(Path path, int index)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var material = materials[index];
            var key = (path, material.Radius, material.Bounds);
            if (!fits.TryGetValue(key, out var result))
            {
                result = Fits(path, material, obstacles);
                fits.Add(key, result);
            }
            return result;
        }

        bool PlaceHostedGroup(int[] group, bool recoveringGroup = false)
        {
            var outside = Enumerable.Range(0, materials.Count).Except(group).ToArray();
            var paths = fittingHostPaths[group[0]];
            if (paths.Any(path => TryPlaceGroup(group, outside, path))) return true;

            // A parked material can sit directly on another material's future orbit.
            var remaining = group.Length > 1 ? sharedGroupSearch : recoveringGroup ? sharedGroupRecovery : sharedSingleSearch;
            var phasesPerShape = group.Length > 1 ? 160 : recoveringGroup ? 420 : 3200;
            return paths.Any(path => TryPlaceWithMovingNeighbors(group, outside, path, remaining, phasesPerShape));
        }

        bool TryPlaceGroup(int[] group, int[] outside, Path path)
        {
            var previous = group.Select(index => tracks[index]).ToArray();
            for (var position = 0; position < group.Length; position++)
            {
                var index = group[position];
                if (FitsMaterial(path, index) &&
                    GetCandidatePhases(index, path, outside.Concat(group.Take(position))).FirstOrDefault() is { IsMoving: true } candidate)
                {
                    tracks[index] = candidate;
                    continue;
                }

                for (var placed = 0; placed < position; placed++) tracks[group[placed]] = previous[placed];
                return false;
            }
            return true;
        }

        bool TryPlaceWithMovingNeighbors(int[] group, int[] outside, Path path, SearchBudget remaining, int phasesPerShape)
        {
            if (group.Any(index => !FitsMaterial(path, index))) return false;

            var moving = outside.Where(index => tracks[index].IsMoving).ToList();
            var parked = outside.Where(index => !tracks[index].IsMoving).ToArray();
            if (parked.Any(index => !freeToDepart[index] && group.Any(other =>
                    !ClearsParked(path, index, materials[index].Radius + materials[other].Radius)))) return false;
            // Limit the backtracking per shape before trying a different shape or
            // a smaller group. This also bounds failed searches on compact views.
            var attemptsLeft = path.HostCount == 1 ? 240 : group.Length > 1 ? 40 : 80;
            var search = path.HostCount == 1 ? null : new SearchBudget(phasesPerShape, remaining);
            return PlaceNext(0);

            bool PlaceNext(int groupIndex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (groupIndex < group.Length)
                    return TryAlternatives(group[groupIndex], [path], groupIndex + 1);

                foreach (var index in parked)
                {
                    if (tracks[index].IsMoving || moving.All(other => StayApart(
                            tracks[index], tracks[other], materials[index].Radius + materials[other].Radius))) continue;

                    if (!freeToDepart[index] || attemptsLeft <= 0 || search is { HasWork: false }) return false;
                    if (!neighborPaths.TryGetValue(index, out var paths))
                    {
                        var material = materials[index];
                        paths = new CachedCandidates<Path>(fittingHostPaths[index].Concat(NeighborPaths(material)
                            .Where(alternative => FitsMaterial(alternative, index))));
                        neighborPaths.Add(index, paths);
                    }
                    return TryAlternatives(index, paths.Enumerate(), group.Length);
                }
                return true;
            }

            bool TryAlternatives(int index, IEnumerable<Path> paths, int next)
            {
                var previous = tracks[index];
                if (attemptsLeft <= 0 || search is { HasWork: false }) return false;
                foreach (var alternative in paths)
                {
                    if (attemptsLeft <= 0 || search?.TrySpend() == false) return false;
                    foreach (var candidate in GetCandidatePhases(index, alternative, moving, search).Take(20))
                    {
                        if (--attemptsLeft < 0) return false;
                        tracks[index] = candidate;
                        moving.Add(index);
                        if (PlaceNext(next)) return true;
                        moving.RemoveAt(moving.Count - 1);
                        tracks[index] = previous;
                        if (attemptsLeft <= 0 || search is { HasWork: false }) return false;
                    }
                }
                return false;
            }
        }

        IEnumerable<Track> GetCandidatePhases(int index, Path path, IEnumerable<int> neighbors, SearchBudget? search = null)
        {
            var material = materials[index];
            var otherIndices = neighbors.ToArray();
            foreach (var other in otherIndices)
            {
                var clearance = material.Radius + materials[other].Radius;
                if (tracks[other].Orbit is { } otherPath)
                {
                    if (path.HostCount == 0 && EnclosedByNeighbor(path, otherPath, clearance)) yield break;
                }
                else if (!ClearsParked(path, other, clearance)) yield break;
            }

            var key = (index, path);
            if (!approachCandidates.TryGetValue(key, out var candidates))
            {
                candidates = new CachedCandidates<Track>(GetApproachCandidates(index, path));
                approachCandidates.Add(key, candidates);
            }
            foreach (var candidate in candidates.Enumerate())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (search?.TrySpend() == false) yield break;
                if (otherIndices.All(other => CompatiblePhase(candidate, tracks[other], material.Radius + materials[other].Radius)))
                    yield return candidate;
            }
        }

        bool EnclosedByNeighbor(Path path, Path neighbor, double clearance)
        {
            var key = (path, neighbor, clearance);
            if (!enclosedNeighborClearance.TryGetValue(key, out var enclosed))
            {
                var bounds = path.Bounds;
                bounds.Inflate(path.SampleError, path.SampleError);
                var squared = clearance * clearance;
                var points = neighbor.Samples;
                // A moving neighbor reaches every point on its orbit. If it
                // approaches the entire local path at once, no phase can fit.
                for (var sample = 0; sample < points.Length; sample += 8)
                {
                    var point = points[sample];
                    var x = Math.Max(Math.Abs(point.X - bounds.Left), Math.Abs(point.X - bounds.Right));
                    var y = Math.Max(Math.Abs(point.Y - bounds.Top), Math.Abs(point.Y - bounds.Bottom));
                    if (x * x + y * y >= squared) continue;
                    enclosed = true;
                    break;
                }
                enclosedNeighborClearance.Add(key, enclosed);
            }
            return enclosed;
        }

        bool ClearsParked(Path path, int index, double clearance)
        {
            var key = (path, index, clearance);
            if (!parkingClearance.TryGetValue(key, out var result))
            {
                result = ClearsCircle(path, materials[index].Rest, clearance + path.SampleError);
                parkingClearance.Add(key, result);
            }
            return result;
        }

        bool CompatiblePhase(Track first, Track second, double clearance)
        {
            // The parked ball was already compared with the complete path.
            if (second.Orbit is null) return EntryApart(first, second, clearance);
            if (first.Orbit != second.Orbit || first.Revolutions != second.Revolutions)
                return StayApart(first, second, clearance);
            if (!EntryApart(first, second, clearance)) return false;

            var path = second.Orbit;
            var distance = Math.Abs(first.StartSample - second.StartSample);
            var separation = Math.Min(distance, SampleCount - distance);
            var key = (path, separation, clearance);
            if (!sharedPhaseClearance.TryGetValue(key, out var result))
            {
                // At equal speeds only the relative phase matters. Reuse this
                // calculation for other starting phases on the same path.
                var points = path.Samples;
                var padded = clearance + 2 * path.SampleError;
                var squared = padded * padded;
                result = Enumerable.Range(0, SampleCount).All(sample =>
                    (points[sample] - points[(sample + separation) % SampleCount]).LengthSquared >= squared);
                sharedPhaseClearance.Add(key, result);
            }
            return result;
        }

        IEnumerable<Track> GetApproachCandidates(int index, Path path)
        {
            var material = materials[index];
            var revolutions = path.IsTrefoil
                ? (int)Math.Round(period / TrefoilPeriodSeconds)
                : Math.Max(1, (int)(period * OrbitSpeed / path.Length));
            var phaseAtRest = -(EntrySeconds - StartSeconds / 2) * revolutions / period;
            var phaseCount = path.HostCount >= 2 ? StartPhaseCount * 2 : StartPhaseCount;
            var startSamples = Enumerable.Range(0, phaseCount).Select(sample => sample * (SampleCount / phaseCount))
                .Select(sample => (sample, offset: material.Rest - path.PositionAtTurn(phaseAtRest + sample / (double)SampleCount)))
                .OrderBy(phase => phase.offset.LengthSquared);
            foreach (var (sample, offset) in startSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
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
                if (FitsApproach(candidate, material, obstacles)) yield return candidate;
            }
        }
    }

    private static bool[] GetDepartureClearance(IReadOnlyList<Material> materials, IReadOnlyList<Body> obstacles)
    {
        // The first positions are fixed, so a new phase cannot resolve an overlap
        // already present at that frame. Other balls can still use safe tracks.
        var freeToDepart = new bool[materials.Count];
        for (var index = 0; index < materials.Count; index++)
        {
            var material = materials[index];
            freeToDepart[index] = material.Bounds.Contains(material.Rest) &&
                obstacles.All(obstacle => Apart(material.Rest, obstacle.Center, material.Radius + obstacle.Radius)) &&
                Enumerable.Range(0, materials.Count).All(other => other == index ||
                    Apart(material.Rest, materials[other].Rest, material.Radius + materials[other].Radius));
        }
        return freeToDepart;

        static bool Apart(Point first, Point second, double clearance) => (first - second).LengthSquared >= clearance * clearance;
    }

    // Reuse approaches and alternatives across phase assignments. Many trials
    // only need the first few candidates.
    private sealed class CachedCandidates<T>(IEnumerable<T> candidates)
    {
        private readonly List<T> _cached = [];
        private IEnumerator<T>? _remaining = candidates.GetEnumerator();

        public IEnumerable<T> Enumerate()
        {
            for (var i = 0; ; i++)
            {
                if (i < _cached.Count)
                {
                    yield return _cached[i];
                    continue;
                }
                if (_remaining is null) yield break;
                if (!_remaining.MoveNext())
                {
                    _remaining.Dispose();
                    _remaining = null;
                    yield break;
                }
                _cached.Add(_remaining.Current);
                yield return _cached[i];
            }
        }
    }

    private sealed class SearchBudget(int limit, SearchBudget? total = null)
    {
        private int _remaining = limit;

        public bool HasWork => _remaining > 0 && total is not { HasWork: false };

        public bool TrySpend()
        {
            if (_remaining <= 0 || total?.TrySpend() == false) return false;
            _remaining--;
            return true;
        }
    }

    private static IEnumerable<Path> HostPaths(IReadOnlyList<Body> hosts, double radius)
    {
        if (hosts.Count == 1)
        {
            foreach (var gap in new[] { 12.0, 7.0, 3.0, 20.0, 30.0 })
                yield return new Path(hosts[0].Center, hosts[0].Radius + radius + gap, 1, hostCount: 1);
            yield break;
        }
        if (hosts.Count == 3)
        {
            foreach (var path in TrefoilPaths(hosts, radius)) yield return path;
            yield break;
        }

        var separation = hosts[1].Center - hosts[0].Center;
        if (separation.Length <= hosts[0].Radius + hosts[1].Radius + 2 * radius + 5) yield break;
        var axis = Unit(separation);
        var normal = new Vector(-axis.Y, axis.X);
        var center = hosts[0].Center + (separation + axis * (hosts[0].Radius - hosts[1].Radius)) / 2;
        var shift = Math.Min(38, separation.Length * 0.1);
        foreach (var (offset, gap, slope) in new (Vector, double, double)[]
        {
            (default, 10, 1), (default, 5, 0.8), (default, 2.5, 0.65), (default, 16, 1.15),
            (normal * shift, 5, 0.75), (-normal * shift, 5, 0.75),
            (normal * shift, 10, 1), (-normal * shift, 10, 1),
            (axis * shift, 5, 0.8), (-axis * shift, 5, 0.8),
            (normal * shift, 2.5, 0.55), (-normal * shift, 2.5, 0.55)
        })
        {
            var hub = center + offset;
            var towardLeft = Unit(normal * slope - axis);
            var towardRight = Unit(normal * slope + axis);
            var segments = new List<Curve>(6);
            if (!AppendLobe(segments, hosts[0], radius + gap, hub, towardLeft, towardRight, 1) ||
                !AppendLobe(segments, hosts[1], radius + gap, hub, towardRight, towardLeft, -1)) continue;

            var length = segments.Sum(segment => segment.Length);
            var ends = new double[segments.Count + 1];
            for (var i = 0; i < segments.Count; i++) ends[i + 1] = ends[i] + segments[i].Length / length;
            ends[^1] = 1;
            yield return new Path(Position, Velocity, hostCount: 2) { EntryLimit = 128 };

            Point Position(double turn)
            {
                var (segment, parameter) = SegmentAt(turn);
                return segments[segment].Position(parameter);
            }

            Vector Velocity(double turn)
            {
                var (segment, parameter) = SegmentAt(turn);
                return segments[segment].Velocity(parameter) / (ends[segment + 1] - ends[segment]);
            }

            (int Segment, double Parameter) SegmentAt(double turn)
            {
                var i = Array.BinarySearch(ends, turn);
                i = i >= 0 ? Math.Min(i, segments.Count - 1) : ~i - 1;
                return (i, (turn - ends[i]) / (ends[i + 1] - ends[i]));
            }
        }
    }

    private static IEnumerable<Path> TrefoilPaths(IReadOnlyList<Body> hosts, double radius)
    {
        // Prefer the apex with the most even sides. This gives the established
        // trefoil on the default triangle at any rotation.
        var axes = Enumerable.Range(0, 3).Select(apex =>
        {
            var ends = hosts.Where((_, index) => index != apex).ToArray();
            var center = hosts[apex];
            var balance = Math.Abs((ends[0].Center - center.Center).Length - (ends[1].Center - center.Center).Length);
            return (Apex: center, Left: ends[0], Right: ends[1], Balance: balance);
        }).OrderBy(candidate => candidate.Balance);
        foreach (var axis in axes)
            foreach (var path in TrefoilPaths(axis.Left, axis.Apex, axis.Right, radius)) yield return path;
    }

    private static IEnumerable<Path> TrefoilPaths(Body left, Body upper, Body right, double radius)
    {
        var baseline = right.Center - left.Center;
        var width = baseline.Length;
        if (width < 1) yield break;
        var rise = Math.Abs(Vector.CrossProduct(baseline, upper.Center - left.Center)) / width;
        var occupiedRadius = Math.Max(left.Radius, Math.Max(upper.Radius, right.Radius)) + radius;
        if (width <= left.Radius + right.Radius + 2 * radius || rise <= occupiedRadius) yield break;

        var center = new Point((left.Center.X + upper.Center.X + right.Center.X) / 3,
            (left.Center.Y + upper.Center.Y + right.Center.Y) / 3);
        var upperAxis = upper.Center - center;
        var acrossAxis = baseline / Math.Sqrt(3);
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
            yield return new Path(Position, Velocity, hostCount: 3);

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

    private static bool AppendLobe(List<Curve> segments, Body host, double clearance, Point hub,
        Vector startDirection, Vector endDirection, int orientation)
    {
        var radius = host.Radius + clearance;
        var fromHost = hub - host.Center;
        if (fromHost.Length <= radius + 1) return false;

        var heading = Math.Atan2(fromHost.Y, fromHost.X);
        var tangentAngle = orientation * Math.Acos(radius / fromHost.Length);
        var first = heading + tangentAngle;
        var last = heading - tangentAngle;
        var sweep = orientation * ((orientation * (last - first) + 2 * Math.Tau) % Math.Tau);
        var entry = host.Center + Polar(radius, first);
        var exit = host.Center + Polar(radius, last);
        var length = (entry - hub).Length;
        var entryDirection = Polar(1, first + orientation * Math.PI / 2);
        var exitDirection = Polar(1, last + orientation * Math.PI / 2);
        // Set both the tangent and the normal acceleration at each join. Each
        // crossing branch has zero curvature at the hub and matches the circle
        // where it meets the host lobe.
        var acceleration = length * length / radius;
        segments.Add(Join(hub, entry, startDirection * length, entryDirection * length,
            default, -Polar(acceleration, first), length));
        segments.Add(new Curve(radius * Math.Abs(sweep),
            t => host.Center + Polar(radius, first + sweep * t),
            t => Polar(radius * sweep, first + sweep * t + Math.PI / 2)));
        segments.Add(Join(exit, hub, exitDirection * length, endDirection * length,
            -Polar(acceleration, last), default, length));
        return true;
    }

    private readonly record struct Curve(double Length, Func<double, Point> Position, Func<double, Vector> Velocity);

    private static Curve Join(Point start, Point end, Vector vStart, Vector vEnd,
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
        if (!path.FitsCoarse(bounds, material.Radius, obstacles)) return false;
        var margin = path.SampleError;
        bounds.Inflate(-margin, -margin);
        if (!bounds.Contains(path.Bounds)) return false;
        foreach (var obstacle in obstacles)
        {
            if (!ClearsCircle(path, obstacle.Center, material.Radius + obstacle.Radius + margin)) return false;
        }
        if (path.HostCount < 2) return true;

        // Clearance makes the winding number constant across the entire host
        // disk. A center inside a lobe therefore puts the complete host inside.
        var winding = material.Hosts.Select(host => WindingNumber(path, host.Center)).ToArray();
        return winding.All(value => Math.Abs(value) == 1) &&
            (path.HostCount != 2 || winding[0] == -winding[1]);
    }

    private static int WindingNumber(Path path, Point center)
    {
        var winding = 0;
        var previous = path.Samples[^1] - center;
        foreach (var point in path.Samples)
        {
            var current = point - center;
            if ((previous.Y > 0) != (current.Y > 0))
            {
                var cross = Vector.CrossProduct(previous, current);
                if (current.Y > 0 && cross > 0) winding++;
                if (current.Y <= 0 && cross < 0) winding--;
            }
            previous = current;
        }
        return winding;
    }

    private static bool ClearsCircle(Path path, Point center, double clearance)
    {
        var bounds = path.Bounds;
        bounds.Inflate(clearance, clearance);
        if (!bounds.Contains(center)) return true;
        var squared = clearance * clearance;
        return path.Samples.All(point => (point - center).LengthSquared >= squared);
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

    private static bool EntryApart(Track first, Track second, double clearance)
    {
        var entryClearance = clearance + first.EntryError + second.EntryError;
        var squared = entryClearance * entryClearance;
        for (var sample = 0; sample <= EntrySteps; sample++)
            if ((first.EntryAt(sample) - second.EntryAt(sample)).LengthSquared < squared) return false;
        return true;
    }

    private static bool StayApart(Track first, Track second, double clearance)
    {
        if (!EntryApart(first, second, clearance)) return false;

        if (first.Orbit is not { } firstPath)
            return second.Orbit is not { } secondPath || ClearsCircle(secondPath, first.Rest, clearance + secondPath.SampleError);
        if (second.Orbit is not { } otherPath)
            return ClearsCircle(firstPath, second.Rest, clearance + firstPath.SampleError);

        // Every point is at most half a sample from a checked phase. The sum of
        // the two maximum displacements also covers any close pass between samples.
        var padded = clearance + first.SampleError + second.SampleError;
        var bounds = firstPath.Bounds;
        bounds.Inflate(padded, padded);
        if (!bounds.IntersectsWith(otherPath.Bounds)) return true;
        var squared = padded * padded;
        var firstPoints = firstPath.Samples;
        var secondPoints = otherPath.Samples;
        const int stride = 16;
        for (var offset = 0; offset < stride; offset++)
        for (var sample = offset; sample < SampleCount; sample += stride)
        {
            var from = firstPoints[(first.StartSample + sample * first.Revolutions) % SampleCount];
            var to = secondPoints[(second.StartSample + sample * second.Revolutions) % SampleCount];
            if ((from - to).LengthSquared < squared) return false;
        }
        return true;
    }

    internal sealed class Path
    {
        private const int ArcTableSize = 1024;
        private const int GuideSampleCount = 512;
        private readonly Lazy<(double[] Distance, double[] ParameterRate)> _arc;
        private readonly Lazy<(Point[] Points, Rect Bounds)> _sample;
        private readonly Func<double, Point> _position;
        private IReadOnlyList<Point>? _guidePoints;

        public Path(Point center, double radius, double aspectRatio, double entryLimit = 96, int hostCount = 0)
            : this(turn => center + new Vector(radius * Math.Cos(Math.Tau * turn), radius * aspectRatio * Math.Sin(Math.Tau * turn)),
                turn => Math.Tau * new Vector(-radius * Math.Sin(Math.Tau * turn), radius * aspectRatio * Math.Cos(Math.Tau * turn)),
                hostCount)
        {
            EntryLimit = entryLimit;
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

        private (Point[] Points, Rect Bounds) BuildSamples()
        {
            var points = Enumerable.Range(0, SampleCount).Select(sample => PositionAtTurn(sample / (double)SampleCount)).ToArray();
            var bounds = new Rect(points[0], points[0]);
            foreach (var point in points) bounds.Union(point);
            return (points, bounds);
        }

        public Point[] Samples => _sample.Value.Points;
        public Rect Bounds => _sample.Value.Bounds;
        public IReadOnlyList<Point> GuidePoints => _guidePoints ??= Array.AsReadOnly(Enumerable.Range(0, GuideSampleCount + 1)
            .Select(sample => Samples[sample * (SampleCount / GuideSampleCount) % SampleCount]).ToArray());
        public int HostCount { get; }
        public bool IsTrefoil => HostCount == 3;
        public double EntryLimit { get; init; } = 96;
        public double Length => _arc.Value.Distance[^1];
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
