using System.Text.Json;

namespace BetterRemoteDesktop;

public static partial class Program
{
    private static async Task RequestCliControl(Remote remote, Options options, CancellationToken ct)
    {
        if (!remote.SupportsAgentControlRequests)
            throw new InvalidOperationException("Update this Host to BiRD 1.0.59 or later to request CLI control.");
        var proof = options.Has("session") && remote.ControlChallenge is { } challenge
            ? await NestCli.ControlProof(options.Required("session"), challenge, ct) : null;
        var state = (await remote.Call(new Request(ControlLease.RequestTransfer, ControlProof: proof), ct))
            .Deserialize<ControlState>(Wire.Json) ?? throw new InvalidDataException("Invalid control state.");
        if (state.Waiting) Console.Error.WriteLine("{\"state\":\"waiting-for-control\"}");
        while (!state.Granted && state.Waiting)
        {
            await Task.Delay(250, ct);
            state = (await remote.Call(new Request(ControlLease.Poll), ct)).Deserialize<ControlState>(Wire.Json)
                ?? throw new InvalidDataException("Invalid control state.");
        }
        if (!state.Granted) throw new InvalidOperationException(state.Notice ?? "Control request was denied or expired.");
    }

    private static async Task RegisterCli(Remote remote, Options options, string kind, CancellationToken ct)
    {
        // Local Windows names are display hints. Only Nest's nonce-bound proof
        // may identify the account in Host presence and persisted activity.
        var proof = options.Has("session") && remote.ControlChallenge is { } challenge
            ? await NestCli.ControlProof(options.Required("session"), challenge, ct) : null;
        await remote.Call(new Request(ViewerRegistry.Register, Text: Environment.UserName, ClientKind: kind, ControlProof: proof), ct);
    }
}
