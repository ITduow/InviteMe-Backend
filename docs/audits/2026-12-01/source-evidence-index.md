# Source evidence index

Paths are repository-relative; numbers are one-based. This index is navigation, not test evidence.

## AccountEndpoints.cs

- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:12` — `var group = endpoints.MapGroup("/api/auth").WithTags("Accounts");`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:14` — `group.MapPost("/register", async (RegisterAccount input, AccountHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:20` — `group.MapPost("/login", async (LoginAccount input, AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:28` — `group.MapPost("/google", async (GoogleLogin input, AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:36` — `group.MapPost("/refresh", async (AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:53` — `group.MapPost("/forgot-password", async (ForgotPassword input, AccountHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:59` — `group.MapPost("/reset-password", async (ResetPassword input, AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:67` — `group.MapPost("/confirm-email", async (ConfirmEmail input, AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:74` — `group.MapPost("/resend-confirmation", async (ResendConfirmation input, AccountHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:80` — `group.MapPost("/change-password", async (ChangePassword input, AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:88` — `group.MapGet("/me", async (AccountHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:94` — `group.MapPut("/me", async (UpdateProfile input, AccountHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:100` — `group.MapPost("/logout", async (AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AccountEndpoints.cs:117` — `group.MapDelete("/account", async ([Microsoft.AspNetCore.Mvc.FromBody] DeleteAccount? input, AccountHandler handler, HttpContext context, CancellationToken ct) =>`

## AdminManagementEndpoints.cs

- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:22` — `endpoints.MapPost("/api/admin/auth/login", async (LoginAccount input, AccountHandler handler, HttpContext context, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:31` — `var group = endpoints.MapGroup("/api/admin").WithTags("Platform Administration")`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:33` — `group.MapGet("/me/permissions", async (IAdminStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:36` — `group.MapGet("/dashboard", async (IAdminStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:39` — `group.MapGet("/dashboard/analytics", async (DateOnly from, DateOnly to, string? bucket,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:44` — `group.MapGet("/users", async (IAdminStore store, CancellationToken ct, int page = 1, int pageSize = 25,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:48` — `group.MapGet("/users/{userId:guid}", async (Guid userId, IAdminStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:51` — `group.MapPut("/users/{userId:guid}/status", async (Guid userId, AdminUserStatusInput input,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:55` — `group.MapPut("/users/{userId:guid}/role", async (Guid userId, AdminUserRoleInput input,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:60` — `group.MapGet("/weddings", async (IAdminStore store, CancellationToken ct, int page = 1, int pageSize = 25,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:64` — `group.MapGet("/weddings/{weddingId:guid}", async (Guid weddingId, IAdminStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:68` — `group.MapGet("/templates", async (IAdminStore store, CancellationToken ct, int page = 1, int pageSize = 25,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:72` — `group.MapGet("/templates/{templateId:guid}", async (Guid templateId, IAdminStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:75` — `group.MapPost("/templates", async (CreateAdminTemplateInput input, IAdminStore store, ICurrentUser current, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:80` — `group.MapPut("/templates/{templateId:guid}", async (Guid templateId, UpdateAdminTemplateInput input,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:84` — `group.MapPut("/templates/{templateId:guid}/status", async (Guid templateId, TemplateStatusInput input,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:88` — `group.MapPost("/templates/{templateId:guid}/publish", async (Guid templateId, IAdminStore store,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:92` — `group.MapPost("/templates/{templateId:guid}/assets", async (Guid templateId,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:110` — `group.MapGet("/access-control", async (IAdminStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:113` — `group.MapPut("/roles/{roleCode}/permissions", async (string roleCode, UpdateAdminRolePermissionsInput input,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:118` — `group.MapGet("/audit-logs", async (IAdminStore store, CancellationToken ct, string? action = null,`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:124` — `endpoints.MapGet("/api/templates", async (IAdminStore store, IMusicTrackStore tracks, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/AdminManagementEndpoints.cs:154` — `endpoints.MapGet("/api/templates/visibility", async (IAdminStore store, CancellationToken ct) =>`

## ApplicationHealthEndpoints.cs

- `src/InviteMe.Api/Endpoints/ApplicationHealthEndpoints.cs:9` — `endpoints.MapGet("/api/health/application",`

## AuditEndpoints.cs

- `src/InviteMe.Api/Endpoints/AuditEndpoints.cs:10` — `var group = endpoints.MapGroup("/api/weddings/{id:guid}/audit-logs")`
- `src/InviteMe.Api/Endpoints/AuditEndpoints.cs:14` — `group.MapGet("", async (`

## CoHostEndpoints.cs

- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:9` — `var group = endpoints.MapGroup("/api/weddings/{id:guid}/co-hosts")`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:13` — `group.MapGet("", async (Guid id, CoHostHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:19` — `group.MapGet("/{coHostUserId:guid}", async (Guid id, Guid coHostUserId, CoHostHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:25` — `group.MapPut("/{coHostUserId:guid}/scopes", async (Guid id, Guid coHostUserId, UpdateCoHostScopesInput input, CoHostHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:28` — `group.MapDelete("/{coHostUserId:guid}", async (Guid id, Guid coHostUserId, CoHostHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:34` — `var invitations = endpoints.MapGroup("/api/weddings/{id:guid}/co-host-invitations")`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:36` — `invitations.MapGet("", async (Guid id, CoHostInvitationHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:38` — `invitations.MapPost("", async (Guid id, CreateCoHostInvitationInput input, CoHostInvitationHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:40` — `invitations.MapDelete("/{invitationId:guid}", async (Guid id, Guid invitationId, CoHostInvitationHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:46` — `var accept = endpoints.MapGroup("/api/co-host-invitations").RequireAuthorization().WithTags("Co-Host Invitations");`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:47` — `accept.MapPost("/preview", async (AcceptCoHostInvitationInput input, CoHostInvitationHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/CoHostEndpoints.cs:49` — `accept.MapPost("/accept", async (AcceptCoHostInvitationInput input, CoHostInvitationHandler handler, CancellationToken ct) =>`

## GiftEndpoints.cs

- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:29` — `var guest = endpoints.MapGroup("/api/gifts/{token}").AllowAnonymous().RequireRateLimiting(GuestRateLimitPolicy).WithTags("Gifts (Guest)");`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:30` — `guest.MapGet("", (string token, GiftGuestHandler h, CancellationToken ct) => h.PageAsync(token, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:32` — `guest.MapPost("", async (string token, CreateGuestGift input, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:40` — `guest.MapGet("/{giftId:guid}", (string token, Guid giftId, GiftGuestHandler h, CancellationToken ct) => h.GetAsync(token, giftId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:43` — `guest.MapPost("/{giftId:guid}/proof", async (string token, Guid giftId, Microsoft.AspNetCore.Http.IFormFile? image, GiftGuestHandler h,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:54` — `guest.MapPost("/{giftId:guid}/claim", (string token, Guid giftId, GiftGuestHandler h, CancellationToken ct) => h.ClaimAsync(token, giftId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:57` — `guest.MapPost("/items", async (string token, DeclareGuestItem input, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:65` — `guest.MapPost("/{giftId:guid}/cancel", (string token, Guid giftId, GiftGuestHandler h, CancellationToken ct) => h.CancelItemAsync(token, giftId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:70` — `var host = endpoints.MapGroup("/api/weddings/{weddingId:guid}/gifts").RequireAuthorization().WithTags("Gifts (Host)");`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:71` — `host.MapGet("/banks", (GiftHostHandler h, CancellationToken ct) => h.BanksAsync(ct)).WithName("ListGiftBanks").Produces<IReadOnlyList<GiftBanks.Bank>>();`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:72` — `host.MapGet("/accounts", (Guid weddingId, GiftHostHandler h, CancellationToken ct) => h.AccountsAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:74` — `host.MapPut("/accounts/{accountId:guid}/display", (Guid weddingId, Guid accountId, SetGiftAccountDisplay input, GiftHostHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:77` — `host.MapPost("/accounts", async (Guid weddingId, SaveGiftAccount input, GiftHostHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:81` — `host.MapDelete("/accounts/{accountId:guid}", async (Guid weddingId, Guid accountId, GiftHostHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:85` — `host.MapPost("/bank-hub/link", (Guid weddingId, GiftHostHandler h, CancellationToken ct) => h.LinkBankHubAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:88` — `host.MapPost("/bank-hub/sync", (Guid weddingId, GiftHostHandler h, CancellationToken ct) => h.SyncBankHubAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:91` — `host.MapPost("/accounts/{accountId:guid}/bank-hub/unlink", (Guid weddingId, Guid accountId, GiftHostHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:96` — `host.MapGet("", (Guid weddingId, GiftHostHandler h, CancellationToken ct, string? status = null, string? method = null, string? search = null,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:101` — `host.MapPost("/proofs", async (Guid weddingId, Microsoft.AspNetCore.Http.IFormFile? image, GiftHostHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:111` — `host.MapGet("/{giftId:guid}/proof", async (Guid weddingId, Guid giftId, GiftHostHandler h, HttpContext http, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:120` — `host.MapGet("/reception", (Guid weddingId, GiftHostHandler h, CancellationToken ct) => h.ReceptionAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:122` — `host.MapGet("/summary", (Guid weddingId, GiftHostHandler h, CancellationToken ct) => h.SummaryAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:124` — `host.MapGet("/export", async (Guid weddingId, GiftHostHandler h, HttpContext http, CancellationToken ct, string? status = null,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:133` — `host.MapPost("", async (Guid weddingId, RecordGift input, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:138` — `host.MapPost("/{giftId:guid}/confirm", (Guid weddingId, Guid giftId, ConfirmGift? input, GiftHostHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:143` — `host.MapPost("/{giftId:guid}/receive", (Guid weddingId, Guid giftId, GiftHostHandler h, CancellationToken ct) => h.ReceiveAsync(weddingId, giftId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:146` — `host.MapPost("/{giftId:guid}/cancel", (Guid weddingId, Guid giftId, GiftHostHandler h, CancellationToken ct) => h.CancelAsync(weddingId, giftId, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:149` — `host.MapGet("/transactions", (Guid weddingId, GiftHostHandler h, CancellationToken ct, string? status = null) => h.TransactionsAsync(weddingId, status, ct))`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:151` — `host.MapPost("/transactions/{transactionId:guid}/assign", (Guid weddingId, Guid transactionId, AssignGiftTransaction input, GiftHostHandler h,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:155` — `host.MapPost("/transactions/{transactionId:guid}/dismiss", async (Guid weddingId, Guid transactionId, GiftHostHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:164` — `host.MapPost("/dev/simulate-sepay", (Guid weddingId, SimulateSePayTransfer input, GiftHostHandler h, GiftWebhookHandler webhook,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:168` — `host.MapPost("/dev/simulate-bankhub", (Guid weddingId, SimulateSePayTransfer input, GiftHostHandler h, BankHubWebhookHandler webhook,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:175` — `endpoints.MapPost("/api/webhooks/sepay", async (HttpRequest request, GiftWebhookHandler h,`
- `src/InviteMe.Api/Endpoints/GiftEndpoints.cs:195` — `endpoints.MapPost("/api/webhooks/sepay-bankhub", async (HttpRequest request, BankHubWebhookHandler h, CancellationToken ct) =>`

## GuestAccessEndpoints.cs

- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:21` — `var guest = endpoints.MapGroup("/api/guest-invitations/{token}").AllowAnonymous().RequireRateLimiting("guest-invitation")`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:23` — `guest.MapGet("/qr", async (string token, GuestAccessHandler h, HttpContext http, CancellationToken ct,`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:34` — `guest.MapGet("/seats", async (string token, GuestAccessHandler h, HttpContext http, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:43` — `var host = endpoints.MapGroup("/api/weddings/{weddingId:guid}/guest-planning").RequireAuthorization().WithTags("Guest Planning v2");`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:45` — `var receptionSeating = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/guest-planning")`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:50` — `MapCheckInRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/guest-planning").RequireAuthorization().WithTags("Reception (Check-in)"), "");`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:51` — `MapCheckInRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/guest-planning")`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:58` — `group.MapGet("/seating-plan/publication", (Guid weddingId, GuestAccessHandler h, CancellationToken ct) => h.PublicationAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:61` — `group.MapPost("/seating-plan/publish", (Guid weddingId, GuestAccessHandler h, CancellationToken ct) => h.SetPublishedAsync(weddingId, true, ct))`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:65` — `group.MapDelete("/seating-plan/publish", (Guid weddingId, GuestAccessHandler h, CancellationToken ct) => h.SetPublishedAsync(weddingId, false, ct))`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:71` — `group.MapGet("/seat-lookup", (Guid weddingId, string code, GuestAccessHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:76` — `group.MapGet("/reception/search", (Guid weddingId, string q, ReceptionHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:81` — `group.MapPost("/check-ins", (Guid weddingId, CheckInGuests input, ReceptionHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:87` — `group.MapPost("/walk-ins", async (Guid weddingId, AddWalkIn input,`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:97` — `group.MapPost("/check-ins/{placeId:guid}/void", (Guid weddingId, Guid placeId, VoidCheckIn input, ReceptionHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestAccessEndpoints.cs:103` — `group.MapGet("/check-ins/summary", (Guid weddingId, ReceptionHandler h, CancellationToken ct) => h.SummaryAsync(weddingId, ct))`

## GuestPlanningEndpoints.cs

- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:11` — `var g = endpoints.MapGroup("/api/weddings/{weddingId:guid}/guest-planning")`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:15` — `var receptions = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/guest-planning")`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:24` — `g.MapPost("/guests", async (Guid weddingId, CreatePlanningGuest input,`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:35` — `g.MapPost("/imports/check", (Guid weddingId, PlanningImport input, GuestPlanningHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:37` — `g.MapGet("/imports/tasks", (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct) => handler.ImportTasksAsync(weddingId, ct));`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:38` — `g.MapPut("/imports/tasks/{taskId:guid}", async (Guid weddingId, Guid taskId, bool resolved, GuestPlanningHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:40` — `g.MapPost("/imports", async (Guid weddingId, PlanningImport input, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:47` — `g.MapGet("/guests", async (Guid weddingId, GuestPlanningHandler handler,`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:53` — `g.MapGet("/groups", (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:55` — `g.MapGet("/guests/{guestId:guid}", async (Guid weddingId, Guid guestId,`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:63` — `g.MapPut("/guests/{guestId:guid}", async (Guid weddingId, Guid guestId, UpdatePlanningGuest input, GuestPlanningHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:67` — `g.MapDelete("/guests/{guestId:guid}", async (Guid weddingId, Guid guestId, int expectedVersion,`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:72` — `g.MapPost("/guests/{guestId:guid}/restore", async (Guid weddingId, Guid guestId, int expectedVersion,`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:81` — `g.MapPost("/seating-plan/arrange-preview", (Guid weddingId, ArrangeSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.ArrangePreviewAsync(weddingId, input, ct));`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:82` — `g.MapPost("/seating-plan/arrange-apply", (Guid weddingId, ArrangeSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.ArrangeApplyAsync(weddingId, input, ct));`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:83` — `g.MapPost("/seating-plan/generate-preview", (Guid weddingId, GenerateSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.GeneratePreviewAsync(weddingId, input, ct));`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:84` — `g.MapPost("/seating-plan/generate-apply", (Guid weddingId, GenerateSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.GenerateApplyAsync(weddingId, input, ct));`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:85` — `g.MapGet("/seating-plan", (Guid weddingId, PlanningSeatingHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, ct));`
- `src/InviteMe.Api/Endpoints/GuestPlanningEndpoints.cs:86` — `g.MapPatch("/seating-plan", (Guid weddingId, ChangePlanningSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.ChangeAsync(weddingId, input, ct));`

## InvitationDesignEndpoints.cs

- `src/InviteMe.Api/Endpoints/InvitationDesignEndpoints.cs:9` — `MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/invitation-design").RequireAuthorization().WithTags("InvitationDesignEndpoints"), "");`
- `src/InviteMe.Api/Endpoints/InvitationDesignEndpoints.cs:10` — `MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitation-design")`
- `src/InviteMe.Api/Endpoints/InvitationDesignEndpoints.cs:12` — `endpoints.MapPost("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitation-design/copy",`
- `src/InviteMe.Api/Endpoints/InvitationDesignEndpoints.cs:15` — `endpoints.MapGet("/api/guest-invitations/{token}", async (string token, InvitationDesignHandler handler, HttpContext http, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationDesignEndpoints.cs:25` — `group.MapGet("", (Guid weddingId, InvitationDesignHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, ct));`
- `src/InviteMe.Api/Endpoints/InvitationDesignEndpoints.cs:26` — `group.MapPut("", (Guid weddingId, SaveInvitationDesign input, InvitationDesignHandler handler, CancellationToken ct) => handler.SaveAsync(weddingId, input, ct));`
- `src/InviteMe.Api/Endpoints/InvitationDesignEndpoints.cs:27` — `group.MapPost("/publish", (Guid weddingId, PublishInvitationDesign input, InvitationDesignHandler handler, CancellationToken ct) => handler.PublishAsync(weddingId, input, ct));`

## InvitationMessagingEndpoints.cs

- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:9` — `MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/invitation-messages").RequireAuthorization().WithTags("InvitationMessagingEndpoints"), "");`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:10` — `MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitation-messages")`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:16` — `group.MapGet("/draft", async (Guid weddingId, InvitationMessagingHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:22` — `group.MapPost("/draft/generate", async (Guid weddingId, GenerateInvitationDraft input, InvitationMessagingHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:26` — `group.MapPost("/draft/generate-sms", async (Guid weddingId, GenerateInvitationSmsDraft input, InvitationMessagingHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:30` — `group.MapPost("/sms-preflight", async (Guid weddingId, PreviewInvitationSmsRecipients input,`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:38` — `group.MapPut("/draft", async (Guid weddingId, SaveInvitationDraft input, InvitationMessagingHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:41` — `group.MapPost("/preview/{guestId:guid}", async (Guid weddingId, Guid guestId, InvitationMessagingHandler handler, HttpContext http, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:46` — `group.MapPost("/test-send/{guestId:guid}", async (Guid weddingId, Guid guestId, InvitationMessagingHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:51` — `group.MapPost("/send", async (Guid weddingId, QueueInvitationBatch input,`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:60` — `group.MapGet("/batches/{batchId:guid}", async (Guid weddingId, Guid batchId, InvitationMessagingHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/InvitationMessagingEndpoints.cs:63` — `group.MapPost("/batches/{batchId:guid}/retry", async (Guid weddingId, Guid batchId, InvitationMessagingHandler handler, CancellationToken ct) =>`

## InvitationWordingEndpoints.cs

- `src/InviteMe.Api/Endpoints/InvitationWordingEndpoints.cs:9` — `MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/invitation-wording").RequireAuthorization().WithTags("InvitationWordingEndpoints"), "");`
- `src/InviteMe.Api/Endpoints/InvitationWordingEndpoints.cs:10` — `MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitation-wording")`
- `src/InviteMe.Api/Endpoints/InvitationWordingEndpoints.cs:16` — `group.MapGet("", (Guid weddingId, InvitationWordingHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/InvitationWordingEndpoints.cs:18` — `group.MapPut("", (Guid weddingId, SaveWordingSettings input, InvitationWordingHandler handler, CancellationToken ct) => handler.SaveAsync(weddingId, input, ct))`
- `src/InviteMe.Api/Endpoints/InvitationWordingEndpoints.cs:20` — `group.MapPost("/preview", (Guid weddingId, PreviewWording input, InvitationWordingHandler handler, HttpContext http, CancellationToken ct) =>`

## MusicTrackEndpoints.cs

- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:19` — `var admin = endpoints.MapGroup("/api/admin/music-tracks").RequireAuthorization("PlatformAdmin").WithTags("Music Administration");`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:20` — `admin.MapGet("", (IMusicTrackStore store, CancellationToken ct, int page = 1, int pageSize = 25, string? search = null, bool? isActive = null) =>`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:22` — `admin.MapGet("/{id:guid}", (Guid id, IMusicTrackStore store, CancellationToken ct) => store.GetAsync(id, ct))`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:24` — `admin.MapPost("", ([FromForm] MusicUploadForm form, IMusicTrackStore store, IMusicFileStorage files,`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:28` — `admin.MapPut("/{id:guid}", (Guid id, [FromForm] MusicUploadForm form, IMusicTrackStore store, IMusicFileStorage files,`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:32` — `admin.MapPut("/{id:guid}/status", (Guid id, SetMusicTrackStatus input, IMusicTrackStore store, ICurrentUser user, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:34` — `endpoints.MapGet("/api/music-tracks", (IMusicTrackStore store, CancellationToken ct, int page = 1, int pageSize = 25, string? search = null) =>`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:36` — `endpoints.MapGet("/api/music-tracks/{id:guid}", async (Guid id, IMusicTrackStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/MusicTrackEndpoints.cs:41` — `endpoints.MapGet("/media/music/{key}", async (string key, IMusicFileStorage files, HttpContext context, CancellationToken ct) =>`

## NotificationEndpoints.cs

- `src/InviteMe.Api/Endpoints/NotificationEndpoints.cs:10` — `var group = endpoints.MapGroup("/api/notifications").RequireAuthorization().WithTags("Notifications");`
- `src/InviteMe.Api/Endpoints/NotificationEndpoints.cs:12` — `group.MapGet("", (NotificationHandler handler, CancellationToken ct, Guid? weddingId = null, bool unreadOnly = false,`
- `src/InviteMe.Api/Endpoints/NotificationEndpoints.cs:15` — `group.MapGet("/unread-count", async (NotificationHandler handler, CancellationToken ct, Guid? weddingId = null) =>`
- `src/InviteMe.Api/Endpoints/NotificationEndpoints.cs:18` — `group.MapPost("/{id:guid}/read", (Guid id, NotificationHandler handler, CancellationToken ct) => handler.MarkReadAsync(id, ct))`
- `src/InviteMe.Api/Endpoints/NotificationEndpoints.cs:20` — `group.MapPost("/read-all", (NotificationHandler handler, CancellationToken ct, Guid? weddingId = null) =>`

## PlanEndpoints.cs

- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:17` — `endpoints.MapGet("/api/plans", (PlanHandler h, CancellationToken ct) => h.PlansAsync(ct))`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:19` — `endpoints.MapGet("/api/weddings/{weddingId:guid}/plan", (Guid weddingId, PlanHandler h, CancellationToken ct) => h.WeddingPlanAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:24` — `var orders = endpoints.MapGroup("/api/weddings/{weddingId:guid}/plan-orders").RequireAuthorization().WithTags("Plans");`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:25` — `orders.MapPost("", async (Guid weddingId, CreatePlanOrder input, PlanOrderHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:33` — `orders.MapGet("", (Guid weddingId, PlanOrderHandler h, CancellationToken ct) => h.ListAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:35` — `orders.MapGet("/{orderId:guid}", (Guid weddingId, Guid orderId, PlanOrderHandler h, CancellationToken ct) => h.GetAsync(weddingId, orderId, ct))`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:37` — `orders.MapPost("/{orderId:guid}/cancel", (Guid weddingId, Guid orderId, PlanOrderHandler h, CancellationToken ct) => h.CancelAsync(weddingId, orderId, ct))`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:42` — `orders.MapPost("/{orderId:guid}/dev/simulate-payment", (Guid weddingId, Guid orderId, SimulatePlanPayment? input, PlanOrderHandler h,`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:48` — `var admin = endpoints.MapGroup("/api/admin").RequireAuthorization("PlatformAdmin").RequireAuthorization(AdminPolicyNames.PlansManage)`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:50` — `admin.MapGet("/plans", (AdminPlanHandler h, CancellationToken ct) => h.PlansAsync(ct))`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:52` — `admin.MapPut("/plans/{code}", (string code, UpdatePlan input, AdminPlanHandler h, CancellationToken ct) => h.UpdatePlanAsync(code, input, ct))`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:55` — `admin.MapGet("/plan-orders", (AdminPlanHandler h, CancellationToken ct, string? status = null, string? search = null, int page = 1,`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:58` — `admin.MapPost("/plan-orders/{orderId:guid}/approve", (Guid orderId, ResolvePlanOrder? input, AdminPlanHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:62` — `admin.MapPost("/plan-orders/{orderId:guid}/cancel", (Guid orderId, ResolvePlanOrder? input, AdminPlanHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:66` — `admin.MapGet("/plan-payments", (AdminPlanHandler h, CancellationToken ct, string? status = null, int page = 1, int pageSize = 25) =>`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:69` — `admin.MapPut("/weddings/{weddingId:guid}/plan", (Guid weddingId, GrantPlan input, AdminPlanHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/PlanEndpoints.cs:72` — `admin.MapGet("/plan-revenue", (AdminPlanHandler h, CancellationToken ct, DateTimeOffset? from = null, DateTimeOffset? to = null) =>`

## ReceptionManagementEndpoints.cs

- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:10` — `var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions").RequireAuthorization().WithTags("Receptions");`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:11` — `var recovery = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions").RequireAuthorization().WithTags("Receptions");`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:15` — `group.MapGet("", (Guid weddingId, ReceptionManagementHandler handler, CancellationToken ct) => handler.ListAsync(weddingId, ct));`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:16` — `group.MapGet("/{receptionId:guid}", (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, receptionId, ct));`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:17` — `group.MapPost("", async (Guid weddingId, CreateReception input, ReceptionManagementHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:22` — `group.MapPut("/{receptionId:guid}", (Guid weddingId, Guid receptionId, UpdateReception input, ReceptionManagementHandler handler, CancellationToken ct) => handler.UpdateAsync(weddingId, receptionId, input, ct));`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:23` — `group.MapDelete("/{receptionId:guid}", async (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:28` — `recovery.MapGet("/{receptionId:guid}/deletion-operation", async (Guid weddingId, Guid receptionId, ReceptionDeletionHandler handler, CancellationToken ct) => { var operation = await handler.LatestAsync(weddingId, receptionId, ct); return operation is null ? Results.Content("null", "application/json") : Results.Ok(operation); });`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:29` — `recovery.MapPost("/{receptionId:guid}/deletion-operations/{operationId:guid}/retry", (Guid weddingId, Guid receptionId, Guid operationId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.RetryScopedAsync(weddingId, receptionId, operationId, ct));`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:30` — `group.MapGet("/{receptionId:guid}/deletion-preview", (Guid weddingId, Guid receptionId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.PreviewAsync(weddingId, receptionId, ct));`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:31` — `group.MapPost("/{receptionId:guid}/deletions", async (Guid weddingId, Guid receptionId, DeleteReception input,`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:34` — `recovery.MapGet("/deletion-operations/{operationId:guid}", (Guid weddingId, Guid operationId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, operationId, ct));`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:35` — `recovery.MapPost("/deletion-operations/{operationId:guid}/retry", (Guid weddingId, Guid operationId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.RetryAsync(weddingId, operationId, ct));`
- `src/InviteMe.Api/Endpoints/ReceptionManagementEndpoints.cs:36` — `recovery.MapPost("/deletion-operations/{operationId:guid}/reconcile", (Guid weddingId, Guid operationId, ResolveReceptionDispatch input, ReceptionDeletionHandler handler, CancellationToken ct) => handler.ResolveAsync(weddingId, operationId, input, ct));`

## ReceptionScopeFilter.cs


## RsvpEndpoints.cs

- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:29` — `var guest = endpoints.MapGroup("/api/rsvp/{token}").AllowAnonymous().RequireRateLimiting(GuestRateLimitPolicy).WithTags("RSVP (Guest)");`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:30` — `guest.MapGet("", (string token, RsvpHandler h, CancellationToken ct) => h.PublicGetAsync(token, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:33` — `guest.MapPost("", async (string token, SubmitRsvp input, RsvpHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:38` — `guest.MapPut("", async (string token, SubmitRsvp input, RsvpHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:45` — `var host = endpoints.MapGroup("/api/weddings/{weddingId:guid}").RequireAuthorization().WithTags("RSVP (Host)");`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:48` — `var scoped = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}")`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:57` — `host.MapGet("/rsvp-settings", (Guid weddingId, RsvpHandler h, CancellationToken ct) => h.SettingsAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:60` — `host.MapPut("/rsvp-settings", (Guid weddingId, SaveRsvpSettings input, RsvpHandler h, CancellationToken ct) => h.SaveSettingsAsync(weddingId, input, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:63` — `host.MapPut("/rsvps/locks", (Guid weddingId, LockRsvps input, RsvpHandler h, CancellationToken ct) => h.LockAsync(weddingId, input, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:66` — `host.MapGet("/rsvps/requests", (Guid weddingId, RsvpHandler h, CancellationToken ct, string? status = null, int page = 1, int pageSize = 25) =>`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:70` — `host.MapPost("/rsvps/requests/{requestId:guid}/approve", (Guid weddingId, Guid requestId, RsvpHandler h, CancellationToken ct) => h.ResolveRequestAsync(weddingId, requestId, true, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:73` — `host.MapPost("/rsvps/requests/{requestId:guid}/reject", (Guid weddingId, Guid requestId, RsvpHandler h, CancellationToken ct) => h.ResolveRequestAsync(weddingId, requestId, false, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:77` — `host.MapGet("/rsvps/dashboard", (Guid weddingId, RsvpDashboardHandler h, CancellationToken ct, string? side = null, InviteMe.Domain.Guests.PlanningGroupKind? group = null) =>`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:81` — `host.MapGet("/rsvps/dashboard/guests", (Guid weddingId, RsvpDashboardHandler h, CancellationToken ct, string? side = null, InviteMe.Domain.Guests.PlanningGroupKind? group = null,`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:86` — `host.MapGet("/rsvps/dashboard/export", async (Guid weddingId, RsvpDashboardHandler h, HttpContext http, CancellationToken ct, string? side = null,`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:96` — `host.MapGet("/rsvps/{guestId:guid}", (Guid weddingId, Guid guestId, RsvpHandler h, CancellationToken ct) => h.GetAsync(weddingId, guestId, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:99` — `host.MapPut("/rsvps/{guestId:guid}", (Guid weddingId, Guid guestId, SubmitRsvp input, RsvpHandler h, CancellationToken ct) => h.SubmitAsync(weddingId, guestId, input, ct))`
- `src/InviteMe.Api/Endpoints/RsvpEndpoints.cs:103` — `host.MapPost("/rsvps/{guestId:guid}/acknowledge", (Guid weddingId, Guid guestId, RsvpHandler h, CancellationToken ct) =>`

## RsvpReminderEndpoints.cs

- `src/InviteMe.Api/Endpoints/RsvpReminderEndpoints.cs:14` — `var reminders = host.MapGroup("/rsvps/reminders").WithTags("RSVP (Host)");`
- `src/InviteMe.Api/Endpoints/RsvpReminderEndpoints.cs:15` — `reminders.MapGet("/summary", (Guid weddingId, RsvpReminderHandler h, CancellationToken ct) => h.SummaryAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/RsvpReminderEndpoints.cs:18` — `reminders.MapPut("/settings", (Guid weddingId, SaveRsvpReminderSettings input, RsvpReminderHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/RsvpReminderEndpoints.cs:23` — `reminders.MapGet("/preview", (Guid weddingId, RsvpReminderHandler h, CancellationToken ct) => h.PreviewAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/RsvpReminderEndpoints.cs:27` — `reminders.MapPost("/send", async (Guid weddingId, SendRsvpReminders? input, RsvpReminderHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/RsvpReminderEndpoints.cs:32` — `reminders.MapGet("", (Guid weddingId, RsvpReminderHandler h, CancellationToken ct, Guid? guestId = null, string? status = null,`
- `src/InviteMe.Api/Endpoints/RsvpReminderEndpoints.cs:40` — `reminders.MapPost("/run-now", (Guid weddingId, RsvpReminderHandler h, CancellationToken ct, DateTimeOffset? at = null) =>`

## TextbeeWebhookEndpoints.cs

- `src/InviteMe.Api/Endpoints/TextbeeWebhookEndpoints.cs:12` — `endpoints.MapPost("/api/webhooks/textbee", async (HttpContext context, TextbeeWebhookHandler handler, CancellationToken ct) =>`

## ThankYouMessageEndpoints.cs

- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:9` — `var host = endpoints.MapGroup("/api/weddings/{weddingId:guid}/ai/thank-you-messages")`
- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:11` — `host.MapGet("/recipients", (Guid weddingId, ThankYouMessageHandler handler, CancellationToken ct, Guid? receptionId = null, int page = 1, int pageSize = 100) =>`
- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:13` — `host.MapPost("/sms/generate", (Guid weddingId, GenerateThankYouSmsRequest input, ThankYouMessageHandler handler, CancellationToken ct) => handler.GenerateSmsAsync(weddingId, input, ct)).RequireRateLimiting("AiThankYouGeneration");`
- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:14` — `host.MapPost("/sms/preview", (Guid weddingId, ThankYouSmsPreviewRequest input, ThankYouMessageHandler handler, HttpContext http, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:16` — `host.MapPost("/send", async (Guid weddingId, QueueThankYouTemplateMessages input,`
- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:26` — `host.MapGet("/batches/{batchId:guid}", (Guid weddingId, Guid batchId, ThankYouMessageHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:29` — `host.MapPost("/batches/{batchId:guid}/retry", async (Guid weddingId, Guid batchId, ThankYouMessageHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouMessageEndpoints.cs:33` — `endpoints.MapGet("/api/guest-thank-you/{token}", async (string token, ThankYouMessageHandler handler, HttpContext http, CancellationToken ct) =>`

## ThankYouTemplateEndpoints.cs

- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:10` — `var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/ai/thank-you-templates")`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:12` — `group.MapPost("/generate", async (Guid weddingId, GenerateThankYouTemplate input, ThankYouTemplateHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:20` — `group.MapPost("/generate-options", async (Guid weddingId, GenerateThankYouTemplateOptions input, ThankYouTemplateHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:28` — `group.MapGet("", (Guid weddingId, ThankYouTemplateHandler handler, CancellationToken ct, int page = 1, int pageSize = 25) =>`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:31` — `group.MapGet("/{templateId:guid}", (Guid weddingId, Guid templateId, ThankYouTemplateHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:33` — `group.MapPut("/{templateId:guid}", (Guid weddingId, Guid templateId, UpdateThankYouTemplate input, ThankYouTemplateHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:36` — `group.MapPost("/{templateId:guid}/approve", (Guid weddingId, Guid templateId, ApproveThankYouTemplate input, ThankYouTemplateHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:39` — `group.MapPost("/{templateId:guid}/preview", async (Guid weddingId, Guid templateId, PreviewThankYouTemplate input,`
- `src/InviteMe.Api/Endpoints/ThankYouTemplateEndpoints.cs:46` — `group.MapDelete("/{templateId:guid}", async (Guid weddingId, Guid templateId, int expectedVersion, ThankYouTemplateHandler handler, CancellationToken ct) =>`

## WeddingAccessEndpoints.cs

- `src/InviteMe.Api/Endpoints/WeddingAccessEndpoints.cs:12` — `endpoints.MapGet("/api/weddings/{id:guid}/access", async (`

## WeddingMediaEndpoints.cs

- `src/InviteMe.Api/Endpoints/WeddingMediaEndpoints.cs:13` — `var host = endpoints.MapGroup("/api/weddings/{weddingId:guid}/media")`
- `src/InviteMe.Api/Endpoints/WeddingMediaEndpoints.cs:15` — `host.MapGet("", (Guid weddingId, WeddingMediaHandler h, CancellationToken ct) => h.ListAsync(weddingId, ct));`
- `src/InviteMe.Api/Endpoints/WeddingMediaEndpoints.cs:16` — `host.MapPost("/invitation-pages", async (Guid weddingId, [FromForm] WeddingMediaUploadForm form,`
- `src/InviteMe.Api/Endpoints/WeddingMediaEndpoints.cs:26` — `host.MapDelete("/{mediaId:guid}", async (Guid weddingId, Guid mediaId, WeddingMediaHandler h, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingMediaEndpoints.cs:30` — `host.MapPost("", async (Guid weddingId, [FromForm] WeddingMediaUploadForm form,`

## WeddingSetupEndpoints.cs

- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:20` — `var group = endpoints.MapGroup("/api/weddings").RequireAuthorization().WithTags("Wedding Setup");`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:21` — `group.MapDelete("/{weddingId:guid}", async (Guid weddingId, [FromBody] DeleteWeddingRequest input,`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:27` — `group.MapPost("", async (CreateWeddingInput input, WeddingSetupHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:33` — `group.MapGet("", async (WeddingListHandler handler, CancellationToken ct, int page = 1, int pageSize = 20,`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:37` — `group.MapGet("/{weddingId:guid}", async (Guid weddingId, WeddingSetupHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:40` — `group.MapPut("/{weddingId:guid}", async (Guid weddingId, UpdateWeddingInput input, WeddingSetupHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:44` — `group.MapGet("/check-slug", async ([FromQuery] string slug, [FromQuery] Guid? weddingId,`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:49` — `group.MapPost("/{weddingId:guid}/cover-image", async (Guid weddingId,`
- `src/InviteMe.Api/Endpoints/WeddingSetupEndpoints.cs:64` — `group.MapDelete("/{weddingId:guid}/cover-image", async (Guid weddingId, [FromQuery] int expectedVersion,`

## WeddingWebsiteEndpoints.cs

- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:15` — `var admin = endpoints.MapGroup("/api/admin/story-templates").WithTags("Wedding Story Templates (Admin)")`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:17` — `admin.MapGet("", (IStoryTemplateStore store, CancellationToken ct) => store.ListAdminAsync(ct))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:19` — `admin.MapGet("/{id:guid}", (Guid id, IStoryTemplateStore store, CancellationToken ct) => store.GetAdminAsync(id, ct))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:21` — `admin.MapPost("", async (CreateStoryTemplate input, IStoryTemplateStore store, ICurrentUser current, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:24` — `admin.MapPut("/{id:guid}/draft", (Guid id, SaveStoryTemplateDraft input, IStoryTemplateStore store, ICurrentUser current, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:27` — `admin.MapPost("/{id:guid}/publish", (Guid id, StoryTemplateVersion input, IStoryTemplateStore store, ICurrentUser current, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:30` — `admin.MapPost("/{id:guid}/archive", (Guid id, StoryTemplateVersion input, IStoryTemplateStore store, ICurrentUser current, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:33` — `admin.MapPost("/{id:guid}/unarchive", (Guid id, StoryTemplateVersion input, IStoryTemplateStore store, ICurrentUser current, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:36` — `admin.MapDelete("/{id:guid}", async (Guid id, int expectedVersion, IStoryTemplateStore store, ICurrentUser current, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:41` — `endpoints.MapGet("/api/story-templates", (IStoryTemplateStore store, CancellationToken ct) => store.ListPublicAsync(ct))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:43` — `endpoints.MapGet("/api/story-templates/{key}", async (string key, IStoryTemplateStore store, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:46` — `endpoints.MapGet("/api/story-template-meta/variants", () => Results.Ok(StoryTemplateContract.AllowedVariants))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:48` — `endpoints.MapGet("/api/story-template-meta/fonts", () => Results.Ok(StoryTemplateContract.AllowedFonts))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:50` — `var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/website").RequireAuthorization().WithTags("Wedding Website");`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:51` — `group.MapGet("", (Guid weddingId, WeddingWebsiteHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, ct));`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:52` — `group.MapPut("", (Guid weddingId, SaveWebsite input, WeddingWebsiteHandler handler, CancellationToken ct) => handler.SaveAsync(weddingId, input, ct));`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:53` — `group.MapPost("/publish", (Guid weddingId, WebsiteVersion input, WeddingWebsiteHandler handler, CancellationToken ct) => handler.PublishAsync(weddingId, input.ExpectedVersion, ct));`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:54` — `group.MapPost("/unpublish", (Guid weddingId, WebsiteVersion input, WeddingWebsiteHandler handler, CancellationToken ct) => handler.UnpublishAsync(weddingId, input.ExpectedVersion, ct));`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:55` — `group.MapGet("/versions", (Guid weddingId, WeddingWebsiteHandler handler, CancellationToken ct) => handler.ListVersionsAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:57` — `group.MapGet("/versions/{versionId:guid}", (Guid weddingId, Guid versionId, WeddingWebsiteHandler handler, CancellationToken ct) => handler.GetVersionAsync(weddingId, versionId, ct))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:59` — `group.MapPost("/versions/{versionId:guid}/restore", (Guid weddingId, Guid versionId, WebsiteVersion input, WeddingWebsiteHandler handler, CancellationToken ct) => handler.RestoreVersionAsync(weddingId, versionId, input.ExpectedVersion, ct))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:61` — `group.MapDelete("/wishes/{wishId:guid}", async (Guid weddingId, Guid wishId, StoryWishHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:66` — `group.MapDelete("/wishes/{wishId:guid}/comments/{commentId:guid}", async (Guid weddingId, Guid wishId, Guid commentId, StoryWishHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:71` — `var events = endpoints.MapGroup("/api/weddings/{weddingId:guid}/events").RequireAuthorization().WithTags("Wedding Events");`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:72` — `events.MapGet("", (Guid weddingId, WeddingEventHandler handler, CancellationToken ct) => handler.ListAsync(weddingId, ct))`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:74` — `events.MapPost("", async (Guid weddingId, SaveWeddingEvent input, WeddingEventHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:77` — `events.MapPut("/{eventKey}", (Guid weddingId, string eventKey, SaveWeddingEvent input, WeddingEventHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:79` — `events.MapDelete("/{eventKey}", async (Guid weddingId, string eventKey, WeddingEventHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:81` — `endpoints.MapGet("/api/public/weddings/{slug}", async (string slug, WeddingWebsiteHandler handler, HttpContext http, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:92` — `var publicWishes = endpoints.MapGroup("/api/public/weddings/{slug}/wishes")`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:94` — `publicWishes.MapGet("", (string slug, HttpRequest request, StoryWishHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:96` — `publicWishes.MapPost("", (string slug, SubmitStoryWish input, StoryWishHandler handler, CancellationToken ct) =>`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:98` — `publicWishes.MapGet("/{wishId:guid}/comments", (string slug, Guid wishId, int? skip, int? take,`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:100` — `publicWishes.MapPost("/{wishId:guid}/comments", (string slug, Guid wishId, SubmitStoryWishComment input,`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:102` — `publicWishes.MapPut("/{wishId:guid}/like", (string slug, Guid wishId, HttpRequest request,`
- `src/InviteMe.Api/Endpoints/WeddingWebsiteEndpoints.cs:105` — `publicWishes.MapDelete("/{wishId:guid}/like", (string slug, Guid wishId, HttpRequest request,`

## GuestPlanningStore.cs

- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:48` — `public async Task<PlanningImportPreview> CheckImportAsync(Guid weddingId, PlanningImport input, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:88` — `public async Task<CreatePlanningGuestOutcome> CreateAsync(Guid weddingId, Guid key, CreatePlanningGuest input,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:125` — `public async Task<ArchivePlanningGuestResult> ArchiveAsync(Guid weddingId, Guid guestId, int expectedVersion,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:172` — `public async Task<PlanningGuestDto> UpdateAsync(Guid weddingId, Guid guestId, UpdatePlanningGuest input, Guid actorId,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:205` — `public async Task<PlanningGuestDto> RestoreAsync(Guid weddingId, Guid guestId, int expectedVersion, Guid actorId,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:240` — `public async Task<PlanningImportOutcome> ImportAsync(Guid weddingId, Guid key, PlanningImport input, Guid actorId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:327` — `public Task<PlanningGuestPage> ListAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.PlanningGroupKind? group, CancellationToken ct) =>`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:330` — `public Task<IReadOnlyList<PlanningGroupKind>> ListGroupsAsync(Guid weddingId, CancellationToken ct,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:338` — `public async Task<PlanningGuestPage> ListScopedAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.PlanningGroupKind? group, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:341` — `public async Task<PlanningGuestPage> ListByArchiveStatusAsync(Guid weddingId, int page, int pageSize, string? search,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:358` — `public async Task<PlanningGuestDetail> DetailAsync(Guid weddingId, Guid guestId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:361` — `public async Task<PlanningGuestDetail> DetailWithArchiveAsync(Guid weddingId, Guid guestId, bool includeArchived, CancellationToken ct)`

## ReceptionStore.cs

- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:37` — `public Task<ReceptionGuest?> FindGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct) =>`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:45` — `public async Task<IReadOnlyList<ReceptionCandidate>> CandidatesAsync(Guid weddingId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:48` — `public async Task<IReadOnlyList<ReceptionCandidate>> CandidatesScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:77` — `public async Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid guestId, IReadOnlyList<Guid> placeIds, Guid actor,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:142` — `public Task<IReadOnlyList<CheckInPlaceStats>> PlaceStatsAsync(Guid weddingId, CancellationToken ct) => PlaceStatsScopedAsync(weddingId, ct, null);`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:144` — `public async Task<IReadOnlyList<CheckInPlaceStats>> PlaceStatsScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:169` — `public Task<Guid?> FindGuestIdByPlaceAsync(Guid weddingId, Guid placeId, CancellationToken ct) =>`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:179` — `public async Task<WalkInOutcome> AddWalkInAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/ReceptionStore.cs:298` — `public async Task<VoidedCheckIn?> VoidAsync(Guid weddingId, Guid placeId, Guid actor, string reason, CancellationToken ct)`

## RsvpStore.cs

- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:39` — `public async Task<RsvpDto> PublicGetAsync(string token, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:47` — `public async Task<RsvpDto> GetAsync(Guid weddingId, Guid guestId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:54` — `public async Task<PagedResult<RsvpRequestDto>> RequestsAsync(Guid weddingId, string status, PageRequest page, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:66` — `public async Task<RsvpSettingsDto> SettingsAsync(Guid weddingId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:80` — `public async Task<RsvpDashboardData> DashboardAsync(Guid weddingId, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:125` — `public async Task<RsvpWriteResult> PublicSubmitAsync(string token, SubmitRsvp input, RsvpWriteMode mode, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:139` — `public async Task<RsvpWriteResult> SubmitAsync(Guid weddingId, Guid guestId, Guid actor, SubmitRsvp input, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:337` — `public async Task<RsvpWriteResult> ResolveRequestAsync(Guid weddingId, Guid requestId, Guid actor, bool approve, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:363` — `public async Task<RsvpWriteResult> AcknowledgeAsync(Guid weddingId, Guid guestId, Guid actor, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:382` — `public async Task<LockRsvpsResult> LockAsync(Guid weddingId, Guid actor, LockRsvps input, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/Rsvps/RsvpStore.cs:409` — `public async Task<RsvpSettingsDto> SaveSettingsAsync(Guid weddingId, SaveRsvpSettings input, Guid actor, CancellationToken ct)`

## PlanningSeatingStore.cs

- `src/InviteMe.Infrastructure/Persistence/Adapters/PlanningSeatingStore.cs:15` — `public Task<PlanningSeatingDto> GetAsync(Guid weddingId, CancellationToken ct) => GetScopedAsync(weddingId, ct, null);`
- `src/InviteMe.Infrastructure/Persistence/Adapters/PlanningSeatingStore.cs:16` — `public async Task<PlanningSeatingDto> GetScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/PlanningSeatingStore.cs:25` — `public Task<PlanningSeatingDto> ChangeAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct) => ChangeScopedAsync(weddingId, input, ct, null);`
- `src/InviteMe.Infrastructure/Persistence/Adapters/PlanningSeatingStore.cs:26` — `public async Task<PlanningSeatingDto> ChangeScopedAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/PlanningSeatingStore.cs:223` — `public async Task<PlanningSeatingDto> ArrangeAsync(Guid weddingId, ArrangeSeating input, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/PlanningSeatingStore.cs:254` — `public async Task<PlanningSeatingDto> GenerateAsync(Guid weddingId, GenerateSeating input, CancellationToken ct)`

## InvitationMessagingStore.cs

- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:18` — `public async Task<InvitationDraftDto?> GetDraftAsync(Guid weddingId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:24` — `public async Task<InvitationWeddingContext?> WeddingContextAsync(Guid weddingId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:49` — `public async Task<InvitationDraftDto> SaveDraftAsync(Guid weddingId, Guid actorId, SaveInvitationDraft input,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:89` — `public async Task<InvitationDraftDto> SaveSmsDraftAsync(Guid weddingId, Guid actorId, int expectedVersion,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:132` — `public async Task<InvitationRecipient?> FindRecipientAsync(Guid weddingId, Guid guestId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:139` — `public async Task<IReadOnlyList<InvitationRecipient>> FindRecipientsAsync(Guid weddingId,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:150` — `public async Task<InvitationBatchWriteResult> QueueAsync(Guid weddingId, Guid actorId, string idempotencyKey,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:278` — `public async Task<InvitationSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:303` — `public async Task<int> RetryFailedAsync(Guid weddingId, Guid batchId, Guid actorId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:334` — `public async Task RecordTestSendAsync(Guid weddingId, Guid guestId, Guid actorId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:341` — `public async Task<IReadOnlyList<InvitationOutboundMessage>> ClaimDueAsync(Guid leaseId, int limit, CancellationToken ct,`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:381` — `public async Task<bool> CanDispatchAsync(Guid jobId, Guid leaseId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:390` — `public Task MarkAcceptedAsync(Guid jobId, Guid leaseId, string providerName, string providerMessageId, CancellationToken ct) =>`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:393` — `public Task MarkSimulatedAsync(Guid jobId, Guid leaseId, string providerMessageId, CancellationToken ct) =>`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:396` — `public Task MarkUnknownAsync(Guid jobId, Guid leaseId, string code, CancellationToken ct) =>`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:416` — `public async Task MarkSentAsync(Guid jobId, Guid leaseId, string? providerMessageId, CancellationToken ct)`
- `src/InviteMe.Infrastructure/Persistence/Adapters/InvitationMessagingStore.cs:433` — `public async Task MarkFailedAsync(Guid jobId, Guid leaseId, string code, bool retry, CancellationToken ct)`
