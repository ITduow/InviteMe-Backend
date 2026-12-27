using InviteMe.Api.Authentication;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.Weddings;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace InviteMe.Api.Endpoints;

internal sealed class AccountAvatarUploadForm
{
    public IFormFile? Image { get; set; }
}

internal static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccounts(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/auth").WithTags("Accounts");

        group.MapPost("/register", async (RegisterAccount input, AccountHandler handler, CancellationToken ct) =>
        {
            var account = await handler.RegisterAsync(input, ct);
            return Results.Created("/api/auth/me", account);
        }).AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/login", async (LoginAccount input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var session = await handler.LoginAsync(input, ct);
            RefreshTokenCookie.Append(context.Response, session.IssuedRefresh);
            return Results.Ok(session.Token);
        }).AddEndpointFilter<AuthOriginFilter>().AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/google", async (GoogleLogin input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var session = await handler.LoginWithGoogleAsync(input, ct);
            RefreshTokenCookie.Append(context.Response, session.IssuedRefresh);
            return Results.Ok(session.Token);
        }).AddEndpointFilter<AuthOriginFilter>().AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/refresh", async (AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var refreshToken = RefreshTokenCookie.Read(context.Request);
            try
            {
                var session = await handler.RefreshAsync(new RefreshSession(refreshToken ?? string.Empty), ct);
                RefreshTokenCookie.Append(context.Response, session.IssuedRefresh);
                return Results.Ok(session.Token);
            }
            catch (ApplicationProblemException ex) when (ex.Code == "INVALID_REFRESH_TOKEN")
            {
                RefreshTokenCookie.Delete(context.Response);
                throw;
            }
        }).AddEndpointFilter<AuthOriginFilter>().AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/forgot-password", async (ForgotPassword input, AccountHandler handler, CancellationToken ct) =>
        {
            await handler.ForgotPasswordAsync(input, ct);
            return Results.Accepted();
        }).AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/reset-password", async (ResetPassword input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            await handler.ResetPasswordAsync(input, ct);
            RefreshTokenCookie.Delete(context.Response);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/confirm-email", async (ConfirmEmail input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            await handler.ConfirmEmailAsync(input, ct);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/resend-confirmation", async (ResendConfirmation input, AccountHandler handler, CancellationToken ct) =>
        {
            await handler.ResendConfirmationAsync(input, ct);
            return Results.Accepted();
        }).AllowAnonymous().RequireRateLimiting("auth");

        group.MapPost("/change-password", async (ChangePassword input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            await handler.ChangePasswordAsync(input, ct);
            RefreshTokenCookie.Delete(context.Response);
            return Results.NoContent();
        }).RequireAuthorization().RequireRateLimiting("auth");

        group.MapGet("/me", async (AccountHandler handler, CancellationToken ct) =>
        {
            var account = await handler.MeAsync(ct);
            return Results.Ok(account);
        }).RequireAuthorization();

        group.MapPut("/me", async (UpdateProfile input, AccountHandler handler, CancellationToken ct) =>
        {
            var account = await handler.UpdateProfileAsync(input, ct);
            return Results.Ok(account);
        }).RequireAuthorization();

        const long avatarRequestLimit = UploadLimits.MaxImageRequestBytes;
        group.MapPost("/me/avatar", async (
            [FromForm] AccountAvatarUploadForm? form,
            AccountAvatarHandler handler,
            IOptions<WeddingMediaOptions> mediaOptions,
            ImageUploadLimit limit,
            CancellationToken ct) =>
        {
            var image = form?.Image;
            if (image is null)
            {
                throw new ApplicationProblemException(ProblemKind.BadRequest, "AVATAR_IMAGE_REQUIRED", "An image file is required.");
            }

            await using var stream = image.OpenReadStream();
            var account = await handler.UploadAsync(stream, image.Length, limit.Bytes, mediaOptions.Value.AllowedFormats, ct);
            return Results.Ok(account);
        }).RequireAuthorization().RequireRateLimiting("account-avatar-upload").DisableAntiforgery()
            .WithMetadata(
                new RequestSizeLimitAttribute(avatarRequestLimit),
                new RequestFormLimitsAttribute { MultipartBodyLengthLimit = avatarRequestLimit })
            .Produces<AccountDto>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(413).ProducesProblem(429);

        group.MapDelete("/me/avatar", async (AccountAvatarHandler handler, CancellationToken ct) =>
        {
            var account = await handler.RemoveAsync(ct);
            return Results.Ok(account);
        }).RequireAuthorization().RequireRateLimiting("auth")
            .Produces<AccountDto>().ProducesProblem(401);

        group.MapPost("/logout", async (AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            var bearerToken = ExtractBearerToken(context.Request);
            var refreshToken = RefreshTokenCookie.Read(context.Request);
            try
            {
                await handler.LogoutAsync(bearerToken, refreshToken, ct);
                RefreshTokenCookie.Delete(context.Response);
                return Results.NoContent();
            }
            catch (ApplicationProblemException)
            {
                RefreshTokenCookie.Delete(context.Response);
                throw;
            }
        }).AddEndpointFilter<AuthOriginFilter>().AllowAnonymous();

        group.MapDelete("/account", async ([Microsoft.AspNetCore.Mvc.FromBody] DeleteAccount? input, AccountHandler handler,
            InviteMe.Application.Ports.Authentication.ICurrentUser currentUser,
            InviteMe.Api.Hubs.ReceptionRealtimeRegistry registry,
            Microsoft.AspNetCore.SignalR.IHubContext<InviteMe.Api.Hubs.WeddingHub> hub,
            InviteMe.Application.Features.Seating.Planning.ISeatingDragLeaseService leases,
            HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var deletingUserId = currentUser.UserId;
            await handler.DeleteAccountAsync(input ?? new DeleteAccount(), ct);
            if (deletingUserId is { } uid && uid != Guid.Empty)
            {
                var memberships = registry.RemoveUser(uid);
                foreach (var (_, connectionId, grp) in memberships)
                    await hub.Groups.RemoveFromGroupAsync(connectionId, grp, CancellationToken.None);
                foreach (var (weddingId, connectionId) in memberships.Select(x => (x.WeddingId, x.ConnectionId)).Distinct())
                    leases.Disconnect(connectionId, weddingId);
            }
            RefreshTokenCookie.Delete(context.Response);
            return Results.NoContent();
        }).RequireAuthorization().RequireRateLimiting("auth");

        // Mobile native clients (Flutter) store rotating refresh tokens in device Keychain/Keystore
        // instead of browser HttpOnly cookies, so they use dedicated JSON token endpoints.
        var mobile = endpoints.MapGroup("/api/mobile/auth").WithTags("Mobile Accounts");

        mobile.MapPost("/login", async (LoginAccount input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await handler.LoginMobileAsync(input, ct));
        }).AllowAnonymous().RequireRateLimiting("auth")
            .Produces<MobileAuthSessionDto>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(429);

        mobile.MapPost("/google", async (GoogleLogin input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await handler.LoginWithGoogleMobileAsync(input, ct));
        }).AllowAnonymous().RequireRateLimiting("auth")
            .Produces<MobileAuthSessionDto>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(429);

        mobile.MapPost("/refresh", async (RefreshSession input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var session = await handler.RefreshAsync(input, ct);
            return Results.Ok(new MobileRefreshDto(session.AccessToken, session.ExpiresIn, session.RefreshToken, session.RefreshExpiresIn));
        }).AllowAnonymous().RequireRateLimiting("auth")
            .Produces<MobileRefreshDto>().ProducesProblem(401).ProducesProblem(429);

        mobile.MapPost("/logout", async ([FromBody] MobileLogoutRequest? input, AccountHandler handler, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var bearerToken = ExtractBearerToken(context.Request);
            await handler.LogoutAsync(bearerToken, input?.RefreshToken, ct);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("auth")
            .Produces(StatusCodes.Status204NoContent);

        return endpoints;
    }

    private static string? ExtractBearerToken(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(auth))
        {
            return null;
        }

        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return "\0invalid";
        }

        var token = auth["Bearer ".Length..].Trim();
        return string.IsNullOrEmpty(token) ? "\0invalid" : token;
    }
}
