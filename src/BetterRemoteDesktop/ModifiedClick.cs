namespace BetterRemoteDesktop;

internal static class ModifiedClick
{
    internal const string Operation = "modified-click-v1";

    internal static ushort[] Keys(string[] modifiers)
    {
        if (modifiers.Length is < 1 or > 3) throw new ArgumentException("Use Ctrl, Shift, Alt or a combination for click modifiers.");
        var keys = modifiers.Select(modifier => modifier?.Trim().ToLowerInvariant() switch
        {
            "ctrl" or "control" => (ushort)KeysCode.Control,
            "shift" => (ushort)KeysCode.Shift,
            "alt" => (ushort)KeysCode.Alt,
            _ => throw new ArgumentException("Click modifiers must be Ctrl, Shift or Alt.")
        }).ToArray();
        if (keys.Distinct().Count() != keys.Length) throw new ArgumentException("Click modifiers must not repeat.");
        return keys;
    }

    internal static Request Apply(Request request, string[]? modifiers)
    {
        if (modifiers is null or { Length: 0 }) return request;
        if (request.Op != "click") throw new ArgumentException("Use modifiers with click.");
        _ = Keys(modifiers);
        return request with { Op = Operation, Modifiers = modifiers };
    }

    internal static void RequireSupport(Request request, bool supported)
    {
        if (request.Op == Operation && !supported)
            throw new InvalidOperationException("Update this Host to BiRD 1.0.58 or later to use modifier-click.");
    }

    private enum KeysCode : ushort { Shift = 0x10, Control = 0x11, Alt = 0x12 }
}
