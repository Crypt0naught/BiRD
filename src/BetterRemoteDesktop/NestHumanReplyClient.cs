namespace BetterRemoteDesktop;

public sealed class NestHumanReplyRejectedException(string message) : IOException(message);

// One explicit send or one read-only receipt lookup. No retries or account changes are performed here.
public static class NestHumanReplyClient
{
    public static async Task<NestMessageReceipt> Send(Func<NestCommand, CancellationToken, Task<NestReply>> request,
        Guid originalMessage, Guid recipient, Guid requestId, string text, CancellationToken ct)
    {
        if (originalMessage == Guid.Empty || recipient == Guid.Empty || requestId == Guid.Empty)
            throw new ArgumentException("Supply an original message, participant recipient and caller-generated request UUID.");
        return Receipt(await request(new("message-reply", HumanReply: new(originalMessage, recipient, requestId, text)), ct), requestId);
    }

    public static async Task<NestMessageReceipt> Lookup(Func<NestCommand, CancellationToken, Task<NestReply>> request,
        Guid requestId, CancellationToken ct)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("Supply the original reply request UUID.");
        return Receipt(await request(new("message-reply-receipt", Id: requestId), ct), requestId);
    }

    private static NestMessageReceipt Receipt(NestReply reply, Guid requestId) =>
        reply.Collaboration?.MessageReceipt is { } receipt && receipt.MessageId == requestId ? receipt :
        throw new IOException("Nest did not confirm this reply request. Its outcome is uncertain; check the same UUID without resending.");
}
