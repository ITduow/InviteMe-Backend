using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class PlanningSeatingConfiguration : IEntityTypeConfiguration<SeatingPlan>,
    IEntityTypeConfiguration<SeatingTable>, IEntityTypeConfiguration<SeatAssignment>,
    IEntityTypeConfiguration<SeatingPlanBaseline>
{
    public void Configure(EntityTypeBuilder<SeatingPlan> b)
    {
        b.ToTable("seating_plans", t => t.HasCheckConstraint("ck_seating_layout_width", "\"BrideTablesPerRow\" BETWEEN 1 AND 4 AND \"GroomTablesPerRow\" BETWEEN 1 AND 4")); b.HasKey(x => x.Id);
        b.Property(x => x.CanvasLayout).HasColumnType("jsonb");
        b.PrimitiveCollection(x => x.PositionPriority).ElementType().HasConversion<string>();
        b.Property(x => x.Version).IsConcurrencyToken();
        b.Property(x => x.BrideTablesPerRow).HasDefaultValue(2);
        b.Property(x => x.GroomTablesPerRow).HasDefaultValue(2);
        b.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
    }
    public void Configure(EntityTypeBuilder<SeatingTable> b)
    {
        b.ToTable("seating_tables", t => t.HasCheckConstraint("ck_planning_table_capacity", "\"Capacity\" BETWEEN 1 AND 20"));
        b.ToTable("seating_tables", t => t.HasCheckConstraint("ck_planning_table_slot", "(\"Side\" IS NULL AND \"Row\" IS NULL AND \"Column\" IS NULL) OR (\"Side\" IS NOT NULL AND \"Side\" IN ('BRIDE','GROOM') AND \"Row\" IS NOT NULL AND \"Row\" > 0 AND \"Column\" IS NOT NULL AND \"Column\" BETWEEN 1 AND 4)"));
        b.HasKey(x => x.Id); b.Property(x => x.Name).HasMaxLength(100);
        b.Property(x => x.Side).HasMaxLength(5);
        b.HasIndex(x => x.WeddingId);
        b.HasIndex(x => new { x.WeddingId, x.Group });
        b.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
        b.Property(x => x.Group).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.EmergencyReserveReason).HasMaxLength(300);
    }
    public void Configure(EntityTypeBuilder<SeatAssignment> b)
    {
        b.ToTable("seat_assignments", t => t.HasCheckConstraint("ck_planning_seat_number", "\"SeatNumber\" BETWEEN 1 AND 20"));
        b.HasKey(x => x.PlaceId);
        b.HasIndex(x => new { x.TableId, x.SeatNumber }).IsUnique();
        b.HasOne<Guest>().WithMany().HasForeignKey(x => x.PersonGuestId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<SeatingTable>().WithMany().HasForeignKey(x => x.TableId).OnDelete(DeleteBehavior.Restrict);
    }
    public void Configure(EntityTypeBuilder<SeatingPlanBaseline> b)
    {
        b.ToTable("seating_plan_baselines", t => t.HasCheckConstraint(
            "ck_seating_baseline_trigger",
            "\"CapturedTrigger\" IN ('AUTO_ON_RECEPTION_START','MANUAL')"));
        b.HasKey(x => x.Id);
        b.Property(x => x.CapturedTrigger).IsRequired().HasMaxLength(32);
        b.Property(x => x.SnapshotJson).IsRequired().HasColumnType("jsonb");
        b.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
    }
}
