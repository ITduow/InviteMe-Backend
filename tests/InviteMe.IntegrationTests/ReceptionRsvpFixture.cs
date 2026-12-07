using System.Net.Http.Json;
using InviteMe.Application.Features.Weddings.Receptions;

namespace InviteMe.IntegrationTests;

internal static class ReceptionRsvpFixture
{
    internal static async Task<ReceptionDto> Open(HttpClient owner, Guid weddingId, Guid receptionId)
    {
        var root = $"/api/weddings/{weddingId}/receptions/{receptionId}";
        var reception = (await owner.GetFromJsonAsync<ReceptionDto>(root))!;
        var response = await owner.PutAsJsonAsync(root + "/rsvp-window",
            new { expectedVersion = reception.Version, opensAt = DateTimeOffset.UtcNow.AddMinutes(-1), locked = false });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ReceptionDto>())!;
    }
}
