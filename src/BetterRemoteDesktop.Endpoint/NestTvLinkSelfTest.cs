using BetterRemoteDesktop;
using System.Security.Cryptography;
using System.Text;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestTvLinkSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "brd-tv-link-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        int checks = 0, source = 0;
        var now = DateTimeOffset.UtcNow;
        try
        {
            var host = new Enrollment("tv-fixture-enrolled", "TV enrolled fixture", EndpointConfig.NewKey(), EndpointConfig.NewKey(),
                RelayUrl: "ws://127.0.0.1:47991/relay");
            using var accounts = new NestAccounts(Path.Combine(root, "nest.bin"),
                findHost: id => id == host.Id ? host : null, inventory: () => [host], sessionClock: () => now);
            const string password = "synthetic-tv-link-password";
            (int Status, NestReply Reply) Call(NestCommand command, string? token = null) =>
                accounts.Execute(command, token, "fixture-" + ++source);
            string Login(string username, bool register = false) =>
                Call(new(register ? "register" : "login", username, password)).Reply.Login?.Token ??
                    throw new InvalidOperationException("Fixture Nest login failed.");
            (int Status, NestTvLink? Link) Link(string op, string? token, NestTvLink? link = null)
            {
                var result = Call(new("tv-link-" + op, TvLink: link), token);
                return (result.Status, result.Reply.TvLink);
            }
            void Check(bool valid, string name)
            {
                if (!valid) throw new InvalidOperationException(name);
                checks++;
                Console.WriteLine("PASS " + name);
            }

            var tv = Login("fixture-tv-user", true);
            var phone = Login("fixture-tv-user");
            var otherPhone = Login("fixture-tv-user");
            var stranger = Login("fixture-stranger", true);
            var profile = new NestProfile(Guid.NewGuid(), "TV fixture workstation",
                new("192.0.2.10", 47990, new string('B', 64), "fixture-desktop-access"));
            Check(Call(new("add", Profile: profile), phone).Status == 200, "existing account can save a fixture desktop");
            Check(Link("offer", null).Status == 401, "TV pairing requires an existing Nest sign-in");
            var offer = Link("offer", tv).Link!;
            Check(offer is { State: "waiting", Code.Length: 8 }, "the TV gets a short-lived pairing code");
            Check(Link("join", stranger, new(Code: offer.Code)).Status == 404, "another Nest account cannot redeem the TV code");
            Check(Link("join", tv, new(Code: offer.Code)).Status == 409, "the same login cannot act as both TV and phone");
            Check(Link("join", phone, new(Code: offer.Code)).Link is { State: "linked", Code: null }, "a second login of the same account can link");
            Check(Link("join", otherPhone, new(Code: offer.Code)).Status == 404, "the same TV code cannot pair a second phone");
            Check(Link("join", phone, new(Code: offer.Code)).Link?.Id == offer.Id, "the paired phone can safely recover an uncertain join reply");
            string desktop = profile.Id.ToString();
            Check(Link("update", tv, new(offer.Id, Machines: [desktop], Active: desktop)).Status == 403, "the TV cannot publish phone desktop selections");
            var updated = Link("update", phone, new(offer.Id, Machines: [desktop, "denied-host"], Active: "denied-host")).Link;
            Check(updated is { Machines: [var only], Active: var active } && only == desktop && active == desktop, "Nest filters machine IDs through the common account");
            Check(Link("state", otherPhone, new(offer.Id)).Link is { State: "closed" }, "an unrelated device session cannot read the link");
            Check(Link("state", tv, new(offer.Id)).Link?.Machines is [var shown] && shown == desktop, "TV reads the linked desktop IDs without profile credentials");
            Check(Call(new("remove", Id: profile.Id), phone).Status == 200, "fixture desktop access was removed");
            Check(Link("state", tv, new(offer.Id)).Link?.Machines is [], "a removed machine stops being presented");
            Check(Call(new("host-register", HostId: host.Id, Target: new("192.0.2.11", 47990, new string('C', 64)),
                HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey).Status == 200, "a normal Host registers");
            Check(accounts.GrantAccess(new("grant-access", Username: "fixture-tv-user", HostId: host.Id)).Item1 == 200,
                "the existing account receives an enrolled Host grant");
            Check(Link("update", phone, new(offer.Id, Machines: [host.Id], Active: host.Id)).Link?.Machines is [var enrolled] &&
                enrolled == host.Id, "an enrolled machine appears using its Nest machine ID");
            Check(accounts.RevokeAccountMachine(new("account-machine-revoke", Username: "fixture-tv-user", HostId: host.Id)).Status == 200 &&
                Link("state", tv, new(offer.Id)).Link?.Machines is [], "revoking a Host grant removes that desktop from TV presentation");
            Check(Link("close", phone, new(offer.Id)).Link is { State: "closed" } &&
                Link("state", tv, new(offer.Id)).Link is { State: "closed" }, "unlinking on either device closes the other side");

            offer = Link("offer", tv).Link!;
            Check(Link("join", phone, new(Code: offer.Code)).Status == 200, "both devices can establish a fresh link");
            Check(Call(new("logout"), phone).Status == 200 && Link("state", tv, new(offer.Id)).Link is { State: "closed" },
                "sign-out revokes the presentation link");
            offer = Link("offer", tv).Link!;
            now += TimeSpan.FromSeconds(21);
            Check(Link("join", otherPhone, new(Code: offer.Code)).Status == 404, "a TV that stops polling cannot be paired with a stale code");
            offer = Link("offer", tv).Link!;
            Check(Link("join", otherPhone, new(Code: offer.Code)).Status == 200, "a current pairing can begin after timeout");
            now += TimeSpan.FromSeconds(21);
            Check(Link("state", tv, new(offer.Id)).Link is { State: "closed" }, "a lost device ends the linked presentation");

            (int Status, NestTvLink? Link) Cast(string op, string? token, NestTvLink? link = null)
            {
                var result = Call(new("tv-cast-" + op, TvLink: link), token);
                return (result.Status, result.Reply.TvLink);
            }
            var caster = Login("fixture-tv-user");
            var castProfile = profile with { Id = Guid.NewGuid() };
            var alternate = profile with { Id = Guid.NewGuid(), Name = "Alternate fixture" };
            desktop = castProfile.Id.ToString();
            Check(Call(new("add", Profile: castProfile), caster).Status == 200 &&
                Call(new("add", Profile: alternate), caster).Status == 200, "the cast fixture has two selectable desktop tabs");
            Check(Cast("ready", null, new(Cast: new(Name: "Living Room TV"))).Status == 401, "receiver discovery requires authentication");
            Cast("ready", tv, new(Cast: new(Name: "Living Room TV")));
            var receiver = Cast("list", caster).Link!.Cast!.Targets!.Single();
            Check(receiver.Name == "Living Room TV" && Cast("list", stranger).Link?.Cast?.Targets is [],
                "only distinct sessions in the receiver's account can discover it");
            Check(Cast("start", stranger, new(Cast: new(receiver.Id, Machine: desktop))).Status == 403 &&
                Cast("start", caster, new(Cast: new(receiver.Id, Machine: "unknown"))).Status == 403,
                "casting requires current access to the exact selected desktop");
            var pending = Cast("start", caster, new(Cast: new(receiver.Id, Machine: desktop))).Link!;
            Check(pending is { State: "pending", Machines: [] } &&
                Cast("ready", tv, new(Cast: new(Name: "Living Room TV"))).Link is { State: "pending", Cast.Name: "TV fixture workstation" },
                "the selected TV receives a consent prompt and no desktop before approval");
            Check(Cast("reply", caster, new(pending.Id, Cast: new(Accept: true))).Status == 403 &&
                Cast("reply", otherPhone, new(pending.Id, Cast: new(Accept: true))).Link is { State: "closed" },
                "neither the casting phone nor another session can approve for the TV");
            Check(Cast("reply", tv, new(pending.Id, Cast: new(Accept: true))).Link is { State: "linked", Machines: [var selected] } && selected == desktop,
                "approval shows exactly the requested tab");
            Check(Cast("list", caster, new(pending.Id, Cast: new(Machine: desktop, Paused: true))).Link?.Cast is { Paused: true, PauseReady: false },
                "keyboard opening requests a still frame before shared text zoom");
            Check(Cast("ready", tv, new(pending.Id, Cast: new(Name: "Living Room TV", Machine: desktop, PauseReady: true))).Link?.Cast is
                { Paused: true, PauseReady: true } && Cast("list", caster).Link?.Cast?.PauseReady == true,
                "only the current receiver acknowledges the still frame for the exact cast");
            Check(Cast("list", caster, new(pending.Id, Cast: new(Machine: desktop))).Link?.Cast is { Paused: false, PauseReady: false },
                "closing the keyboard resumes the cast and clears the acknowledgement");
            string next = alternate.Id.ToString();
            Check(Cast("start", caster, new(Cast: new(receiver.Id, Machine: next))).Link?.Machines is [var switched] && switched == next,
                "an approved phone can switch the TV to another exact tab");
            Check(Call(new("remove", Id: alternate.Id), caster).Status == 200 &&
                Cast("ready", tv, new(Cast: new(Name: "Living Room TV"))).Link is { State: "closed" },
                "revoking the selected desktop stops casting");
            pending = Cast("start", caster, new(Cast: new(receiver.Id, Machine: desktop))).Link!;
            Check(Cast("reply", tv, new(pending.Id, Cast: new(Accept: false))).Link is { State: "closed" } &&
                Cast("list", caster).Link is { State: "closed" }, "declining ends the cast without presenting any desktop");
            Cast("away", tv);
            Check(Cast("list", caster).Link?.Cast?.Targets is [] &&
                Cast("start", caster, new(Cast: new(receiver.Id, Machine: desktop))).Status == 404, "a TV leaving Watcher disappears immediately");
            Cast("ready", tv, new(Cast: new(Name: "Living Room TV")));
            now += TimeSpan.FromSeconds(16);
            Check(Cast("list", caster).Link?.Cast?.Targets is [], "a disconnected receiver expires even without a departure notification");

            Check(accounts.GrantAccess(new("grant-access", Username: "fixture-tv-user", HostId: host.Id)).Item1 == 200,
                "the phone has a current grant for the nearby cast");
            using var castKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string receiverKey = Convert.ToBase64String(castKey.ExportSubjectPublicKeyInfo());
            var receiverId = Guid.NewGuid();
            const string relay = "wss://fixture.example/relay";
            NestCommand start = new("tv-nearby-cast-start", RelayUrl: relay,
                TvLink: new(Cast: new(receiverId, Machine: host.Id, ReceiverKey: receiverKey)));
            Check(Call(start, stranger).Status == 403, "a different phone account cannot cast an unassigned host");
            var offerResult = Call(start, caster).Reply.TvLink!;
            Check(offerResult is { State: "pending", Cast: { Endpoint: null, Sender: null } }, "nearby cast sends only an invitation before the TV approves");
            string Sign(ECDsa key) => Convert.ToBase64String(key.SignData(
                Encoding.UTF8.GetBytes($"bird-tv-cast-v1\n{offerResult.Id:D}\n{relay}"),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            string SignInbox(ECDsa key) => Convert.ToBase64String(key.SignData(
                Encoding.UTF8.GetBytes($"bird-tv-cast-inbox-v1\n{receiverId:D}"),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            NestCommand inbox = new("tv-nearby-cast-receiver-inbox", TvLink: new(Cast: new(receiverId)));
            NestCommand deliver = new("tv-nearby-cast-deliver", TvLink: new(offerResult.Id));
            Check(Call(inbox, SignInbox(castKey)).Reply.TvLink is { State: "closed" } &&
                Call(deliver, stranger).Reply.TvLink is { State: "closed" } &&
                Call(inbox, SignInbox(castKey)).Reply.TvLink is { State: "closed" },
                "only the phone that owns the cast can send it through the Nest inbox");
            Check(Call(deliver, caster).Reply.TvLink is { State: "pending", Cast.Endpoint: null } &&
                Call(inbox, SignInbox(wrongKey)).Reply.TvLink is { State: "closed" } &&
                Call(inbox, Sign(castKey)).Reply.TvLink is { State: "closed" },
                "Nest fallback requires the advertised TV key and an inbox-specific signature");
            var inboxOffer = Call(inbox, SignInbox(castKey)).Reply.TvLink;
            Check(inboxOffer?.Id == offerResult.Id && inboxOffer is { State: "pending", Cast: { Endpoint: null, Sender: null } } &&
                inboxOffer.Cast.InviteRelay == relay, "signed-out Perch reads the exact pending invitation through Nest");
            NestCommand accept = new("tv-nearby-cast-receiver-reply", TvLink: new(offerResult.Id, Cast: new(Accept: true)));
            Check(Call(accept, tv).Reply.TvLink is { State: "closed" } &&
                Call(accept, Sign(wrongKey)).Reply.TvLink is { State: "closed" } &&
                Call(accept, SignInbox(castKey)).Reply.TvLink is { State: "closed" },
                "an account login or a different TV key cannot claim this invitation");
            var tvAccess = Call(accept, Sign(castKey)).Reply.TvLink!;
            Check(tvAccess is { State: "linked", Cast.Endpoint: { Route: "cloud" } } &&
                NestProtocol.IsPresentationKey(tvAccess.Cast.Endpoint.Token) &&
                accounts.SeedGrant(host.Id, tvAccess.Cast.Endpoint.Token) == offerResult.Id &&
                accounts.SeedGrant("other-host", tvAccess.Cast.Endpoint.Token) is null,
                "the signed-out TV receives only one temporary view-only Host credential");
            var pauseCast = new NestCommand("tv-nearby-cast-state", TvLink: new(offerResult.Id, Cast: new(Machine: host.Id, Paused: true)));
            Check(Call(pauseCast, caster).Reply.TvLink?.Cast is { Paused: true, PauseReady: false, Endpoint: null },
                "the phone requests the still frame without receiving the TV credential");
            var stillReady = new NestCommand("tv-nearby-cast-receiver-state", TvLink: new(offerResult.Id, Cast: new(Machine: host.Id, PauseReady: true)));
            Check(Call(stillReady, Sign(castKey)).Reply.TvLink?.Cast?.PauseReady == true &&
                Call(pauseCast, caster).Reply.TvLink?.Cast?.PauseReady == true, "the selected TV acknowledges the still frame");
            string? sender = tvAccess.Cast?.Sender;
            Check(sender?.Length == 64 &&
                Call(inbox, SignInbox(castKey)).Reply.TvLink is { State: "closed" },
                "accepted casts leave the inbox and return an opaque phone identity only to the receiver");
            Call(new("tv-nearby-cast-close", TvLink: new(offerResult.Id)), caster);
            offerResult = Call(start, caster).Reply.TvLink!;
            var stateRequest = new NestCommand("tv-nearby-cast-receiver-state", TvLink: new(offerResult.Id));
            Check(Call(stateRequest, Sign(castKey)).Reply.TvLink?.Cast?.Sender == sender,
                "a new cast from the same signed-in phone retains its remembered identity");
            Call(new("tv-nearby-cast-close", TvLink: new(offerResult.Id)), caster);
            var anotherCaster = Login("fixture-tv-user");
            offerResult = Call(start, anotherCaster).Reply.TvLink!;
            Check(Call(stateRequest with { TvLink = new(offerResult.Id) }, Sign(castKey)).Reply.TvLink?.Cast?.Sender is { Length: 64 } otherSender &&
                otherSender != sender, "another phone login of the same account has a distinct identity");
            Call(new("tv-nearby-cast-close", TvLink: new(offerResult.Id)), anotherCaster);
            var device = start with { TvLink = start.TvLink! with { Cast = start.TvLink.Cast! with { SenderKey = Guid.NewGuid() } } };
            offerResult = Call(device, caster).Reply.TvLink!;
            var deviceReply = Call(stateRequest with { TvLink = new(offerResult.Id) }, Sign(castKey)).Reply.TvLink?.Cast;
            Check(deviceReply is { Sender.Length: 64, SenderKey: null } && deviceReply.Sender != sender && deviceReply.SessionSender == sender,
                "the receiver can migrate existing approval to a private installation identity");
            Check(Call(new("tv-nearby-cast-state", TvLink: new(offerResult.Id)), caster).Reply.TvLink?.Cast is
                { Sender: null, SessionSender: null, SenderKey: null }, "the phone never receives the receiver's trust values");
            Call(new("tv-nearby-cast-close", TvLink: new(offerResult.Id)), caster);
            offerResult = Call(device, anotherCaster).Reply.TvLink!;
            Check(Call(stateRequest with { TvLink = new(offerResult.Id) }, Sign(castKey)).Reply.TvLink?.Cast?.Sender == deviceReply?.Sender,
                "the same phone remains recognizable across Nest sign-ins");
            Call(new("tv-nearby-cast-close", TvLink: new(offerResult.Id)), anotherCaster);
            var differentDevice = device with { TvLink = device.TvLink! with { Cast = device.TvLink.Cast! with { SenderKey = Guid.NewGuid() } } };
            offerResult = Call(differentDevice, anotherCaster).Reply.TvLink!;
            Check(Call(stateRequest with { TvLink = new(offerResult.Id) }, Sign(castKey)).Reply.TvLink?.Cast?.Sender != deviceReply?.Sender,
                "a separate installation of the same Nest account still requires approval");
            Call(new("logout"), anotherCaster);
            offerResult = Call(start, caster).Reply.TvLink!;
            tvAccess = Call(accept with { TvLink = new(offerResult.Id, Cast: new(Accept: true)) }, Sign(castKey)).Reply.TvLink!;
            Check(Call(new("logout"), caster).Status == 200 &&
                accounts.SeedGrant(host.Id, tvAccess!.Cast!.Endpoint!.Token) is null, "the phone signing out revokes the cast's Host access");
            Console.WriteLine($"Nest TV link tests passed: {checks}.");
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(root).StartsWith("brd-tv-link-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
    }
}
