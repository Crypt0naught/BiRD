namespace BetterRemoteDesktop;

internal static partial class NestCli
{
    private sealed record DeviceRequest(string Relay, NestDeviceLink Link);
    private static async Task DeviceLogin(string command, Options options, CancellationToken ct)
    {
        if (command == "nest-link-start")
        {
            string request = Path.GetFullPath(options.Required("request-file"));
            if (File.Exists(request)) throw new ArgumentException("Choose an unused private request path.");
            string relay = options.Get("nest-url", NestProtocol.DefaultRelay);
            _ = NestProtocol.AccountUri(relay);
            var link = (await Send(relay, new NestCommand("device-login-start", DeviceLink: new(Name: options.Required("name"))), null, ct)).DeviceLink
                ?? throw new IOException("Nest does not support device sign-in.");
            if (link.Secret?.Length != 64 || link.Code is not { Length: 12 } || !Guid.TryParseExact(link.Id, "N", out _) ||
                link.Name != options.Required("name") || link.Expires is not { } expiry || expiry <= DateTimeOffset.UtcNow)
                throw new IOException("Invalid device sign-in request.");
            Identity.ProtectDirectory(Path.GetDirectoryName(request)!);
            PrivateNestFile.WriteNew(request, new DeviceRequest(relay, link), PrivateLimit);
            Program.Print(new { link.Code, link.Name, link.Expires, state = "awaiting_approval" });
            return;
        }
        if (command == "nest-link-approve")
        {
            var session = ReadSession(options.Required("session"));
            var approved = (await Send(session.Relay, new NestCommand("device-login-approve",
                DeviceLink: new(Code: options.Required("code"), Name: options.Required("name"))), session.Login.Token, ct)).DeviceLink
                ?? throw new IOException("Nest did not return a device approval.");
            Program.Print(new { approved.Code, approved.Name, approved.Expires, approved.State });
            return;
        }
        if (command != "nest-link-claim") throw new ArgumentException("Unknown device sign-in operation.");
        string output = Path.GetFullPath(options.Required("session"));
        string expectedUser = options.Required("username");
        if (expectedUser.Length is < 3 or > 32 || !char.IsAsciiLetterOrDigit(expectedUser[0]) ||
            expectedUser.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Supply the existing Nest username.");
        if (File.Exists(output)) throw new ArgumentException("Choose an unused local session path; existing sessions are not overwritten by device sign-in.");
        var pending = PrivateNestFile.Read<DeviceRequest>(options.Required("request-file"), PrivateLimit) ?? throw new IOException("Device request unavailable.");
        if (pending.Link.Expires is not { } pendingExpiry || pendingExpiry <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Device request expired. Start a new approval explicitly.");
        var login = (await Send(pending.Relay, new NestCommand("device-login-claim",
            DeviceLink: new(Id: pending.Link.Id, Secret: pending.Link.Secret)), null, ct)).Login ?? throw new IOException("Nest did not return a device sign-in.");
        if (!string.Equals(login.Username, expectedUser, StringComparison.OrdinalIgnoreCase) || login.MustChange || login.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Device approval did not match the expected existing account.");
        Identity.ProtectDirectory(Path.GetDirectoryName(output)!);
        using (var held = await SessionWriteLock(output, ct))
            PrivateNestFile.WriteNew(output, new Session(pending.Relay, login), PrivateLimit);
        Program.Print(new { login.Username, login.Expires });
    }
}
