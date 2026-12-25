using InviteMe.Domain.Invitations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class PrintCardTemplateConfiguration : IEntityTypeConfiguration<PrintCardTemplate>
{
    public void Configure(EntityTypeBuilder<PrintCardTemplate> builder)
    {
        builder.ToTable("print_card_templates", table => table.HasCheckConstraint("ck_print_card_template_published",
            "(\"PublishedJson\" IS NULL) = (\"PublishedAt\" IS NULL) AND (NOT \"IsVisible\" OR \"PublishedJson\" IS NOT NULL)"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Name).IsRequired().HasMaxLength(150);
        builder.Property(x => x.PublishedName).HasMaxLength(150);
        builder.Property(x => x.Slug).IsRequired().HasMaxLength(160);
        builder.HasIndex(x => x.Slug).IsUnique().HasDatabaseName("uq_print_card_templates_slug");
        builder.Property(x => x.DraftJson).IsRequired().HasColumnType("jsonb");
        builder.Property(x => x.PublishedJson).HasColumnType("jsonb");
        builder.Property(x => x.Version).IsConcurrencyToken();
    }
}
