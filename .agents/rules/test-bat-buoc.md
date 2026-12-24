---
trigger: always_on
description: Viết code xong phải viết test; cách chạy test và đẩy code của InviteMe Backend
---

# Viết code xong phải có test (Backend)

## Quy tắc chính

1. **Viết code xong phải viết test, trong cùng lần làm và cùng commit.** Chưa có test thì chưa được coi là xong.
2. **Sửa lỗi:** viết test tái hiện lỗi trước, thấy nó đỏ, rồi mới sửa cho xanh.
3. **Test phải kiểm nghiệp vụ**, không chỉ kiểm "không báo lỗi". Mỗi thay đổi cần ít nhất:
   - một trường hợp đúng;
   - một trường hợp sai hoặc ở ngưỡng (rỗng, 0, quá hạn mức, không đủ quyền);
   - trường hợp vừa gây lỗi, nếu là sửa lỗi.
4. **Test cũ bị đỏ thì tìm nguyên nhân trước.** Nghiệp vụ đã đổi có chủ đích thì sửa test theo code chính. Code chạy sai thì sửa code. Không rõ thì hỏi người phụ trách.
5. **Không làm test xanh bằng cách** xóa test, bỏ qua test, nới lỏng điều kiện kiểm tra, hay viết code riêng để chiều test.
6. **Chỉ báo "xong" khi đã chạy lệnh và thấy kết quả.** Ghi rõ số test qua, số test lỗi và phần chưa kiểm được.

Không cần test mới khi chỉ sửa tài liệu, chính tả, định dạng hoặc màu sắc. Khi đó ghi lý do trong pull request.

## Đặt test ở đâu

| Thay đổi                                                           | Nơi viết test                     |
| ------------------------------------------------------------------ | --------------------------------- |
| Kiểm tra dữ liệu nhập, tính toán, quy tắc trong Domain/Application | `tests/InviteMe.UnitTests`        |
| API, phân quyền, truy vấn, migration, hai người sửa cùng lúc       | `tests/InviteMe.IntegrationTests` |

- Test cần database dùng `[PostgreSqlFact, Trait("Category", "PostgreSQL")]`. Thiếu biến môi trường bên dưới thì các test này bị bỏ qua, nên đừng tưởng là đã qua.
- API mới phải có test cho người không đủ quyền và cho dữ liệu của đám cưới khác.
- Một chỗ ngồi thuộc về một người có tên. Test cần nhóm N người thì đặt tên đủ N người, vì chỗ chưa có tên chỉ là suất dự phòng.
- Không gọi AI, email, SMS hay ngân hàng thật trong test; dùng bản giả có sẵn.

## Lệnh chạy

```powershell
dotnet build InviteMe.sln
dotnet test tests/InviteMe.UnitTests

# Cần mở Docker. Chạy riêng phần vừa sửa:
$env:INVITEME_TEST_POSTGRES = '1'
dotnet test tests/InviteMe.IntegrationTests --filter "FullyQualifiedName~TenLopTest"
```

Chạy hết test tích hợp mất khoảng 30 phút. Khi đang làm chỉ cần chạy phần liên quan; chạy hết trước khi gộp thay đổi lớn. **GitHub chỉ tự chạy unit test**, nên test tích hợp phải tự chạy trên máy và ghi kết quả vào pull request.

## Trước khi đẩy lên Git

- [ ] Có test cho phần vừa viết, và đã chạy qua.
- [ ] Build không lỗi, unit test qua hết.
- [ ] Đổi database thì tạo migration mới; không sửa migration đã đẩy lên.
- [ ] Đã xem `git diff`; chỉ `git add` đúng file của mình, không dùng `git add .`.
- [ ] Không có `.env`, mật khẩu, khóa API hay dữ liệu khách thật.
- [ ] Làm trên nhánh riêng rồi mở pull request. **Không đẩy thẳng lên `main`**: `main` tự triển khai lên production.
- [ ] Pull request ghi: đã đổi gì, test nào kiểm, kết quả chạy, phần chưa kiểm được.

Trợ lý AI chỉ commit hoặc push khi người dùng yêu cầu.
