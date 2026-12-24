using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Invitations.PrintDesigns;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Invitations;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class PrintTemplateStore(InviteMeDbContext db, TimeProvider clock) : IPrintTemplateStore
{
    public async Task<IReadOnlyList<PublicPrintTemplateDto>> ListPublishedAsync(string cardType, string size, CancellationToken ct)
    {
        var rows = await db.Set<PrintCardTemplate>().AsNoTracking().Where(x => x.IsVisible && x.PublishedJson != null)
            .OrderBy(x => x.PublishedName).ThenBy(x => x.Id)
            .Select(x => new { x.Id, Name = x.PublishedName ?? x.Name, x.Slug, Json = x.PublishedJson! }).ToListAsync(ct);
        return rows.SelectMany(row => Layouts(row.Json).Where(layout => Is(layout, cardType, size))
            .Select(layout => new PublicPrintTemplateDto(row.Id, row.Name, row.Slug, layout))).ToList();
    }

    public async Task<IReadOnlyList<PrintTemplateSummaryDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.Set<PrintCardTemplate>().AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        return rows.Select(row =>
        {
            var layouts = Layouts(row.DraftJson);
            return new PrintTemplateSummaryDto(row.Id, row.Name, row.Slug, row.IsVisible, row.PublishedVersion,
                row.HasUnpublishedChanges, layouts.Count, layouts.Count > 0 ? layouts[0] : null, row.UpdatedAt);
        }).ToList();
    }

    public async Task<PrintTemplateDto> GetAsync(Guid id, CancellationToken ct) =>
        Describe(await db.Set<PrintCardTemplate>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing());

    public async Task<PrintTemplateDto> CreateAsync(string name, string slug, IReadOnlyList<PrintCardDocument> layouts, Guid actorId, CancellationToken ct)
    {
        var row = PrintCardTemplate.Create(name, slug, Serialize(layouts), clock.GetUtcNow());
        db.Add(row);
        Audit(actorId, row, "PRINT_TEMPLATE_CREATED");
        await db.SaveChangesAsync(ct);
        return Describe(row);
    }

    public async Task<PrintTemplateDto> SaveAsync(Guid id, string name, IReadOnlyList<PrintCardDocument> layouts, int expectedVersion, Guid actorId, CancellationToken ct)
    {
        var row = await Find(id, ct);
        if (row.Version != expectedVersion) throw Conflict();
        var saved = Layouts(row.DraftJson).Select(layout => PrintCardDocument.Read(layout.GetRawText()))
            .Where(old => layouts.All(layout => layout.CardType != old.CardType || layout.Size != old.Size)).Concat(layouts);
        row.Update(name, Serialize(saved), clock.GetUtcNow());
        Audit(actorId, row, "PRINT_TEMPLATE_UPDATED");
        return await Commit(row, ct);
    }

    public async Task<PrintTemplateDto> PublishAsync(Guid id, Guid actorId, CancellationToken ct)
    {
        var row = await Find(id, ct);
        var broken = Layouts(row.DraftJson).Select(layout => PrintCardDocument.Read(layout.GetRawText()))
            .Select(layout => (layout.CardType, layout.Size, Issues: layout.BlockingIssues())).FirstOrDefault(x => x.Issues.Count > 0);
        if (broken.Issues is { Count: > 0 })
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "PRINT_TEMPLATE_HAS_ISSUES",
                $"Khổ {broken.Size} ({broken.CardType}) còn lỗi cần sửa: {string.Join(", ", broken.Issues)}");
        row.Publish(clock.GetUtcNow());
        Audit(actorId, row, "PRINT_TEMPLATE_PUBLISHED");
        return await Commit(row, ct);
    }

    public async Task<PrintTemplateDto> SetVisibleAsync(Guid id, bool visible, Guid actorId, CancellationToken ct)
    {
        var row = await Find(id, ct);
        if (row.IsVisible == visible) return Describe(row);
        if (visible && row.PublishedJson is null)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "PRINT_TEMPLATE_NOT_PUBLISHED", "Xuất bản mẫu trước khi hiện.");
        row.SetVisible(visible, clock.GetUtcNow());
        Audit(actorId, row, "PRINT_TEMPLATE_VISIBILITY_CHANGED");
        return await Commit(row, ct);
    }

    private async Task<PrintCardTemplate> Find(Guid id, CancellationToken ct) =>
        await db.Set<PrintCardTemplate>().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing();

    private async Task<PrintTemplateDto> Commit(PrintCardTemplate row, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
        return Describe(row);
    }

    private void Audit(Guid actorId, PrintCardTemplate row, string action) =>
        db.AuditLogs.Add(AuditLog.ForPlatform(actorId, "print_card_templates", row.Id, action,
            JsonSerializer.Serialize(new { row.Slug, row.IsVisible, row.PublishedVersion })));

    private static PrintTemplateDto Describe(PrintCardTemplate row) => new(row.Id, row.Name, row.Slug, row.IsVisible,
        row.PublishedVersion, row.HasUnpublishedChanges, row.Version, Layouts(row.DraftJson), row.UpdatedAt);

    private static bool Is(JsonElement layout, string cardType, string size) =>
        layout.GetProperty("cardType").GetString() == cardType && layout.GetProperty("size").GetString() == size;

    private static List<JsonElement> Layouts(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(x => x.Clone()).ToList();
    }

    /// <summary>Kept in the order of the format list, so the first layout and the list preview are stable.</summary>
    private static string Serialize(IEnumerable<PrintCardDocument> layouts)
    {
        var order = PrintCardFormat.All.ToList();
        return $"[{string.Join(",", layouts.OrderBy(x => order.IndexOf(order.Single(f => f.CardType == x.CardType && f.Size == x.Size))).Select(x => x.Serialize()))}]";
    }

    private static ApplicationProblemException Missing() => new(ProblemKind.NotFound, "PRINT_TEMPLATE_NOT_FOUND", "Không tìm thấy mẫu thiệp giấy.");
    private static ApplicationProblemException Conflict() => new(ProblemKind.Conflict, "PRINT_TEMPLATE_CONFLICT", "Có người khác vừa sửa mẫu này. Tải lại để xem bản mới.");
}
