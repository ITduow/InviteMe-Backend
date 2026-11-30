# Giới hạn số tiệc theo gói dịch vụ — Design

- Ngày: 2026-11-30
- Người phụ trách: Trường (Action item #3, biên bản họp 25/11/2026)
- Trạng thái: Đã duyệt

## Bối cảnh và lý do

Buổi họp 25/11 với giảng viên yêu cầu: "Gói hiện chỉ cho quản lý 1 đám cưới → sửa lại để couple quản lý được nhiều tiệc (vd 2 tiệc khi nhà trai, nhà gái tổ chức riêng)."

PR #121 (multi-reception) đã thêm mô hình nhiều tiệc trong một đám cưới:

- `WeddingReception` có 3 loại `GROOM`, `BRIDE`, `JOINT`. Mỗi loại tối đa 1 tiệc/đám cưới (lỗi `RECEPTION_TYPE_EXISTS`), nên tối đa 3 tiệc.
- Khách, bàn, RSVP, gửi thiệp tách theo tiệc. Hạn mức của gói (khách, bàn, email/SMS, đợt nhắc) được cộng chung cho mọi tiệc của đám cưới.
- Quản lý tiệc bật mặc định (commit `23f8239`).

Hiện gói không giới hạn số tiệc: đám cưới FREE tạo được đủ 3 tiệc như PREMIUM. Gói cần quyết định một couple quản lý được bao nhiêu tiệc.

## Mục tiêu

- Mỗi gói có hạn mức **số tiệc**, admin chỉnh tay được như các hạn mức khác (không cần deploy).
- Tạo tiệc vượt hạn mức bị chặn bằng lỗi `PLAN_LIMIT_REACHED` kèm gói cần nâng cấp (`requiredPlan`), giống các hạn mức hiện có.
- Couple thấy được số tiệc đã dùng / tối đa trong thông tin gói của đám cưới.

## Không làm (lần này)

- Không đổi hạn mức khách/bàn/email… (admin tự nâng khi cần).
- Không tính lại ngày đóng link công khai theo tiệc cuối cùng (vẫn theo `MainEventAt`).
- Không giới hạn theo loại tiệc (vd "FREE chỉ được tiệc chung").
- Không làm frontend (FE cần thêm ô "số tiệc" ở màn sửa gói admin và hiển thị usage).

## Anti-goal

- Thêm trường mới mà không ghi giá trị cho 3 gói có sẵn: `PlanLimits.Parse` đọc trường thiếu là giá trị chặt nhất (0), nên mọi đám cưới sẽ không tạo được tiệc nào. Cách chặn: migration ghi giá trị cho 3 gói, **và** riêng `receptions` thiếu thì đọc là 1 (form admin cũ không gửi trường này; nếu thiếu = 0 thì chỉ cần lưu gói một lần là khoá tạo tiệc).
- Đám cưới cũ (legacy, không có subscription) bị khoá tính năng tiệc.

## Approaches đã cân nhắc

| Cách | Đánh đổi | Kết quả |
|---|---|---|
| **Hạn mức đếm `receptions`** (giống `GuestPlaces`, `SeatingTables`) | Dùng lại toàn bộ cơ chế đếm/chặn/gợi ý nâng cấp sẵn có; admin sửa một con số | **Chọn** |
| Bật/tắt "nhiều tiệc" (`bool`) | Đơn giản nhưng không phân biệt được BASIC (2) và PREMIUM (3) | Loại |
| Giới hạn theo loại tiệc cho từng gói | Rối cho admin; ép gia đình vào một kiểu tổ chức | Loại |

Gói giới hạn **số lượng**, couple tự chọn **loại**. Ví dụ FREE (1 tiệc) chọn chỉ nhà trai, chỉ nhà gái hoặc chỉ tiệc chung; BASIC (2) cho nhà trai + nhà gái đãi riêng.

## Thiết kế

1. **Cấu hình gói** (`src/InviteMe.Application/Features/Billing/Plans.cs`)
   - `PlanLimits`: thêm `int? Receptions = 1` (null = không giới hạn; trường thiếu đọc là 1, xem Anti-goal). `PlanLimits.Unlimited` đặt `Receptions = null`.
   - `PlanQuota`: thêm `Receptions`. `PlanRules.Limit` và `PlanRules.Label` ("tiệc") xử lý giá trị mới. Tên JSON: `receptions`.
   - `WeddingPlanUsage`: thêm `Receptions` (tham số có mặc định để không vỡ chỗ gọi cũ).
   - `UpdatePlanValidator`: `Receptions` chỉ nhận `null` hoặc `>= 1`.
2. **Migration**: cập nhật `limits_json` của 3 gói, thêm `"receptions"`: FREE 1, BASIC 2, PREMIUM 3. Chỉ thêm khoá nếu chưa có (không đè giá trị admin đã sửa). Down: bỏ khoá.
3. **Đếm usage** (`WeddingEntitlements.Used`): `Receptions` = số dòng `WeddingReception` của đám cưới (mọi trạng thái, kể cả `DELETING` và tiệc legacy nếu có), bỏ qua query filter. Dữ liệu cũ chưa gắn tiệc (ReceptionId null) không tính là một tiệc. Tiệc xoá xong (dòng bị purge) thì trả lại slot.
4. **Chặn khi tạo** (`ReceptionManagementStore.CreateAsync`): gọi `IWeddingEntitlements.RequireQuotaAsync(weddingId, PlanQuota.Receptions, 1, ct)` sau `LockWedding` và sau kiểm tra trùng loại, trong cùng transaction (dòng đám cưới đang bị khoá nên hai request song song không cùng lọt).
5. **API** `GET /api/weddings/{id}/plan`: `limits.receptions` và `usage.receptions` tự có qua DTO.
6. **Hạ gói**: tiệc đã có giữ nguyên; chỉ chặn tạo thêm. Đám cưới legacy dùng `Unlimited` nên không bị giới hạn.

## Test

- Unit: `PlanLimits.Parse` thiếu `receptions` → 0; `Unlimited.Receptions` null; validator từ chối số âm.
- Integration (`PlanApiTests` hoặc `ReceptionManagementApiTests`):
  - FREE: tạo tiệc thứ 1 OK, tiệc thứ 2 → 403 `PLAN_LIMIT_REACHED`, `feature = "receptions"`, `requiredPlan = "BASIC"`.
  - Lên BASIC (admin grant hoặc thanh toán giả lập) → tạo được tiệc thứ 2, tiệc thứ 3 bị chặn với `requiredPlan = "PREMIUM"`.
  - Admin sửa `receptions` của FREE lên 2 → có hiệu lực ngay.
  - Đám cưới legacy (không subscription) tạo đủ 3 tiệc.
  - `GET /plan` trả `usage.receptions` đúng.
  - Migration test: 3 gói có `receptions` đúng giá trị.

## Để builder tự quyết

- Đặt test vào file nào, tên test.
- Câu chữ thông báo lỗi tiếng Việt (theo mẫu sẵn có của `RequireQuotaAsync`).
