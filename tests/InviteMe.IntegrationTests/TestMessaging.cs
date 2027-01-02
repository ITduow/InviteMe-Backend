using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Infrastructure.Notifications;

namespace InviteMe.IntegrationTests;

/// <summary>
/// E-mail and SMS always succeed in integration tests unless a test says otherwise:
/// no message ever reaches a real SMTP server or SMS gateway, and every message is recorded.
/// </summary>
internal sealed class RecordingChannelSender : IInvitationChannelSender
{
    private readonly Lock _gate = new();
    private readonly List<InvitationOutboundMessage> _messages = [];

    /// <summary>A snapshot of the messages sent so far, in sending order.</summary>
    public IReadOnlyList<InvitationOutboundMessage> Messages
    {
        get { lock (_gate) return [.. _messages]; }
    }

    /// <summary>Set to false to simulate that no e-mail or SMS channel is configured.</summary>
    public bool Available { get; set; } = true;

    /// <summary>Set to true to make the next send fail once with a confirmed transient transport error.</summary>
    public bool FailNext { get; set; }

    /// <summary>When set, every send to this recipient fails with a transport error regardless of claim order.</summary>
    public string? FailRecipient { get; set; }

    public bool IsAvailable(string channel) => Available && (channel is "EMAIL" or "SMS");

    public string ProviderNameFor(string channel) => channel == "SMS" ? "TEST_SMS" : "SMTP";

    public Task<InvitationDeliveryReceipt> SendAsync(InvitationOutboundMessage message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (FailRecipient is { } target && string.Equals(message.Recipient, target, StringComparison.OrdinalIgnoreCase))
                throw new InvitationDeliveryException("SMTP_UNAVAILABLE", transient: true);
            if (FailNext)
            {
                FailNext = false;
                throw new InvitationDeliveryException("SMTP_UNAVAILABLE", transient: true);
            }
            _messages.Add(message);
        }
        return Task.FromResult(new InvitationDeliveryReceipt($"test-{message.JobId:N}"));
    }
}

internal static class TestProcessEnvironment
{
    /// <summary>
    /// Runs before any test: the API must not load the developer's local .env (real SMTP, AI keys, insecure dev cookies)
    /// into the test host. See Program.cs.
    /// </summary>
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Test assembly: the variable must be set before WebApplicationFactory starts the API.")]
    internal static void SkipLocalDotEnv() => Environment.SetEnvironmentVariable("INVITEME_SKIP_DOTENV", "true");
}
