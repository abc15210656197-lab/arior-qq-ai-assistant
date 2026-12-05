using System.Windows;

namespace QqAiAssistant.App.Presentation;

internal static partial class ModelMonitorMaterialOrbits
{
    private const double OrbitSpeed = 5.5;
    internal const double TrefoilPeriodSeconds = 60;
    private const double EntrySeconds = 10;
    private const double StartSeconds = 2;
    private const int EntrySteps = 80;
    private const int SampleCount = 2048;
    private const int StartPhaseCount = 64;
    internal const double CircleClearance = 40;

    internal static Point CircleSlot(Point center, double radius, int slot, int count)
    {
        var angle = Math.Tau * (Math.Round(slot * (double)SampleCount / count) / SampleCount - 0.25 - CircleEntryTurns);
        return center + new Vector(radius * Math.Cos(angle), radius * Math.Sin(angle));
    }

    private const double CircleEntryTurns = (EntrySeconds - StartSeconds / 2) / TrefoilPeriodSeconds;

    internal readonly record struct Body(Point Center, double Radius);
    internal readonly record struct Material(Point Rest, double Radius, IReadOnlyList<Body> Hosts, Rect Bounds);

    private readonly record struct HostSet(Body First, Body Second, Body? Third)
    {
        public static HostSet From(IReadOnlyList<Body> hosts) =>
            new(hosts[0], hosts[1], hosts.Count == 3 ? hosts[2] : null);
    }

    internal readonly record struct Track(Point Rest, Path? Orbit = null, int StartSample = 0,
        double PeriodSeconds = 1, int Revolutions = 1, Vector EntryOffset = default, Point[]? Entry = null, int Direction = 1)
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
            var turn = orbitSeconds / PeriodSeconds * Revolutions * Direction + StartSample / (double)SampleCount;
            var position = Orbit.PositionAtTurn(turn);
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
        CancellationToken cancellationToken = default, Path? readingOrbit = null,
        IReadOnlyList<Body>? readingHosts = null, Track[]? dockedTracks = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        obstacles = obstacles.Concat(materials.SelectMany(material => material.Hosts)).Distinct().ToArray();
        var preferredReadingHosts = readingHosts is { Count: 3 } ? HostSet.From(SortHosts(readingHosts)) : (HostSet?)null;
        materials = materials.Select(material => material with
        {
            Hosts = SortHosts(material.Hosts)
        }).ToArray();
        var tracks = materials.Select((material, index) => dockedTracks is not null && dockedTracks[index].IsMoving
            ? dockedTracks[index] : new Track(material.Rest)).ToArray();
        var freeToDepart = GetDepartureClearance(materials, obstacles);
        var fits = new Dictionary<(Path Path, double Radius, Rect Bounds), bool>();
        var sharedGroups = Enumerable.Range(0, materials.Count)
            .Where(index => materials[index].Hosts.Count is 2 or 3)
            .ToLookup(index => HostSet.From(materials[index].Hosts));
        var hasMixedHostSets = sharedGroups.Count > 1 ||
            sharedGroups.Count == 1 && materials.Any(material => material.Hosts.Count == 1);
        var hasIntersectingSharedTracks = sharedGroups.Any(group => group.Key.Third.HasValue && group.Count() > 1) &&
            sharedGroups.Any(group => !group.Key.Third.HasValue);
        var exclusiveSatellites = materials.Where(material => material.Hosts.Count == 1)
            .ToLookup(material => material.Hosts[0], material => new Body(material.Rest, material.Radius));
        var sharedPathCache = new Dictionary<HostSet, Path[]>();
        var singleGroups = Enumerable.Range(0, materials.Count).Where(index => materials[index].Hosts.Count == 1)
            .ToLookup(index => materials[index].Hosts[0]);
        var singlePathCache = new Dictionary<(Body Host, double Radius), Path[]>();
        var fittingHostPaths = Enumerable.Range(0, materials.Count)
            .Select(index => tracks[index].IsMoving ? [] : GetFittingHostPaths(index)).ToArray();
        var neighborPaths = new Dictionary<int, CachedCandidates<Path>>();
        var parkingClearance = new Dictionary<(Path Path, int Index, double Clearance), bool>();
        var approachCandidates = new Dictionary<(int Index, Path Path), CachedCandidates<Track>>();
        var sharedPhaseClearance = new Dictionary<(Path Path, int Separation, double Clearance), bool>();
        var enclosedNeighborClearance = new Dictionary<(Path Path, Path Neighbor, double Clearance), bool>();
        var sharedGroupSearch = new SearchBudget(hasIntersectingSharedTracks ? 40000 : 4096);
        var sharedGroupRecovery = new SearchBudget(4096);
        var sharedSingleSearch = new SearchBudget(8192);
        // Integer revolutions maintain one repeating collision schedule. Short
        // tracks can make several turns while the longest track makes one.
        var period = fittingHostPaths.SelectMany(paths => paths).Where(path => !path.IsTrefoil).Select(path => path.Length / OrbitSpeed)
            .DefaultIfEmpty(18).Max();
        period = Math.Max(18, period * 1.04);
        if (fittingHostPaths.Any(paths => paths.Any(path => !hasMixedHostSets || path.IsTrefoil)))
            period = Math.Ceiling(period / TrefoilPeriodSeconds) * TrefoilPeriodSeconds;
        if (dockedTracks is not null)
            period = TrefoilPeriodSeconds;
        var pending = Enumerable.Range(0, materials.Count)
            .Where(index => freeToDepart[index] && !tracks[index].IsMoving)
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
                if (group.All(index => tracks[index].HostCount == hosts.Count)) continue;
                group = group.OrderByDescending(index => materials[index].Radius).ToArray();

                if (!PlaceHostedGroup(group) && group.Length > 1 && hosts.Count > 1)
                {
                    // Keep any partial recovery on the same guide for this exact host set.
                    foreach (var index in group)
                        if (tracks[index].HostCount != hosts.Count) PlaceHostedGroup([index], recoveringGroup: true);
                }
            }
        }

        var allIndices = Enumerable.Range(0, materials.Count).ToArray();
        foreach (var index in allIndices)
        {
            if (tracks[index].IsMoving || !freeToDepart[index] ||
                !hasMixedHostSets && materials[index].Hosts.Count != 0) continue;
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
            Path[] paths;
            if (hosts.Count == 1)
            {
                var radius = hasMixedHostSets ? material.Radius : singleGroups[hosts[0]].Max(other => materials[other].Radius);
                var key = (hosts[0], radius);
                if (!singlePathCache.TryGetValue(key, out paths!))
                    singlePathCache.Add(key, paths = HostPaths(hosts, radius, preferCircle: !hasMixedHostSets).ToArray());
            }
            else
            {
                var key = HostSet.From(hosts);
                if (!sharedPathCache.TryGetValue(key, out paths!))
                {
                    // Every sphere visiting this host set uses the same curve;
                    // different material hit radii only affect packing on it.
                    var radius = sharedGroups[key].Max(other => materials[other].Radius);
                    // A pair in the mixed scene has a tighter loop so it can
                    // pass inside a trefoil lobe without touching its travelers.
                    IReadOnlyList<Body>[]? satellites = hosts.Count == 2 && !hasIntersectingSharedTracks
                        ? hosts.Select(host => (IReadOnlyList<Body>)exclusiveSatellites[host].ToArray()).ToArray()
                        : null;
                    var candidates = HostPaths(hosts, radius, satellites);
                    paths = readingOrbit is not null && key == preferredReadingHosts
                        ? candidates.Prepend(readingOrbit).ToArray()
                        : candidates.ToArray();
                    sharedPathCache.Add(key, paths);
                }
            }
            return paths.Where(path => FitsMaterial(path, index)).ToArray();
        }

        static Body[] SortHosts(IReadOnlyList<Body> hosts) =>
            hosts.OrderBy(host => host.Center.X).ThenBy(host => host.Center.Y).ThenBy(host => host.Radius).ToArray();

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
            var paths = AvailableHostPaths(group[0]).ToArray();
            if (!hasMixedHostSets && paths.FirstOrDefault() is { HostCount: 1 } circle &&
                TryStartOnCircle(group, outside, circle))
                return true;
            if (paths.Any(path => TryPlaceGroup(group, outside, path))) return true;

            // A parked material can sit directly on another material's future orbit.
            var remaining = group.Length > 1 ? sharedGroupSearch : recoveringGroup ? sharedGroupRecovery : sharedSingleSearch;
            var phasesPerShape = group.Length > 1 ? (hasIntersectingSharedTracks ? 3000 : 480) : recoveringGroup ? 420 : 3200;
            return paths.Any(path => TryPlaceWithMovingNeighbors(group, outside, path, remaining, phasesPerShape));
        }

        bool TryStartOnCircle(int[] group, int[] outside, Path path)
        {
            var candidates = new Track[group.Length];
            var revolutions = (int)Math.Round(period / TrefoilPeriodSeconds);
            for (var position = 0; position < group.Length; position++)
            {
                var index = group[position];
                var material = materials[index];
                var radial = material.Rest - material.Hosts[0].Center;
                var phase = Math.Atan2(radial.Y, radial.X) / Math.Tau + CircleEntryTurns;
                var sample = ((int)Math.Round(phase * SampleCount) + SampleCount) % SampleCount;
                var offset = material.Rest - path.PositionAtTurn(sample / (double)SampleCount - CircleEntryTurns);
                if (offset.Length > 0.001 || !FitsMaterial(path, index))
                    return false;

                var track = new Track(material.Rest, path, sample, period, revolutions, offset);
                track = track with { Entry = Enumerable.Range(0, EntrySteps + 1)
                    .Select(step => track.PositionAt(EntrySeconds * step / EntrySteps)).ToArray() };
                if (!FitsApproach(track, material, obstacles) ||
                    outside.Any(other => !StayApart(track, tracks[other], material.Radius + materials[other].Radius)) ||
                    Enumerable.Range(0, position).Any(other => !CompatiblePhase(track, candidates[other],
                        material.Radius + materials[group[other]].Radius)))
                    return false;
                candidates[position] = track;
            }
            var samples = candidates.Select(track => track.StartSample).Order().ToArray();
            var gap = SampleCount / (double)group.Length;
            for (var position = 0; position < samples.Length; position++)
            {
                var next = position + 1 < samples.Length ? samples[position + 1] : samples[0] + SampleCount;
                if (Math.Abs(next - samples[position] - gap) > 1) return false;
            }
            for (var position = 0; position < group.Length; position++) tracks[group[position]] = candidates[position];
            return true;
        }

        IEnumerable<Path> AvailableHostPaths(int index)
        {
            var hosts = materials[index].Hosts;
            var paths = fittingHostPaths[index];
            if (hosts.Count is < 2 or > 3) return paths;
            var chosen = sharedGroups[HostSet.From(hosts)].Select(other => tracks[other].Orbit)
                .FirstOrDefault(path => path?.HostCount == hosts.Count);
            return chosen is null ? paths : paths.Where(path => path == chosen);
        }

        bool TryPlaceGroup(int[] group, int[] outside, Path path)
        {
            if (group.Length > 1 && (path.HostCount >= 2 || path.HostCount == 1 && !hasMixedHostSets))
                return AssignSharedPhases(group, outside, path);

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

        bool AssignSharedPhases(int[] group, int[] outside, Path path)
        {
            var candidates = group
                .Select(index => (Index: index, Phases: FitsMaterial(path, index)
                    ? GetCandidatePhases(index, path, outside).ToArray() : []))
                .OrderBy(item => item.Phases.Length).ToArray();
            var previous = candidates.Select(item => tracks[item.Index]).ToArray();
            var budget = new SearchBudget(512);
            return PlaceNext(0);

            bool PlaceNext(int position)
            {
                if (position == candidates.Length) return true;
                cancellationToken.ThrowIfCancellationRequested();
                var (index, phases) = candidates[position];
                var orderedPhases = position == 0 || hasMixedHostSets ? phases : phases.OrderBy(SpacingError).ToArray();
                foreach (var phase in orderedPhases)
                {
                    if (!budget.TrySpend()) break;
                    if (candidates.Take(position).Any(item => !CompatiblePhase(phase, tracks[item.Index],
                        materials[index].Radius + materials[item.Index].Radius))) continue;
                    tracks[index] = phase;
                    if (PlaceNext(position + 1)) return true;
                }
                tracks[index] = previous[position];
                return false;

                double SpacingError(Track phase)
                {
                    var slotSize = SampleCount / (double)candidates.Length;
                    var phaseSlots = (phase.StartSample - tracks[candidates[0].Index].StartSample) / slotSize;
                    return Math.Abs(phaseSlots - Math.Round(phaseSlots));
                }
            }
        }

        bool TryPlaceWithMovingNeighbors(int[] group, int[] outside, Path path, SearchBudget remaining, int phasesPerShape)
        {
            if (group.Any(index => !FitsMaterial(path, index))) return false;

            var moving = outside.Where(index => tracks[index].IsMoving).ToList();
            var parked = outside.Where(index => !tracks[index].IsMoving)
                .OrderByDescending(index => materials[index].Hosts.Count).ToArray();
            if (parked.Any(index => !freeToDepart[index] && group.Any(other =>
                    !ClearsParked(path, index, materials[index].Radius + materials[other].Radius)))) return false;
            // Limit the backtracking per shape before trying a different shape or
            // a smaller group. This also bounds failed searches on compact views.
            var attemptsLeft = path.HostCount == 1 ? 240 : group.Length > 1
                ? (hasIntersectingSharedTracks ? 320 : 120)
                : (hasIntersectingSharedTracks ? 150 : 80);
            var candidateLimit = hasIntersectingSharedTracks ? 80 : 20;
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
                        paths = new CachedCandidates<Path>((hasMixedHostSets || material.Hosts.Count == 0
                                ? NeighborPaths(material) : Enumerable.Empty<Path>())
                            .Where(alternative => FitsMaterial(alternative, index)));
                        neighborPaths.Add(index, paths);
                    }
                    return TryAlternatives(index, AvailableHostPaths(index).Concat(paths.Enumerate()), group.Length);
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
                    foreach (var candidate in GetCandidatePhases(index, alternative, moving, search).Take(candidateLimit))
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
            if (first.Orbit != second.Orbit || first.Revolutions != second.Revolutions || first.Direction != second.Direction)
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
                result = PhasesStayApart(path, separation, clearance);
                sharedPhaseClearance.Add(key, result);
            }
            return result;
        }

        IEnumerable<Track> GetApproachCandidates(int index, Path path)
        {
            var material = materials[index];
            var minuteRevolutions = (int)Math.Round(period / TrefoilPeriodSeconds);
            var regularRevolutions = Math.Max(1, (int)(period * OrbitSpeed / path.Length));
            IEnumerable<(int Revolutions, int Direction)> schedules =
                path.IsTrefoil || !hasMixedHostSets && path.HostCount > 0
                    ? [(minuteRevolutions, 1)] : [(regularRevolutions, 1)];
            if (path.HostCount == 2 && hasIntersectingSharedTracks && minuteRevolutions > 0)
            {
                // Prefer the regular speed. The intermediate counts and the
                // trefoil's one-minute lap offer alternative crossing times.
                var lapCounts = new[] { regularRevolutions, 2, 3, 4, minuteRevolutions }.Distinct().ToArray();
                schedules = new[] { 1, -1 }.SelectMany(direction => lapCounts.Select(laps => (laps, direction)));
            }
            foreach (var (revolutions, direction) in schedules)
            {
                var phaseAtRest = -(EntrySeconds - StartSeconds / 2) * revolutions * direction / period;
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
                    var candidate = new Track(material.Rest, path, sample, period, revolutions, offset, Direction: direction);
                    var entry = Enumerable.Range(0, EntrySteps + 1)
                        .Select(index => candidate.PositionAt(EntrySeconds * index / EntrySteps)).ToArray();
                    candidate = candidate with { Entry = entry };
                    if (FitsApproach(candidate, material, obstacles)) yield return candidate;
                }
            }
        }
    }

    internal static Track[]? DockSharedPair(IReadOnlyList<Material> group, IReadOnlyList<Body> hosts,
        IReadOnlyList<Body> obstacles)
    {
        var radius = group.Max(material => material.Radius);
        var envelope = group[0] with { Radius = radius, Bounds = group.Select(material => material.Bounds).Aggregate(Rect.Intersect) };
        var firstSlotCount = group.Count | 1;
        foreach (var path in DoublePaths(hosts, radius, null))
        {
            if (!Fits(path, envelope, obstacles)) continue;
            var separationFits = new Dictionary<int, bool>();
            for (var slots = firstSlotCount; slots <= firstSlotCount + 8; slots += 2)
            {
                // Opposite phases would reach the crossing together on symmetric lobes.
                // Start with an odd slot count, leaving a gap if the group size is even.
                var phases = Enumerable.Range(0, group.Count)
                    .Select(index => (int)Math.Round((index * slots / group.Count) * (double)SampleCount / slots))
                    .ToArray();
                var safe = true;
                for (var i = 1; i < phases.Length && safe; i++)
                    for (var j = 0; j < i && safe; j++)
                    {
                        var difference = phases[i] - phases[j];
                        var gap = Math.Min(difference, SampleCount - difference);
                        if (!separationFits.TryGetValue(gap, out safe))
                            separationFits.Add(gap, safe = PhasesStayApart(path, gap, 2 * radius));
                    }
                if (!safe) continue;

                return phases.Select(phase =>
                {
                    var rest = path.PositionAtTurn(phase / (double)SampleCount - CircleEntryTurns);
                    var track = new Track(rest, path, phase, TrefoilPeriodSeconds);
                    return track with { Entry = Enumerable.Range(0, EntrySteps + 1)
                        .Select(step => track.PositionAt(EntrySeconds * step / EntrySteps)).ToArray() };
                }).ToArray();
            }
        }
        return null;
    }

    private static bool PhasesStayApart(Path path, int separation, double clearance)
    {
        var points = path.Samples;
        var padded = clearance + 2 * path.SampleError;
        var squared = padded * padded;
        return Enumerable.Range(0, SampleCount).All(sample =>
            (points[sample] - points[(sample + separation) % SampleCount]).LengthSquared >= squared);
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

    private static IEnumerable<Path> HostPaths(IReadOnlyList<Body> hosts, double radius,
        IReadOnlyList<Body>[]? satellites = null, bool preferCircle = false)
    {
        if (hosts.Count == 1)
        {
            var clearances = new[] { radius + 12, radius + 7, radius + 3, radius + 20, radius + 30 }.AsEnumerable();
            if (preferCircle) clearances = clearances.Prepend(CircleClearance).Distinct();
            foreach (var clearance in clearances)
                yield return new Path(hosts[0].Center, hosts[0].Radius + clearance, 1, hostCount: 1);
            yield break;
        }

        var shared = hosts.Count == 2 ? DoublePaths(hosts, radius, satellites) : TrefoilPaths(hosts, radius, satellites);
        foreach (var path in shared) yield return path;
    }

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
            var from = firstPoints[(first.StartSample + (SampleCount + sample * first.Direction) * first.Revolutions) % SampleCount];
            var to = secondPoints[(second.StartSample + (SampleCount + sample * second.Direction) * second.Revolutions) % SampleCount];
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
