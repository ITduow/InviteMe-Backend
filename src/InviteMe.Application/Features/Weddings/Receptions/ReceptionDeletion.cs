using InviteMe.Application.Common.Errors;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;

namespace InviteMe.Application.Features.Weddings.Receptions;

public sealed record ReceptionDeletionOptions(bool Enabled, bool CompatibilityValidated, bool WorkerEnabled);
public sealed record ReceptionDeletionImpact(Guid ReceptionId, string ReceptionType, int ReceptionVersion, string PreviewHash,
    int Guests, int InvitedPlaces, int Tables, int CurrentGuestPlaces, int ProjectedGuestPlaces, int CurrentTables, int ProjectedTables,
    int InvitationJobs, int ThankYouJobs, int FinancialRecords, bool AdmissionEnabled);
public sealed record DeleteReception(int ExpectedVersion, string PreviewHash, string ConfirmationType, bool Acknowledged);
public sealed record ResolveReceptionDispatch(Guid JobId, string Kind, Guid? ExpectedAttemptId, string Outcome,
    string ProofReference, bool ProviderReconciled, string? ProviderMessageId = null);
public sealed record ReceptionDispatchIssue(Guid JobId, string Kind, Guid AttemptId, Guid LeaseId, DateTimeOffset? AdmittedAt, string? Resolution);
public sealed record ReceptionDeletionStatus(Guid Id, Guid WeddingId, Guid ReceptionId, string Stage, int Version, int AttemptCount,
    string? ErrorCode, DateTimeOffset? NextAttemptAt, DateTimeOffset? CompletedAt, IReadOnlyList<ReceptionDispatchIssue>? Dispatches = null);
public interface IReceptionDeletionStore
{
    Task<ReceptionDeletionStatus?> LatestAsync(Guid weddingId, Guid receptionId, CancellationToken ct);
    Task<ReceptionDeletionImpact> PreviewAsync(Guid weddingId, Guid receptionId, CancellationToken ct);
    Task<ReceptionDeletionStatus> RequestAsync(Guid weddingId, Guid receptionId, Guid owner, string key, DeleteReception input, CancellationToken ct);
    Task<ReceptionDeletionStatus> GetAsync(Guid weddingId, Guid operationId, CancellationToken ct);
    Task<ReceptionDeletionStatus> RetryAsync(Guid weddingId, Guid operationId, Guid owner, CancellationToken ct);
    Task<ReceptionDeletionStatus> ResolveAsync(Guid weddingId, Guid operationId, Guid owner, ResolveReceptionDispatch input, CancellationToken ct);
    Task<IReadOnlyList<Guid>> PendingAsync(int limit, CancellationToken ct);
    Task ProcessAsync(Guid operationId, CancellationToken ct);
}
public interface IReceptionLifecyclePublisher
{
    Task FencedAsync(Guid weddingId, Guid receptionId, Guid operationId, CancellationToken ct);
    Task DeletedAsync(Guid weddingId, Guid receptionId, Guid operationId, CancellationToken ct);
}

public sealed class ReceptionDeletionHandler(IReceptionDeletionStore store, IWeddingAccessReader access, ICurrentUser current)
{
    private async Task<Guid> Owner(Guid weddingId, CancellationToken ct)
    {
        var actor = current.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var grant = await access.FindAsync(weddingId, actor, ct);
        if (grant is null || !grant.IsOwner(actor)) throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the wedding owner can delete a reception.");
        return actor;
    }
    public async Task<ReceptionDeletionStatus?> LatestAsync(Guid w, Guid r, CancellationToken ct) { await Owner(w, ct); return await store.LatestAsync(w, r, ct); }
    public async Task<ReceptionDeletionStatus> RetryScopedAsync(Guid w, Guid r, Guid operation, CancellationToken ct)
    { var current = await GetAsync(w, operation, ct); if (current.ReceptionId != r) throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_DELETION_NOT_FOUND", "Deletion is unavailable."); return await RetryAsync(w, operation, ct); }
    public async Task<ReceptionDeletionImpact> PreviewAsync(Guid w, Guid r, CancellationToken ct) { await Owner(w, ct); return await store.PreviewAsync(w, r, ct); }
    public async Task<ReceptionDeletionStatus> RequestAsync(Guid w, Guid r, string? key, DeleteReception input, CancellationToken ct)
    {
        var owner = await Owner(w, ct);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 100 || input.PreviewHash?.Length != 64 || input.ExpectedVersion < 1 || !input.Acknowledged)
            throw new FluentValidation.ValidationException("Review the current impact and explicitly acknowledge permanent deletion.");
        return await store.RequestAsync(w, r, owner, key, input, ct);
    }
    public async Task<ReceptionDeletionStatus> GetAsync(Guid w, Guid operation, CancellationToken ct) { await Owner(w, ct); return await store.GetAsync(w, operation, ct); }
    public async Task<ReceptionDeletionStatus> RetryAsync(Guid w, Guid operation, CancellationToken ct) => await store.RetryAsync(w, operation, await Owner(w, ct), ct);
    public async Task<ReceptionDeletionStatus> ResolveAsync(Guid w, Guid operation, ResolveReceptionDispatch input, CancellationToken ct)
    {
        var owner = await Owner(w, ct);
        if (!input.ProviderReconciled || input.Outcome is not ("NOT_SENT" or "SENT" or "ACCEPTED") || string.IsNullOrWhiteSpace(input.ProofReference) || input.ProofReference.Length > 500 ||
            (input.Outcome == "ACCEPTED" && string.IsNullOrWhiteSpace(input.ProviderMessageId)))
            throw new FluentValidation.ValidationException("Record a verified provider outcome and its evidence reference. This action never resends a message.");
        return await store.ResolveAsync(w, operation, owner, input, ct);
    }
}
