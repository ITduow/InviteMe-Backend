---
trigger: always_on
description: Dùng plugin nào ở bước nào khi viết code, viết test và đẩy lên Git
---

# Dùng plugin khi làm việc

Quy tắc trong `test-bat-buoc.md` luôn được ưu tiên. Plugin chỉ giúp làm đúng quy tắc đó.

| Lúc nào                                          | Plugin / skill                               | Để làm gì                                      |
| ------------------------------------------------ | -------------------------------------------- | ---------------------------------------------- |
| Bắt đầu tính năng hoặc sửa lỗi                   | `superpowers:test-driven-development`        | Viết test trước, thấy đỏ rồi mới viết code     |
| Gặp lỗi hoặc test đỏ                             | `superpowers:systematic-debugging`           | Tìm nguyên nhân trước khi sửa                  |
| Trong lúc viết code                              | `andrej-karpathy-skills:karpathy-guidelines` | Sửa gọn, đúng phần được giao                   |
| Dùng .NET, EF Core, ASP.NET                      | `microsoft-docs`, `csharp-lsp`               | Tra tài liệu chính thức, kiểm tra kiểu dữ liệu |
| Dùng thư viện khác                               | `context7`                                   | Tra tài liệu đúng phiên bản                    |
| Đụng đăng nhập, phân quyền, tải file, thanh toán | `security-guidance`                          | Tự cảnh báo chỗ dễ hở bảo mật                  |
| Trước khi báo xong hoặc commit                   | `superpowers:verification-before-completion` | Chạy lệnh thật, xem kết quả rồi mới báo        |
| Trước khi mở pull request                        | `/code-review` (có sẵn trong Claude Code)    | Đọc lại thay đổi để tìm lỗi                    |

Không có plugin thì vẫn phải làm đủ bước ở cột cuối bằng tay.

## Cài đặt cho thành viên mới

**Claude Code:** danh sách plugin nằm trong `.claude/settings.json`. Mở repo, chấp nhận tin cậy thư mục, rồi gõ `/plugin` để xem và cài những plugin còn thiếu. Muốn tắt riêng trên máy mình thì đặt `false` trong `.claude/settings.local.json`; file này không đưa lên Git.

`csharp-lsp` cần thêm công cụ trên máy: `dotnet tool install --global csharp-ls`.

**Antigravity:** tự đọc các quy tắc trong `.agents/rules`. Plugin của Claude Code không tự chạy ở đây, nên làm theo cột cuối của bảng.

Chỉ thêm plugin mới vào `.claude/settings.json` khi cả nhóm đã thống nhất, vì nó ảnh hưởng tới mọi người.
