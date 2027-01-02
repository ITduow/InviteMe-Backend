using InviteMe.Application.Common.Errors;
using InviteMe.Domain.Guests;

namespace InviteMe.Application.Features.Seating.Planning;

public sealed record ArrangeSeating(int ExpectedVersion, string? SourceFingerprint = null, string? AlgorithmVersion = null, bool AllowCrossGroupFill = false);
public sealed record UnarrangedParty(Guid ReceptionInvitationId, IReadOnlyList<Guid> GuestIds, string Code);
public sealed record SeatingArrangementPreview(int SourceVersion, string SourceFingerprint, string AlgorithmVersion,
    IReadOnlyList<PlanningAssignmentDto> Assignments, int NewlyAssignedCount, int PreservedCount,
    IReadOnlyList<UnarrangedParty> Unassigned, IReadOnlyList<string> Warnings,
    IReadOnlyList<PlanningAssignmentDto> ReleasedAssignments);

// Keep the occupied seats of eligible guests and fit whole parties into existing tables.
// The bounded search improves a deterministic greedy baseline; it never adds or moves tables.
public static class SeatingArranger
{
    public const string AlgorithmVersion = "existing-party-pack-v3";
    private sealed record Party(Guid Id, GuestGroupKind Group, string Side, string GroupKey, PlanningSeatingPlace[] Pending, Guid? PinnedTable);

    public static SeatingArrangementPreview Preview(PlanningSeatingDto source, ArrangeSeating input, int nodeLimit = 100000)
    {
        if (source.Version != input.ExpectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Refresh seating data.");
        if (source.Tables.Count == 0)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "NO_TABLES", "Create tables first.");
        var guests = source.Guests.ToDictionary(g => g.Id);
        var places = source.Places.ToDictionary(p => p.Id);
        var declined = source.Places.Where(p => !p.IsCheckedIn && (p.IsDeclined || p.Person?.AttendanceStatus == "DECLINED"))
            .Select(p => p.Id).ToHashSet();
        var released = source.Assignments.Where(a => declined.Contains(a.GuestId)).OrderBy(a => a.GuestId).ToArray();
        var preserved = source.Assignments.Where(a => !declined.Contains(a.GuestId)).ToArray();
        var fixedPlaces = preserved.Select(a => a.GuestId).ToHashSet();
        var priority = source.PositionPriority ?? SeatingPlanner.DefaultPositionPriority;
        var ranks = priority.Select((group, rank) => (group, rank)).ToDictionary(x => x.group, x => x.rank);
        var mode = source.CanvasLayout?.ReceptionMode;
        var useSavedGrouping = mode is not null;
        var singleHall = mode is "BRIDE" or "GROOM";
        var mainTables = source.Tables.Where(t => !t.IsReserve && t.Side is "BRIDE" or "GROOM" && t.Row.HasValue && t.Column.HasValue)
            .OrderBy(t => t.Row)
            .ThenBy(t => !singleHall && t.Side == "BRIDE" ? source.BrideTablesPerRow - t.Column : t.Column - 1)
            .ThenBy(t => t.Side, StringComparer.Ordinal).ThenBy(t => t.Id).ToArray();
        var openReserveTables = input.AllowCrossGroupFill
            ? source.Tables.Where(t => t.IsReserve && t.ReserveOpenedAt.HasValue)
                .OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Id).ToArray()
            : [];
        var tables = mainTables.Concat(openReserveTables).ToArray();
        var mainCount = mainTables.Length;
        var hasBothSides = mainTables.Any(t => t.Side == "BRIDE") && mainTables.Any(t => t.Side == "GROOM");
        string Key(Guid guestId) => places.TryGetValue(guestId, out var place) && guests.TryGetValue(place.ReceptionInvitationId, out var guest)
            ? useSavedGrouping
                ? $"{guest.Side}:{guest.Group}"
                : guest.Group == GuestGroupKind.OTHER
                ? $"unknown:{guest.Id}"
                : hasBothSides && guest.Side is "BRIDE" or "GROOM"
                    ? $"{guest.Side}:{guest.Group}"
                    : guest.Group.ToString()
            : $"unknown:{guestId}";
        var occupiedByTable = preserved.ToLookup(a => a.TableId);
        var arrivalByTable = (source.ArrivalSeats ?? []).ToLookup(a => a.TableId);
        var originalByTable = source.Assignments.ToLookup(a => a.TableId);
        var used = tables.Select(t => occupiedByTable[t.Id].Count() + arrivalByTable[t.Id].Count()).ToArray();
        var groups = tables.Select(t => occupiedByTable[t.Id].Select(a => Key(a.GuestId))
            .GroupBy(key => key).ToDictionary(g => g.Key, g => g.Count())).ToArray();
        // A table emptied by this proposal still carries its original cohort during the search.
        var originalGroups = tables.Select(t => originalByTable[t.Id].Select(a => Key(a.GuestId)).Distinct().ToArray()).ToArray();
        var occupiedByParty = preserved.Where(a => places.ContainsKey(a.GuestId)).ToLookup(a => places[a.GuestId].ReceptionInvitationId);
        var rejected = new List<UnarrangedParty>();
        var parties = new List<Party>();
        foreach (var all in source.Places.GroupBy(p => p.ReceptionInvitationId).OrderBy(g => g.Key))
        {
            var pending = all.Where(p => !declined.Contains(p.Id) && !fixedPlaces.Contains(p.Id) && (p.IsCheckedIn || !p.SeatReleased)).OrderBy(p => p.Position).ThenBy(p => p.Id).ToArray();
            if (pending.Length == 0) continue;
            var guest = guests[all.Key];
            var pinned = occupiedByParty[all.Key].Select(a => a.TableId).Distinct().ToArray();
            var code = pinned.Length > 1 ? "PARTY_ALREADY_SPLIT" : null;
            if (code is not null) { rejected.Add(new(all.Key, pending.Select(p => p.Id).ToArray(), code)); continue; }
            parties.Add(new(all.Key, guest.Group, guest.Side, Key(pending[0].Id), pending, pinned.Length == 1 ? pinned[0] : null));
        }
        var ordered = parties.OrderByDescending(p => p.PinnedTable.HasValue).ThenBy(p => ranks[p.Group]).ThenByDescending(p => p.Pending.Length)
            .ThenBy(p => p.GroupKey, StringComparer.Ordinal).ThenBy(p => p.Id).ToArray();
        var choices = Enumerable.Repeat(-1, ordered.Length).ToArray();
        var sideMismatches = 0;
        int SideMismatch(int index, Party party) => !singleHall && hasBothSides && party.Side is "BRIDE" or "GROOM" && tables[index].Side != party.Side ? 1 : 0;
        bool MatchesSavedGrouping(int index, Party party)
        {
            var table = tables[index];
            if (!singleHall && party.Side is "BRIDE" or "GROOM" && table.Side != party.Side) return false;
            if (groups[index].Count > 0) return groups[index].Count == 1 && groups[index].ContainsKey(party.GroupKey);
            if (originalGroups[index].Length == 1) return originalGroups[index][0] == party.GroupKey;
            return table.Group is null || table.Group == party.Group;
        }
        int Penalty() => groups.Sum(g => Math.Max(0, g.Count - 1)) + sideMismatches;
        int[] Candidates(Party party) => Enumerable.Range(0, mainCount)
            .Where(i => (party.PinnedTable is null || tables[i].Id == party.PinnedTable)
                && tables[i].Capacity - used[i] >= party.Pending.Length
                && (!useSavedGrouping || MatchesSavedGrouping(i, party)))
            .OrderBy(i => SideMismatch(i, party))
            .ThenBy(i => groups[i].Count == 0 || groups[i].ContainsKey(party.GroupKey) ? 0 : 1)
            .ThenBy(i => tables[i].Capacity - used[i]).ThenBy(i => i).ToArray();
        void Add(int index, Party party) { used[index] += party.Pending.Length; groups[index][party.GroupKey] = groups[index].GetValueOrDefault(party.GroupKey) + 1; sideMismatches += SideMismatch(index, party); }
        void Remove(int index, Party party) { used[index] -= party.Pending.Length; if (--groups[index][party.GroupKey] == 0) groups[index].Remove(party.GroupKey); sideMismatches -= SideMismatch(index, party); }
        var placed = 0;
        for (var p = 0; p < ordered.Length; p++)
        {
            var candidate = Candidates(ordered[p]).FirstOrDefault(-1);
            if (candidate < 0) continue;
            choices[p] = candidate; Add(candidate, ordered[p]); placed += ordered[p].Pending.Length;
        }
        var best = choices.ToArray(); var bestPlaced = placed; var bestPenalty = Penalty();
        for (var p = 0; p < ordered.Length; p++) if (choices[p] >= 0) Remove(choices[p], ordered[p]);
        Array.Fill(choices, -1);
        var remaining = new int[ordered.Length + 1];
        for (var p = ordered.Length - 1; p >= 0; p--) remaining[p] = remaining[p + 1] + ordered[p].Pending.Length;
        var nodes = 0; var limited = false;
        void Search(int p, int seated)
        {
            if (++nodes > nodeLimit) { limited = true; return; }
            if (seated + remaining[p] < bestPlaced || (seated + remaining[p] == bestPlaced && Penalty() > bestPenalty)) return;
            if (p == ordered.Length)
            {
                var penalty = Penalty();
                if (seated > bestPlaced || seated == bestPlaced && penalty < bestPenalty)
                { best = choices.ToArray(); bestPlaced = seated; bestPenalty = penalty; }
                return;
            }
            foreach (var i in Candidates(ordered[p]))
            {
                choices[p] = i; Add(i, ordered[p]); Search(p + 1, seated + ordered[p].Pending.Length); Remove(i, ordered[p]);
                if (limited) break;
            }
            choices[p] = -1;
            if (!limited) Search(p + 1, seated);
        }
        if (bestPlaced != remaining[0] || bestPenalty > 0) Search(0, 0);
        if (input.AllowCrossGroupFill && bestPlaced < remaining[0])
        {
            // Replay strict pass placements into used/groups, then greedily fill remaining parties
            // (including walk-ins and cross-group companions) into freed main-table seats first,
            // falling back to opened reserve tables.
            for (var p = 0; p < ordered.Length; p++)
                if (best[p] >= 0) Add(best[p], ordered[p]);
            for (var p = 0; p < ordered.Length; p++)
            {
                if (best[p] >= 0) continue;
                var party = ordered[p];
                var candidate = Enumerable.Range(0, tables.Length)
                    .Where(i => (party.PinnedTable is null || tables[i].Id == party.PinnedTable)
                        && tables[i].Capacity - used[i] >= party.Pending.Length)
                    .OrderBy(i => tables[i].IsReserve ? 1 : 0)
                    .ThenBy(i => SideMismatch(i, party))
                    .ThenBy(i => groups[i].Count == 0 || groups[i].ContainsKey(party.GroupKey) ? 0 : 1)
                    .ThenBy(i => groups[i].Count)
                    .ThenBy(i => tables[i].Capacity - used[i] - party.Pending.Length)
                    .ThenBy(i => i)
                    .FirstOrDefault(-1);
                if (candidate < 0) continue;
                best[p] = candidate;
                Add(candidate, party);
                bestPlaced += party.Pending.Length;
            }
        }
        var assignments = preserved.ToList();
        for (var p = 0; p < ordered.Length; p++)
        {
            var party = ordered[p];
            if (best[p] < 0) { rejected.Add(new(party.Id, party.Pending.Select(x => x.Id).ToArray(), "NO_TABLE_FITS")); continue; }
            var table = tables[best[p]];
            var occupied = assignments.Where(a => a.TableId == table.Id).Select(a => a.SeatNumber)
                .Concat(arrivalByTable[table.Id].Select(a => a.SeatNumber))
                .ToHashSet();
            var seats = Enumerable.Range(1, table.Capacity).Where(n => !occupied.Contains(n)).ToArray();
            assignments.AddRange(party.Pending.Select((place, i) => new PlanningAssignmentDto(place.Id, table.Id, seats[i])));
        }
        var warnings = new List<string>();
        if (source.Tables.Any(t => t.Side is null || t.Row is null || t.Column is null)) warnings.Add("TABLES_NEED_POSITIONS");
        if (limited) warnings.Add("SEARCH_LIMIT_REACHED");
        return new(source.Version, SeatingSnapshot.Fingerprint(source), AlgorithmVersion, assignments.OrderBy(a => a.GuestId).ToArray(),
            bestPlaced, preserved.Length, rejected.OrderBy(p => p.ReceptionInvitationId).ToArray(), warnings, released);
    }
}
