using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace InviteMe.UnitTests;

public sealed class ReceptionFoundationTests
{
    private static InviteMeDbContext Context() => new(new DbContextOptionsBuilder<InviteMeDbContext>()
        .UseNpgsql("Host=localhost;Database=model_only;Username=unused;Password=unused").Options);

    [Fact]
    public void ReceptionCreationValidatesInputsAndDeletionIsOneWay()
    {
        var wedding = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var reception = WeddingReception.Create(wedding, "  Tiệc ở quê  ", now);
        Assert.Equal((wedding, "Tiệc ở quê", WeddingReceptionStatus.ACTIVE), (reception.WeddingId, reception.Name, reception.Status));
        Assert.Equal("Tiệc ở quê", reception.EffectiveInvitationTitle);
        reception.Configure(now.AddDays(5), now.AddDays(5).AddHours(3), "UTC", "Đà Nẵng", null, null, 250, now,
            invitationTitle: "  Lễ Vu Quy  ", updateInvitationTitle: true,
            welcomeAt: now.AddDays(5).AddMinutes(-30), updateWelcomeAt: true,
            mapUrl: "https://maps.example.test/da-nang", updateMapUrl: true);
        Assert.Equal("Lễ Vu Quy", reception.EffectiveInvitationTitle);
        Assert.Equal("https://maps.example.test/da-nang", reception.MapUrl);
        reception.BeginDeletion(now);
        Assert.Equal(WeddingReceptionStatus.DELETING, reception.Status);
        Assert.Throws<InvalidOperationException>(() => reception.Configure(null, null, "UTC", null, null, null, null, now));
        Assert.Throws<InvalidOperationException>(() => reception.BeginDeletion(now));
        Assert.Throws<ArgumentException>(() => WeddingReception.Create(wedding, "   ", now));
        Assert.Throws<ArgumentException>(() => WeddingReception.Create(wedding, new string('A', 121), now));
        Assert.Throws<ArgumentException>(() => WeddingReception.Create(Guid.Empty, "Tiệc nhà trai", now));
    }

    [Fact]
    public void ReceptionInformationIsIndependentAndValidatesBeforeMutating()
    {
        var now = DateTimeOffset.UtcNow; var wedding = Guid.NewGuid();
        var groom = WeddingReception.Create(wedding, "Tiệc ở quê", now);
        var bride = WeddingReception.Create(wedding, "Tiệc bạn bè", now);
        var settings = WeddingSettings.Create(wedding); settings.SetMainEvent(now, "Shared venue", "Shared address");
        groom.Configure(now.AddDays(10), now.AddDays(10).AddHours(2), "UTC", "Groom venue", "Address", now.AddDays(9), 100, now);
        Assert.Equal(("Shared venue", now), (settings.VenueName, settings.MainEventAt));
        Assert.Null(bride.StartsAt); Assert.Null(bride.MaxCapacity); Assert.Equal(1, bride.Version);
        var version = groom.Version;
        Assert.Throws<ArgumentException>(() => groom.Configure(now, now.AddHours(-1), "UTC", "Changed", null, now, 100, now));
        Assert.Throws<ArgumentException>(() => groom.Configure(now, null, "UTC", null, null, now.AddDays(1), 100, now));
        Assert.Throws<ArgumentException>(() => groom.Configure(now, null, "UTC", null, null, null, 100, now, welcomeAt: now.AddMinutes(15), updateWelcomeAt: true));
        Assert.Throws<ArgumentException>(() => groom.Configure(now, null, "UTC", null, null, null, 100, now, mapUrl: "javascript:alert(1)", updateMapUrl: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => groom.Configure(now, null, "UTC", null, null, now, 0, now));
        Assert.Equal(version, groom.Version); Assert.Equal("Groom venue", groom.VenueName);
    }

    [Fact]
    public void DraftEditsAndReceptionEditsDoNotAlterAnotherPublication()
    {
        var wedding = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var reception = WeddingReception.Create(wedding, "Tiệc ở quê", now);
        var first = new ReceptionInvitationDesign { WeddingId = wedding, ReceptionId = reception.Id };
        var second = new ReceptionInvitationDesign { WeddingId = wedding, ReceptionId = Guid.NewGuid() };
        Assert.Throws<InvalidOperationException>(() => first.Publish("{}", Guid.NewGuid(), now));
        first.SaveDraft("{\"nodes\":{}}"); first.Publish("{\"document\":{}}", Guid.NewGuid(), now);
        var snapshot = first.PublishedSnapshotJson; var version = first.Version;
        reception.Configure(now.AddDays(1), null, "UTC", "New venue", null, now, 20, now);
        Assert.Equal(version, first.Version); Assert.Equal(snapshot, first.PublishedSnapshotJson);
        second.SaveDraft(first.DraftDocumentJson!); // Copy is draft-only, with its own version.
        Assert.Equal(InvitationPublicationStatus.DRAFT, second.Status); Assert.Null(second.PublishedSnapshotJson);
        first.SaveDraft("{\"nodes\":{\"changed\":true}}");
        Assert.Equal(snapshot, first.PublishedSnapshotJson); Assert.Equal(InvitationPublicationStatus.PUBLISHED, first.Status);
    }

    [Fact]
    public void ExpansionKeepsLegacySingletonKeysAndOptionalTenantOwnership()
    {
        using var db = Context();
        var seatingEntity = db.Model.FindEntityType(typeof(SeatingPlan))!;
        Assert.Equal("Id", Assert.Single(seatingEntity.FindPrimaryKey()!.Properties).Name);
        Assert.True(seatingEntity.FindProperty("ReceptionId")!.IsNullable);
        var seatingReceptionFk = Assert.Single(seatingEntity.GetForeignKeys(), f => f.PrincipalEntityType.ClrType == typeof(WeddingReception));
        Assert.Equal(new[] { "WeddingId", "ReceptionId" }, seatingReceptionFk.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, seatingReceptionFk.DeleteBehavior);

        Assert.DoesNotContain(db.Model.GetEntityTypes(), entity => entity.GetTableName() == "wedding_rsvp_settings");
        foreach (var type in new[] { typeof(InvitationDraft), typeof(InvitationWordingSettings) })
        {
            var entity = db.Model.FindEntityType(type)!;
            Assert.Equal("WeddingId", Assert.Single(entity.FindPrimaryKey()!.Properties).Name);
            Assert.True(entity.FindProperty("ReceptionId")!.IsNullable);
            var receptionFk = Assert.Single(entity.GetForeignKeys(), f => f.PrincipalEntityType.ClrType == typeof(WeddingReception));
            Assert.Equal(new[] { "WeddingId", "ReceptionId" }, receptionFk.Properties.Select(p => p.Name));
            Assert.Equal(DeleteBehavior.Restrict, receptionFk.DeleteBehavior);
        }
        Assert.True(db.Model.FindEntityType(typeof(ReceptionInvitation))!.FindProperty("ReceptionId")!.IsShadowProperty());
        foreach (var type in new[] { typeof(ReceptionDeletionOperation), typeof(InvitationDeliveryConsumption), typeof(RetiredGiftReference), typeof(RevokedInvitationToken) })
            Assert.DoesNotContain(db.Model.FindEntityType(type)!.GetForeignKeys(), f =>
                f.PrincipalEntityType.ClrType == typeof(WeddingReception) || f.PrincipalEntityType.ClrType == typeof(ReceptionInvitation));
    }

    [Fact]
    public void PhaseOneMigrationOnlyAddsTablesNullableColumnsIndexesAndForeignKeys()
    {
        using var db = Context(); var migrations = db.GetService<IMigrationsAssembly>();
        var info = migrations.Migrations.Single(x => x.Key.EndsWith("_ExpandReceptionFoundation", StringComparison.Ordinal)).Value;
        var migration = migrations.CreateMigration(info, db.Database.ProviderName!);
        Assert.NotEmpty(migration.UpOperations);
        Assert.All(migration.UpOperations, op => Assert.True(op is CreateTableOperation or AddColumnOperation or CreateIndexOperation or AddForeignKeyOperation,
            $"Unexpected non-additive operation: {op.GetType().Name}"));
        Assert.All(migration.UpOperations.OfType<AddColumnOperation>(), c => Assert.True(c.IsNullable, $"{c.Table}.{c.Name} must remain optional"));
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
