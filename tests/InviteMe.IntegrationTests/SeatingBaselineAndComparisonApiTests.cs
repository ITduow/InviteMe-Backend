using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using ClosedXML.Excel;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Seating;
using static InviteMe.IntegrationTests.WalkInDeskFlowTests;

namespace InviteMe.IntegrationTests;

public sealed class SeatingBaselineAndComparisonApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task StartReceptionAutoCapturesBaselineAndComparisonTracksLiveTableMoveAndExport() =>
        Desk("baseline-auto", 30, 30, async desk =>
        {
            var t1 = await AddTable(desk, "T01", 6, "GROOM");
            var t2 = await AddTable(desk, "T02", 6, "GROOM");

            var (firstGroup, firstIds) = await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
            var (_, secondIds) = await desk.Confirm("Lê Văn Bình");

            await Change(desk, "MOVE_PLACES", t1, places: firstIds);
            await Change(desk, "MOVE_PLACES", t2, places: secondIds);

            // Before StartReception, there is no baseline yet
            var beforePlan = await Plan(desk);
            Assert.Null(beforePlan.Baseline);

            // StartReception automatically freezes the baseline snapshot
            await desk.Start();

            var afterStartPlan = await Plan(desk);
            Assert.NotNull(afterStartPlan.Baseline);
            Assert.Equal(SeatingPlanBaseline.TriggerAutoOnReceptionStart, afterStartPlan.Baseline!.Trigger);

            var baseline = await Read<SeatingBaselineDto>(await desk.Owner.GetAsync(desk.Seating + "/baseline"));
            Assert.Equal(3, baseline.Snapshot.Assignments.Count);
            Assert.Contains(baseline.Snapshot.Assignments, a => a.GuestId == firstIds[0] && a.TableId == t1);

            Assert.All(firstIds, id => Assert.Contains(baseline.Snapshot.Assignments,
                a => a.GuestId == id && a.ReceptionInvitationId == firstGroup.Id));

            // Recreate a persisted pre-P4 snapshot. Moving a single member must not move the entire party.
            var stored = await desk.Db.Set<SeatingPlanBaseline>().IgnoreQueryFilters()
                .SingleAsync(x => x.WeddingId == desk.WeddingId);
            var snapshot = stored.SnapshotJson.RootElement.Deserialize<System.Text.Json.Nodes.JsonObject>()!;
            foreach (var item in snapshot["Assignments"]!.AsArray())
            {
                var row = item!.AsObject();
                row.Remove("GuestId", out var person);
                row.Remove("ReceptionInvitationId", out var invitation);
                row["PlaceId"] = person;
                row["GuestId"] = invitation;
            }
            stored.SnapshotJson = JsonSerializer.SerializeToDocument(snapshot);
            await desk.Db.SaveChangesAsync();

            // Real-world day-of move: check in Nguyễn Văn An and move them from T01 -> T02
            await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, firstGroup, [firstIds[0]]));
            await Change(desk, "MOVE_PLACES", t2, places: [firstIds[0]]);

            // Baseline MUST remain immutable on T01
            var baselineAgain = await Read<SeatingBaselineDto>(await desk.Owner.GetAsync(desk.Seating + "/baseline"));
            Assert.Contains(baselineAgain.Snapshot.Assignments, a => a.GuestId == firstIds[0] && a.TableId == t1);

            // Comparison MUST report 1 moved, 2 stayed, adherence 66.7%
            var comparison = await Read<SeatingComparisonDto>(await desk.Owner.GetAsync(desk.Seating + "/comparison"));
            Assert.True(comparison.Summary.HasBaseline);
            Assert.Equal(3, comparison.Summary.PlannedSeatedCount);
            Assert.Equal(3, comparison.Summary.OfficialSeatedCount);
            Assert.Equal(1, comparison.Summary.MovedTableCount);
            Assert.Equal(2, comparison.Summary.StayedAtPlannedTableCount);
            Assert.Equal(66.7, comparison.Summary.AdherenceRate);

            var movedGuest = Assert.Single(comparison.Guests, g => g.GuestId == firstIds[0]);
            Assert.Equal(SeatChangeKind.MovedTable, movedGuest.ChangeKind);
            Assert.Equal("T01", movedGuest.PlannedTableName);
            Assert.Equal("T02", movedGuest.OfficialTableName);
            Assert.True(movedGuest.IsCheckedIn);

            // Excel export automatically includes 4th comparison sheet
            var exportRes = await desk.Owner.GetAsync(desk.Seating + "/export.xlsx");
            Assert.Equal(HttpStatusCode.OK, exportRes.StatusCode);
            var excelBytes = await exportRes.Content.ReadAsByteArrayAsync();
            using (var ms = new MemoryStream(excelBytes))
            using (var wb = new XLWorkbook(ms))
            {
                Assert.Contains(wb.Worksheets, ws => ws.Name == "Đối chiếu Dự kiến-Chính thức");
            }

            // Post-reception summary includes BaselineComparison
            var summary = await Read<PostReceptionSummaryDto>(await desk.Owner.GetAsync(desk.Root + "/summary"));
            Assert.NotNull(summary.SeatingAndCapacity.BaselineComparison);
            Assert.Equal(1, summary.SeatingAndCapacity.BaselineComparison!.MovedTableCount);
            Assert.Equal(2, summary.SeatingAndCapacity.BaselineComparison.StayedAtPlannedTableCount);
        });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ManualBaselineCaptureProtectsAgainstAccidentalOverwriteAndEnforcesPermissions() =>
        Desk("baseline-manual", 20, 20, async desk =>
        {
            var t1 = await AddTable(desk, "G01", 6, "BRIDE");
            var (group, ids) = await desk.Confirm("Phạm Thu Hà");
            await Change(desk, "MOVE_PLACES", t1, places: ids);

            // Viewer (no SEATING_EDIT) cannot capture baseline
            var viewerRes = await desk.Viewer.PostAsJsonAsync(desk.Seating + "/baseline", new CaptureSeatingBaseline());
            Assert.Equal(HttpStatusCode.Forbidden, viewerRes.StatusCode);

            // Owner captures manual baseline before reception starts
            var manual = await Read<SeatingBaselineDto>(
                await desk.Owner.PostAsJsonAsync(desk.Seating + "/baseline", new CaptureSeatingBaseline()));
            Assert.Equal(SeatingPlanBaseline.TriggerManual, manual.Meta.Trigger);

            // Starting reception preserves existing manual baseline (does NOT overwrite)
            await desk.Start();
            var preserved = await Read<SeatingBaselineDto>(await desk.Owner.GetAsync(desk.Seating + "/baseline"));
            Assert.Equal(SeatingPlanBaseline.TriggerManual, preserved.Meta.Trigger);

            // After a guest checks in, re-capturing without ConfirmOverwrite=true is refused
            await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, group, ids));
            await Refused(
                await desk.Owner.PostAsJsonAsync(desk.Seating + "/baseline", new CaptureSeatingBaseline(ConfirmOverwrite: false)),
                "SEATING_BASELINE_ALREADY_CAPTURED");

            // Explicit ConfirmOverwrite=true succeeds
            var overwritten = await Read<SeatingBaselineDto>(
                await desk.Owner.PostAsJsonAsync(desk.Seating + "/baseline", new CaptureSeatingBaseline(ConfirmOverwrite: true)));
            Assert.Equal(SeatingPlanBaseline.TriggerManual, overwritten.Meta.Trigger);
        });

    private static async Task<PlanningSeatingDto> Plan(DeskContext desk) =>
        (await desk.Owner.GetFromJsonAsync<PlanningSeatingDto>(desk.Seating))!;

    private static async Task<PlanningSeatingDto> Change(DeskContext desk, string action, Guid? table, Guid[]? places = null) =>
        await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(
            desk.Seating,
            new ChangePlanningSeating((await Plan(desk)).Version, action, table, GuestIds: places)));

    private static async Task<Guid> AddTable(DeskContext desk, string name, int capacity, string? side = null) =>
        (await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(
            desk.Seating,
            new ChangePlanningSeating((await Plan(desk)).Version, "CREATE_TABLE", Name: name, Capacity: capacity, Side: side)))).Tables.Single(t => t.Name == name).Id;
}
