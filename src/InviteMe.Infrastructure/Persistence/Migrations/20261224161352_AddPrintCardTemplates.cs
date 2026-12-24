using System;
using System.IO;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintCardTemplates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "print_card_templates",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Slug = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    DraftJson = table.Column<string>(type: "jsonb", nullable: false),
                    PublishedName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    PublishedJson = table.Column<string>(type: "jsonb", nullable: true),
                    PublishedVersion = table.Column<int>(type: "integer", nullable: false),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HasUnpublishedChanges = table.Column<bool>(type: "boolean", nullable: false),
                    IsVisible = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_print_card_templates", x => x.Id);
                    table.CheckConstraint("ck_print_card_template_published", "(\"PublishedJson\" IS NULL) = (\"PublishedAt\" IS NULL) AND (NOT \"IsVisible\" OR \"PublishedJson\" IS NOT NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "uq_print_card_templates_slug",
                schema: "inviteme",
                table: "print_card_templates",
                column: "Slug",
                unique: true);

            using var stream = typeof(AddPrintCardTemplates).Assembly.GetManifestResourceStream("InviteMe.PrintCardTemplateSeed.json")
                ?? throw new InvalidOperationException("Paper card template seed is missing.");
            using var reader = new StreamReader(stream);
            using var seed = JsonDocument.Parse(reader.ReadToEnd());
            foreach (var item in seed.RootElement.EnumerateArray())
            {
                static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);
                var name = Quote(item.GetProperty("name").GetString()!);
                var slug = Quote(item.GetProperty("slug").GetString()!);
                var layouts = Quote(item.GetProperty("layouts").GetRawText());
                migrationBuilder.Sql($"""
                    INSERT INTO inviteme.print_card_templates
                        ("Id", "Name", "Slug", "DraftJson", "PublishedName", "PublishedJson", "PublishedVersion", "PublishedAt",
                         "HasUnpublishedChanges", "IsVisible", "Version", "UpdatedAt")
                    VALUES (gen_random_uuid(), '{name}', '{slug}', '{layouts}'::jsonb, '{name}', '{layouts}'::jsonb, 1, NOW(),
                            FALSE, TRUE, 1, NOW());
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "print_card_templates",
                schema: "inviteme");
        }
    }
}
