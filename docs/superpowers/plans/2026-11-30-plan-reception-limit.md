# Giới hạn số tiệc theo gói — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Mỗi gói có hạn mức số tiệc (`receptions`), tạo tiệc vượt hạn mức trả `PLAN_LIMIT_REACHED` kèm gói cần nâng cấp.

**Architecture:** Thêm một hạn mức đếm mới vào cơ chế `PlanLimits`/`PlanQuota`/`IWeddingEntitlements` sẵn có. Đếm usage từ bảng `WeddingReception`. Gọi `RequireQuotaAsync` trong `ReceptionManagementStore.CreateAsync`, trong transaction đang khoá dòng wedding. Migration chỉ chạy SQL cập nhật `limits_json` của 3 gói.

**Tech Stack:** .NET 10, ASP.NET Core minimal API, EF Core + Npgsql (PostgreSQL `jsonb`), FluentValidation, xUnit.

**Spec:** `docs/superpowers/specs/2026-11-30-plan-reception-limit-design.md`

## Global Constraints

- Tên JSON của hạn mức: `receptions` (camelCase, giống các trường `PlanLimits` khác). `feature` trong lỗi = `"receptions"`.
- Giá trị mặc định 3 gói: FREE 1, BASIC 2, PREMIUM 3. Không đổi hạn mức nào khác.
- `null` = không giới hạn. `PlanLimits.Unlimited.Receptions = null` (đám cưới legacy).
- **Trường `receptions` thiếu trong JSON đọc là `1`** (không phải 0 như các hạn mức khác). Lý do: form admin cũ không gửi trường này; nếu thiếu = 0 thì lưu gói một lần là khoá tạo tiệc của mọi đám cưới. Admin chỉ nhập được `null` hoặc `>= 1`.
- Số tiệc đã dùng = số dòng `WeddingReception` của wedding (mọi `Status`, kể cả legacy), bỏ qua query filter. Dữ liệu `ReceptionId = null` không tính.
- Kiểm tra trùng loại (`RECEPTION_TYPE_EXISTS`, 409) chạy **trước** kiểm tra hạn mức (403).
- Nhãn tiếng Việt của hạn mức: `"tiệc"`.
- Commit chỉ đứng tên người dùng, không thêm dòng Co-Authored-By hay ghi công AI.

## Review Focus

1. Hai request tạo tiệc song song trên đám cưới FREE (GROOM và BRIDE cùng lúc) → đúng 1 cái 201, cái kia 403. Test ở Task 3.
2. Đám cưới FREE đã có GROOM, tạo lại GROOM → 409 `RECEPTION_TYPE_EXISTS`, không phải 403. Test ở Task 3.
3. Admin lưu gói bằng body không có `receptions` → gói vẫn cho 1 tiệc, không khoá về 0. Test ở Task 1 (`Parse`) và Task 1 (validator).
4. Đám cưới legacy (không có subscription) tạo đủ 3 tiệc. Test ở Task 3.
5. Đám cưới đã có 2 tiệc rồi bị hạ về FREE → tiệc cũ vẫn đọc được qua `GET /receptions`, tiệc mới bị chặn với `used = 2`. Test ở Task 3.

Ghi chú: tiệc xoá xong thì dòng `WeddingReception` bị purge (`ReceptionDeletionStore.Purge.cs:95`) nên slot tự trả lại. Không viết test riêng (luồng xoá đang khoá sau cờ cấu hình).

---

### Task 1: Hạn mức `Receptions` trong cấu hình gói và đếm usage

**Files:**
- Modify: `src/InviteMe.Application/Features/Billing/Plans.cs` (`PlanLimits` dòng 12-28, `PlanQuota` dòng 33, `WeddingPlanUsage` dòng 39, `PlanRules.Limit`, `PlanRules.Label(PlanQuota)`)
- Modify: `src/InviteMe.Application/Features/Billing/PlanOrders.cs` (`UpdatePlanValidator`)
- Modify: `src/InviteMe.Infrastructure/Persistence/Adapters/WeddingEntitlements.cs` (`GetAsync`, `Used`)
- Test: `tests/InviteMe.UnitTests/PlanRulesTests.cs`

**Interfaces:**
- Produces:
  - `PlanLimits` có thêm tham số cuối `int? Receptions = 1` (đặt **sau** `RetentionDaysAfterWedding` để không xô vị trí các tham số cũ). `PlanLimits.Unlimited` truyền `Receptions: null`.
  - `enum PlanQuota { …, AiThankYouRuns, Receptions }`
  - `WeddingPlanUsage` có thêm tham số cuối `int Receptions = 0`.
  - `PlanRules.Limit(l, PlanQuota.Receptions) => l.Receptions`; `PlanRules.Label(PlanQuota.Receptions) => "tiệc"`. Lưu ý `Label` hiện dùng `_ =>` cho AI: đổi thành case tường minh `PlanQuota.AiThankYouRuns` + `PlanQuota.Receptions`, nhánh `_` ném `ArgumentOutOfRangeException`.

- [ ] **Step 1: Viết test thất bại trong `PlanRulesTests.cs`**

```csharp
[Fact]
public void ReceptionLimitDefaultsToOneAndLegacyIsUnlimited()
{
    Assert.Equal(1, PlanLimits.Parse("""{"guestPlaces":50}""").Receptions);   // admin form without the field
    Assert.Equal(1, PlanLimits.Parse(null).Receptions);
    Assert.Equal(2, PlanLimits.Parse("""{"receptions":2}""").Receptions);
    Assert.Null(PlanLimits.Parse("""{"receptions":null}""").Receptions);
    Assert.Null(PlanLimits.Unlimited.Receptions);
    Assert.Equal(2, PlanRules.Limit(new PlanLimits(Receptions: 2), PlanQuota.Receptions));
    Assert.Equal("receptions", PlanRules.Name(PlanQuota.Receptions));
    Assert.Equal("tiệc", PlanRules.Label(PlanQuota.Receptions));
    Assert.Contains("\"receptions\":3", new PlanLimits(Receptions: 3).ToJson());
}

[Theory]
[InlineData(0, false)]
[InlineData(-1, false)]
[InlineData(1, true)]
[InlineData(null, true)]
public void AdminCannotCloseEveryReception(int? receptions, bool valid)
{
    var input = new UpdatePlan("Cơ bản", 299_000, "ACTIVE", new PlanLimits(Receptions: receptions));
    Assert.Equal(valid, new UpdatePlanValidator().Validate(input).IsValid);
}
```

- [ ] **Step 2: Chạy test, xác nhận thất bại**

Run: `dotnet test tests/InviteMe.UnitTests --filter "FullyQualifiedName~PlanRulesTests"`
Expected: lỗi biên dịch `'PlanLimits' does not contain a definition for 'Receptions'`.

- [ ] **Step 3: Cài đặt**
  - `Plans.cs`: thêm các thành phần ở khối Interfaces. Sửa comment của `PlanLimits`: "a missing field reads as the most restrictive value, except `receptions` which reads as 1 so every wedding keeps one reception".
  - `PlanOrders.cs` / `UpdatePlanValidator`: thêm rule `RuleFor(x => x.Limits.Receptions).Must(x => x is null or >= 1).When(x => x.Limits is not null).WithMessage("Số tiệc tối thiểu là 1 (để trống = không giới hạn).")`. Không thêm `Receptions` vào danh sách `>= 0` hiện có.
  - `WeddingEntitlements.Used`: thêm nhánh
    `PlanQuota.Receptions => await db.Set<InviteMe.Domain.Weddings.WeddingReception>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == weddingId, ct)`.
  - `WeddingEntitlements.GetAsync`: truyền `await Used(weddingId, PlanQuota.Receptions, ct)` làm đối số cuối của `new WeddingPlanUsage(...)`.

- [ ] **Step 4: Chạy test, xác nhận qua**

Run: `dotnet test tests/InviteMe.UnitTests --filter "FullyQualifiedName~PlanRulesTests"`
Expected: PASS toàn bộ, kể cả `MissingLimitsAreClosedAndNullMeansUnlimited` cũ (so sánh `new PlanLimits()` với `Parse(null)` vẫn bằng nhau vì cả hai có `Receptions = 1`).

- [ ] **Step 5: Chạy toàn bộ unit test** — `dotnet test tests/InviteMe.UnitTests` → PASS (`AllowAllEntitlements` dùng `new(0)` cho usage vẫn biên dịch).

- [ ] **Step 6: Commit**

```bash
git add src/InviteMe.Application/Features/Billing/Plans.cs src/InviteMe.Application/Features/Billing/PlanOrders.cs src/InviteMe.Infrastructure/Persistence/Adapters/WeddingEntitlements.cs tests/InviteMe.UnitTests/PlanRulesTests.cs
git commit -m "feat(plans): add reception quota to plan limits"
```

---

### Task 2: Migration ghi giá trị mặc định cho 3 gói

**Files:**
- Create: `src/InviteMe.Infrastructure/Persistence/Migrations/<timestamp>_AddPlanReceptionLimit.cs` (+ `.Designer.cs` do EF sinh)
- Test: `tests/InviteMe.IntegrationTests/PlanApiTests.cs`

**Interfaces:**
- Consumes: `PlanLimits.Receptions` (Task 1).
- Produces: bảng `inviteme.plans` có `limits_json->'receptions'` = 1 / 2 / 3 cho FREE / BASIC / PREMIUM.

- [ ] **Step 1: Viết test thất bại** — thêm vào `PlanApiTests`:

```csharp
[PostgreSqlFact, Trait("Category", "PostgreSQL")]
public Task SeededPlansCarryTheirReceptionLimit() => SchemaV2MigrationTests.InDatabase(async db =>
{
    await db.Database.MigrateAsync();
    await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
    using var anonymous = factory.CreateHttpsClient();
    var plans = (await anonymous.GetFromJsonAsync<List<PlanDto>>("/api/plans"))!;
    Assert.Equal(new[] { (Plan.Free, (int?)1), (Plan.Basic, 2), (Plan.Premium, 3) },
        plans.Select(x => (x.Code, x.Limits.Receptions)).ToArray());
    Assert.Contains("\"receptions\": 1", await db.Database.SqlQueryRaw<string>(
        "SELECT limits_json::text AS \"Value\" FROM inviteme.plans WHERE code = 'FREE'").SingleAsync());
});
```

- [ ] **Step 2: Sinh migration rỗng**

Run: `dotnet ef migrations add AddPlanReceptionLimit -p src/InviteMe.Infrastructure -s src/InviteMe.Api -o Persistence/Migrations`
Expected: tạo 2 file, `Up`/`Down` rỗng, `InviteMeDbContextModelSnapshot.cs` không đổi (không có thay đổi model). Nếu snapshot đổi → có model drift từ nhánh khác, dừng lại và báo.

- [ ] **Step 3: Viết SQL trong migration**
  - `Up`: chỉ thêm khoá khi chưa có, để không đè giá trị admin đã sửa:
    ```sql
    UPDATE inviteme.plans
    SET limits_json = COALESCE(limits_json, '{}'::jsonb) || jsonb_build_object('receptions',
        CASE code WHEN 'FREE' THEN 1 WHEN 'BASIC' THEN 2 WHEN 'PREMIUM' THEN 3 END)
    WHERE code IN ('FREE', 'BASIC', 'PREMIUM')
      AND NOT (COALESCE(limits_json, '{}'::jsonb) ? 'receptions');
    ```
  - `Down`: `UPDATE inviteme.plans SET limits_json = limits_json - 'receptions' WHERE limits_json ? 'receptions';`

- [ ] **Step 4: Chạy test** (cần PostgreSQL: bật Docker Desktop rồi đặt `INVITEME_TEST_POSTGRES=1`, hoặc đặt `INVITEME_TEST_CONNECTION_STRING`)

Run: `dotnet test tests/InviteMe.IntegrationTests --filter "FullyQualifiedName~PlanApiTests"`
Expected: PASS, kể cả các test cũ của `PlanApiTests`. Nếu không có PostgreSQL thì test báo Skipped. Khi đó ghi rõ là **chưa chạy được**, không báo PASS.

- [ ] **Step 5: Commit**

```bash
git add src/InviteMe.Infrastructure/Persistence/Migrations/*_AddPlanReceptionLimit*.cs tests/InviteMe.IntegrationTests/PlanApiTests.cs
git commit -m "feat(plans): seed reception limits for existing plans"
```

---

### Task 3: Chặn tạo tiệc vượt hạn mức gói

**Files:**
- Modify: `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionManagementStore.cs` (constructor dòng 10, `CreateAsync` dòng 20-34)
- Test: `tests/InviteMe.IntegrationTests/PlanApiTests.cs`

**Interfaces:**
- Consumes: `IWeddingEntitlements.RequireQuotaAsync(Guid weddingId, PlanQuota quota, int adding, CancellationToken ct)`, `PlanQuota.Receptions` (Task 1), dữ liệu seed (Task 2). Helper sẵn có: `PlanApiTests.UseBasicPlan`, `AssertLimit`, `SignIn`, `Read<T>`; `CoHostPermissionTests.CreateWedding` (chèn thẳng DB, không subscription = legacy).
- Produces: `POST /api/weddings/{id}/receptions` trả 403 `PLAN_LIMIT_REACHED`, `feature = "receptions"` khi vượt gói.

- [ ] **Step 1: Viết test thất bại** — thêm vào `PlanApiTests`. Wedding tạo qua `POST /api/weddings` (như test đầu file) để có subscription FREE. Factory truyền `additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" }`.

```csharp
[PostgreSqlFact, Trait("Category", "PostgreSQL")]
public Task ReceptionsFollowThePlanOfTheWedding() => SchemaV2MigrationTests.InDatabase(async db =>
{
    // setup: factory, owner = SignIn(factory, "reception-plan"), wedding w created through POST /api/weddings (FREE)
    var path = $"/api/weddings/{w}/receptions";
    Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.GROOM))).StatusCode);
    Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.GROOM))).StatusCode); // duplicate wins over quota
    await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.BRIDE)), "receptions", 1, 1, 1, Plan.Basic);
    var plan = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!;
    Assert.Equal(((int?)1, 1), (plan.Limits.Receptions, plan.Usage.Receptions));

    await UseBasicPlan(db, w);
    Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.BRIDE))).StatusCode);
    await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.JOINT)), "receptions", 2, 2, 1, Plan.Premium);

    // Admin raises BASIC to 3: takes effect on the next request.
    var basic = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Basic);
    basic.Update(basic.Name, basic.Price, (PlanLimits.Parse(basic.LimitsJson) with { Receptions = 3 }).ToJson(), basic.Status);
    await db.SaveChangesAsync();
    Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.JOINT))).StatusCode);
});

[PostgreSqlFact, Trait("Category", "PostgreSQL")]
public Task ConcurrentReceptionsOnFreeAllowOnlyOne() => SchemaV2MigrationTests.InDatabase(async db =>
{
    // setup as above, FREE wedding w, no reception yet
    var results = await Task.WhenAll(
        owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.GROOM)),
        owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.BRIDE)));
    Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.Forbidden }, results.Select(x => x.StatusCode).OrderBy(x => x).ToArray());
    Assert.Equal(1, await db.Set<WeddingReception>().CountAsync(x => x.WeddingId == w));
});

[PostgreSqlFact, Trait("Category", "PostgreSQL")]
public Task DowngradeKeepsReceptionsAndLegacyStaysUnlimited() => SchemaV2MigrationTests.InDatabase(async db =>
{
    // FREE wedding w upgraded with UseBasicPlan, GROOM + BRIDE created.
    // Back to FREE: cancel the BASIC subscription, add Subscription.ForWedding(owner, freePlanId, w, now).
    Assert.Equal(2, (await owner.GetFromJsonAsync<ReceptionDto[]>(path))!.Length);
    await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.JOINT)), "receptions", 1, 2, 1, Plan.Premium);

    // Legacy: wedding inserted without a subscription keeps every reception type.
    var legacy = await CoHostPermissionTests.CreateWedding(db, owner, "reception-plan-legacy");
    foreach (var type in new[] { WeddingReceptionType.GROOM, WeddingReceptionType.BRIDE, WeddingReceptionType.JOINT })
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync($"/api/weddings/{legacy.Id}/receptions", new CreateReception(type))).StatusCode);
});
```

`requiredPlan` của lần chặn sau khi hạ gói là `PREMIUM`: `RequiredPlan` tìm gói rẻ nhất có `limit >= used + adding = 3`.

- [ ] **Step 2: Chạy test, xác nhận thất bại**

Run: `dotnet test tests/InviteMe.IntegrationTests --filter "FullyQualifiedName~PlanApiTests.Reception|FullyQualifiedName~PlanApiTests.ConcurrentReceptions|FullyQualifiedName~PlanApiTests.Downgrade"`
Expected: FAIL. Tiệc thứ 2 trả 201 thay vì 403.

- [ ] **Step 3: Cài đặt**
  - Constructor: `ReceptionManagementStore(InviteMeDbContext db, TimeProvider clock, IWeddingEntitlements entitlements)`. DI đã đăng ký `IWeddingEntitlements` nên không cần sửa `DependencyInjection.cs`.
  - `CreateAsync`: ngay sau dòng kiểm tra trùng loại (dòng 24) và trước `WeddingReception.Create`, thêm
    `await entitlements.RequireQuotaAsync(weddingId, PlanQuota.Receptions, 1, ct);`.
    Lời gọi nằm trong transaction đã khoá dòng wedding (`LockWedding`, `FOR UPDATE`), nên request thứ hai chờ và đếm thấy tiệc của request thứ nhất.

- [ ] **Step 4: Chạy test, xác nhận qua** — lệnh như Step 2 → PASS.

- [ ] **Step 5: Chạy lại toàn bộ test liên quan tiệc và gói**

Run: `dotnet test tests/InviteMe.IntegrationTests --filter "FullyQualifiedName~Reception|FullyQualifiedName~PlanApiTests"` và `dotnet test tests/InviteMe.UnitTests`
Expected: PASS. Các test `Reception*` cũ dùng `CoHostPermissionTests.CreateWedding` (legacy, không giới hạn) nên không bị ảnh hưởng. Test nào hỏng thì đọc kỹ xem có tạo wedding qua API (FREE) rồi tạo nhiều tiệc không. Nếu có, chuyển test đó sang `UseBasicPlan` hoặc gói phù hợp, đừng nới hạn mức.

- [ ] **Step 6: Commit**

```bash
git add src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionManagementStore.cs tests/InviteMe.IntegrationTests/PlanApiTests.cs
git commit -m "feat(receptions): enforce plan reception limit on create"
```

---

### Task 4: Cập nhật spec theo quyết định "thiếu = 1"

**Files:**
- Modify: `docs/superpowers/specs/2026-11-30-plan-reception-limit-design.md`

- [ ] **Step 1:** Ở mục Thiết kế 1, sửa `int? Receptions = 0` thành `int? Receptions = 1` và thêm lý do (form admin cũ không gửi trường). Ở mục Anti-goal, ghi đây là cách chặn. Validator: `null` hoặc `>= 1`.
- [ ] **Step 2: Commit** — `git add docs/superpowers/specs/2026-11-30-plan-reception-limit-design.md && git commit -m "docs: reception limit defaults to one when missing"`

---

### Task 5: Nâng gói thu giá đầy đủ (không trừ giá gói đang dùng)

Yêu cầu bổ sung của Trường (30/11): nâng gói trả đủ giá gói mới. Ví dụ BASIC → PREMIUM trả 699.000đ, không phải 400.000đ.

**Files:**
- Modify: `src/InviteMe.Infrastructure/Persistence/Adapters/PlanOrderStore.cs` (`CreateAsync` dòng 38-43, `UpdatePlanAsync` dòng 152-153, `PriceStillValid` dòng 256-269)
- Modify: `src/InviteMe.Domain/Billing/PlanOrder.cs` (doc comment của `Amount`, `BasePlanId`)
- Test: `tests/InviteMe.IntegrationTests/PlanPaymentApiTests.cs` (dòng 84-87)

**Quy tắc giữ nguyên:** chỉ được nâng lên gói có giá **cao hơn** gói đang dùng (`PLAN_ALREADY_ACTIVE` / `PLAN_DOWNGRADE_NOT_ALLOWED`). `BasePlanId` vẫn lưu và vẫn kiểm tra: tiền về khi gói đang dùng đã khác lúc tạo đơn thì đơn chuyển REVIEW (`PRICE_CHANGED`), tránh mua chồng gói.

- [ ] **Step 1: Sửa test thành thất bại** — `PlanPaymentApiTests.cs` dòng 84-87: comment thành `// Upgrade costs the full price of the new plan; the same plan cannot be bought twice.` và `Assert.Equal(699_000, upgrade.Amount);`.
- [ ] **Step 2: Chạy** `dotnet test tests/InviteMe.IntegrationTests --filter "FullyQualifiedName~PlanPaymentApiTests"` → FAIL (`Expected 699000, Actual 400000`), hoặc Skipped nếu không có PostgreSQL.
- [ ] **Step 3: Cài đặt**
  - `CreateAsync`: `var amount = (long)plan.Price;`. Điều kiện chặn đổi thành `if (plan.Price <= currentPlan.Price)` (cùng hai mã lỗi như cũ). Comment: `// An upgrade costs the full price of the new plan; only a more expensive plan can be bought.`
  - `PriceStillValid`: bỏ đoạn tra `basePrice`, so sánh `(long)target.Price == order.Amount`. Giữ nguyên kiểm tra `current != order.BasePlanId`.
  - `UpdatePlanAsync`: giá gói A đổi không còn ảnh hưởng số tiền đơn nâng từ A, nên predicate thành `x => x.PlanId == plan.Id`.
  - `PlanOrder.cs`: comment `Amount` thành "The full price of the plan when the order was created."; comment `BasePlanId` giữ ý "đơn chỉ hợp lệ khi gói này còn đang dùng".
- [ ] **Step 4: Chạy lại** lệnh Step 2 → PASS (hoặc Skipped, ghi rõ). Chạy `dotnet build` → 0 lỗi.
- [ ] **Step 5: Commit**

```bash
git add src/InviteMe.Infrastructure/Persistence/Adapters/PlanOrderStore.cs src/InviteMe.Domain/Billing/PlanOrder.cs tests/InviteMe.IntegrationTests/PlanPaymentApiTests.cs docs/superpowers/plans/2026-11-30-plan-reception-limit.md
git commit -m "feat(plans): charge the full plan price on upgrade"
```
