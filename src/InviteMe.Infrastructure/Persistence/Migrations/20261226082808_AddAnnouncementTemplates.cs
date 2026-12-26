using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAnnouncementTemplates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "announcement_templates",
                schema: "inviteme",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    tagline = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    badge = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    config_json = table.Column<string>(type: "jsonb", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_announcement_templates", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "uq_announcement_templates_key",
                schema: "inviteme",
                table: "announcement_templates",
                column: "key",
                unique: true);

            migrationBuilder.Sql(
                """
                INSERT INTO inviteme.announcement_templates
                    (id, key, name, tagline, badge, status, sort_order, config_json, version, created_at, updated_at)
                VALUES
                    ('a1000000-0000-4000-8000-000000000001', 'classic-red', 'Truyền thống Son Vàng', 'Đỏ son cung đình, ép kim Song Hỷ & vòm ảnh cưới', 'Phổ biến', 'PUBLISHED', 1, '{"bgCanvas":"#6A111D","bgCanvasEnd":"#420912","surfaceCanvas":"#FFF9F0","borderCanvas":"#D4A359","accentCanvas":"#A91D29","inkCanvas":"#3A191D","mutedInkCanvas":"#7E595C","envelopeBodyBg":"#7D1623","envelopeFlapBg":"#62101B","particleColor":"#EBC882","ornamentStyle":"palace","defaultFontPreset":"classic","defaultPhotoFrame":"arch","isDark":false}'::jsonb, 1, NOW(), NOW()),
                    ('a1000000-0000-4000-8000-000000000002', 'elegant-ivory', 'Thanh lịch Kem Ngà', 'Thư pháp lãng mạn, hoa lá nét mảnh & sắc hồng phấn', 'Tinh tế', 'PUBLISHED', 2, '{"bgCanvas":"#FBF3F0","bgCanvasEnd":"#EEDCD5","surfaceCanvas":"#FFFFFF","borderCanvas":"#DFC0B6","accentCanvas":"#A65363","inkCanvas":"#3A2329","mutedInkCanvas":"#7E6068","envelopeBodyBg":"#F4E3DC","envelopeFlapBg":"#E9CFC6","particleColor":"#E8A5B4","ornamentStyle":"botanical","defaultFontPreset":"script","defaultPhotoFrame":"rounded","isDark":false}'::jsonb, 1, NOW(), NOW()),
                    ('a1000000-0000-4000-8000-000000000003', 'botanical-sage', 'Xanh Lá Xô Thơm', 'Xanh sage & kem ấm áp, thanh lịch kiểu vườn châu Âu', 'Mới', 'PUBLISHED', 3, '{"bgCanvas":"#E8EFE8","bgCanvasEnd":"#D6E2D7","surfaceCanvas":"#FCFDFB","borderCanvas":"#B7C9B8","accentCanvas":"#43614B","inkCanvas":"#243428","mutedInkCanvas":"#5E7263","envelopeBodyBg":"#DCE6DC","envelopeFlapBg":"#C9D7C9","particleColor":"#9AB39D","ornamentStyle":"sage","defaultFontPreset":"script","defaultPhotoFrame":"polaroid","isDark":false}'::jsonb, 1, NOW(), NOW()),
                    ('a1000000-0000-4000-8000-000000000004', 'midnight-gold', 'Nhung Đêm Ánh Kim', 'Xanh navy đêm sâu điểm chỉ vàng champagne sang trọng', 'Mới', 'PUBLISHED', 4, '{"bgCanvas":"#111B2E","bgCanvasEnd":"#0A101D","surfaceCanvas":"#162238","borderCanvas":"#D8B97E","accentCanvas":"#E9CB8E","inkCanvas":"#F8F3E8","mutedInkCanvas":"#C7CEDB","envelopeBodyBg":"#18253E","envelopeFlapBg":"#101A2D","particleColor":"#EBD09B","ornamentStyle":"starlight","defaultFontPreset":"classic","defaultPhotoFrame":"arch","isDark":true}'::jsonb, 1, NOW(), NOW()),
                    ('a1000000-0000-4000-8000-000000000005', 'minimal-editorial', 'Tối giản Tạp chí', 'Bố cục tạp chí cưới có Drop Cap, tinh gọn & hiện đại', 'Editorial', 'PUBLISHED', 5, '{"bgCanvas":"#F4F2EE","bgCanvasEnd":"#E8E4DC","surfaceCanvas":"#FFFFFF","borderCanvas":"#D4CFC7","accentCanvas":"#1F242B","inkCanvas":"#18181B","mutedInkCanvas":"#66645F","envelopeBodyBg":"#EAE6DF","envelopeFlapBg":"#DDD7CE","particleColor":"#C8C3BA","ornamentStyle":"editorial","defaultFontPreset":"modern","defaultPhotoFrame":"rounded","isDark":false}'::jsonb, 1, NOW(), NOW()),
                    ('a1000000-0000-4000-8000-000000000006', 'photo-story', 'Ảnh cưới Điện ảnh', 'Ảnh cưới tràn khung kèm thẻ kính mờ, hợp đăng Story', 'Story', 'PUBLISHED', 6, '{"bgCanvas":"#21191D","bgCanvasEnd":"#120D0F","surfaceCanvas":"#261D21","borderCanvas":"#E5C2B2","accentCanvas":"#F0C5B0","inkCanvas":"#FFF8F5","mutedInkCanvas":"#DECBC3","envelopeBodyBg":"#2E2328","envelopeFlapBg":"#22191D","particleColor":"#F2C7B3","ornamentStyle":"cinematic","defaultFontPreset":"script","defaultPhotoFrame":"cinematic","isDark":true}'::jsonb, 1, NOW(), NOW())
                ON CONFLICT (key) DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "announcement_templates",
                schema: "inviteme");
        }
    }
}
