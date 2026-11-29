using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestIdentitySelfTest
{
    internal static async Task Run()
    {
        int checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }

        // 1. RFC 6238 SHA-1 TOTP official reference vectors ("12345678901234567890")
        byte[] rfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");
        Check(NestTotp.ComputeCode(rfcSecret, 59L / 30L) == "287082", "RFC 6238 TOTP test vector t=59");
        Check(NestTotp.ComputeCode(rfcSecret, 1111111109L / 30L) == "081804", "RFC 6238 TOTP test vector t=1111111109");
        string b32 = NestTotp.EncodeBase32(rfcSecret);
        Check(NestTotp.DecodeBase32(b32).SequenceEqual(rfcSecret), "RFC 4648 Base32 round-trip");
        Check(NestTotp.BuildOtpAuthUri("BiRD Nest", "alice", b32).StartsWith("otpauth://totp/", StringComparison.Ordinal), "otpauth URI formatted");

        string root = Path.Combine(Path.GetTempPath(), "bird-identity-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        try
        {
            var fakeNow = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
            string endpointPath = Path.Combine(root, "endpoint.json");
            string accountsPath = Path.Combine(root, "nest.bin");
            new EndpointConfig(EndpointConfig.NewKey(), [], [], []).Save(endpointPath);

            // 2. TOTP enrollment, replay protection, recovery code consumption, and MFA policy enforcement.
            using (var accounts = new NestAccounts(accountsPath, sessionClock: () => fakeNow, endpointConfigPath: endpointPath))
            {
                var reg = accounts.Execute(new("register", "alice", "identity-fixture-pass-1"), null, "192.0.2.10");
                var aliceLogin = reg.Reply.Login;
                Check(reg.Status == 200 && aliceLogin is not null, "user registered for MFA test");
                string aliceToken = aliceLogin!.Token;

                var start = accounts.Execute(new("mfa-enroll-start"), aliceToken, "192.0.2.10");
                string? secretB32 = start.Reply.Mfa?.Secret;
                Check(start.Status == 200 && secretB32 is { Length: > 20 }, "mfa-enroll-start returns Base32 secret");
                byte[] secretBytes = NestTotp.DecodeBase32(secretB32!);

                var badConfirm = accounts.Execute(new("mfa-enroll-confirm", TotpCode: "000000"), aliceToken, "192.0.2.10");
                Check(badConfirm.Status == 401, "mfa-enroll-confirm rejects invalid TOTP code");

                string firstCode = NestTotp.ComputeCode(secretBytes, NestTotp.CurrentStep(fakeNow));
                var confirm = accounts.Execute(new("mfa-enroll-confirm", TotpCode: firstCode), aliceToken, "192.0.2.10");
                Check(confirm.Status == 200 && confirm.Reply.Mfa is { Enabled: true, RecoveryCodes.Length: 10 },
                    "mfa-enroll-confirm activates MFA and returns 10 single-use recovery codes");
                string[] recoveryCodes = confirm.Reply.Mfa!.RecoveryCodes!;

                var missingMfaLogin = accounts.Execute(new("login", "alice", "identity-fixture-pass-1"), null, "192.0.2.11");
                Check(missingMfaLogin.Status == 401 && missingMfaLogin.Reply.MfaRequired == true,
                    "password login without TOTP code returns HTTP 401 with MfaRequired=true");

                var replayLogin = accounts.Execute(new("login", "alice", "identity-fixture-pass-1", TotpCode: firstCode), null, "192.0.2.11");
                Check(replayLogin.Status == 401, "replayed TOTP code from same/prior time-step is rejected");

                fakeNow = fakeNow.AddSeconds(30);
                string nextCode = NestTotp.ComputeCode(secretBytes, NestTotp.CurrentStep(fakeNow));
                var validMfaLogin = accounts.Execute(new("login", "alice", "identity-fixture-pass-1", TotpCode: nextCode), null, "192.0.2.11");
                Check(validMfaLogin.Status == 200 && validMfaLogin.Reply.Login is not null, "next-step TOTP code completes login");

                var recoveryLogin = accounts.Execute(new("login", "alice", "identity-fixture-pass-1", TotpCode: recoveryCodes[0]), null, "192.0.2.12");
                Check(recoveryLogin.Status == 200 && recoveryLogin.Reply.Login is not null, "single-use recovery code signs in");
                var recoveryReuse = accounts.Execute(new("login", "alice", "identity-fixture-pass-1", TotpCode: recoveryCodes[0]), null, "192.0.2.12");
                Check(recoveryReuse.Status == 401, "reused recovery code is rejected");

                // Brute-force TOTP lockout check (4 more wrong attempts after recoveryReuse => locked out).
                for (int i = 0; i < 4; i++)
                    _ = accounts.Execute(new("login", "alice", "identity-fixture-pass-1", TotpCode: "000001"), null, "192.0.2.13");
                var lockedOut = accounts.Execute(new("login", "alice", "identity-fixture-pass-1", TotpCode: recoveryCodes[1]), null, "192.0.2.13");
                Check(lockedOut.Status == 429, "repeated TOTP failures trigger per-account lockout");

                // Admin mfa-reset clears MFA and lockout cleanly.
                var adminReset = accounts.Admin(new("mfa-reset", "alice"));
                Check(adminReset.Accounts.Single(a => a.Username == "alice").MfaEnabled == false, "admin mfa-reset clears MFA flag");
                var afterReset = accounts.Execute(new("login", "alice", "identity-fixture-pass-1"), null, "192.0.2.13");
                Check(afterReset.Status == 200, "account signs in with password only after admin mfa-reset");

                // Admin role policy test ("admins").
                var regAdmin = accounts.Execute(new("register", "bobadmin", "identity-fixture-pass-2"), null, "192.0.2.14");
                string bobToken = regAdmin.Reply.Login!.Token;
                accounts.Admin(new("role", "bobadmin", "Admin"));
                accounts.Admin(new("mfa-policy", MfaPolicy: "admins"));
                var blockedList = accounts.Execute(new("list"), bobToken, "192.0.2.14");
                Check(blockedList.Status == 403, "mfa-policy=admins blocks unenrolled Admin from list until MFA enrolled");
                var bobStart = accounts.Execute(new("mfa-enroll-start"), bobToken, "192.0.2.14");
                string bobCode = NestTotp.ComputeCode(NestTotp.DecodeBase32(bobStart.Reply.Mfa!.Secret!), NestTotp.CurrentStep(fakeNow));
                Check(accounts.Execute(new("mfa-enroll-confirm", TotpCode: bobCode), bobToken, "192.0.2.14").Status == 200,
                    "Admin completes MFA enrollment under mfa-policy=admins");
                Check(accounts.Execute(new("list"), bobToken, "192.0.2.14").Status == 200,
                    "Admin regains full access immediately after MFA enrollment");
                fakeNow = fakeNow.AddSeconds(30);
                string bobCode2 = NestTotp.ComputeCode(NestTotp.DecodeBase32(bobStart.Reply.Mfa.Secret!), NestTotp.CurrentStep(fakeNow));
                Check(accounts.Execute(new("mfa-disable", TotpCode: bobCode2), bobToken, "192.0.2.14").Status == 403,
                    "mfa-policy=admins forbids Admin from disabling MFA");
            }

            // 3. Full OIDC Discovery + JWKS (ES256 & RS256) + PKCE S256 loop against RelayServer.
            using var rsa = RSA.Create(2048);
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string idpSubject = "sub-entra-1001";
            string idpEmail = "dana@contoso.com";
            string idpGroup = "bird-admins";
            string useAlg = "ES256";
            bool tamperSig = false;
            string overrideNonce = "";
            string overrideIss = "";

            string idpIssuer = "";
            string? expectedChallenge = null;
            string? pendingNonce = null;
            string? pendingRedirect = null;
            string? pendingState = null;

            var idpBuilder = WebApplication.CreateBuilder();
            idpBuilder.Logging.ClearProviders();
            idpBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var idp = idpBuilder.Build();
            idp.MapGet("/.well-known/openid-configuration", () => Results.Json(new
            {
                issuer = idpIssuer,
                authorization_endpoint = idpIssuer + "/authorize",
                token_endpoint = idpIssuer + "/token",
                jwks_uri = idpIssuer + "/jwks.json"
            }));
            idp.MapGet("/jwks.json", () =>
            {
                var rsaPub = rsa.ExportParameters(false);
                var ecPub = ecdsa.ExportParameters(false);
                return Results.Json(new
                {
                    keys = new object[]
                    {
                        new
                        {
                            kty = "RSA",
                            use = "sig",
                            alg = "RS256",
                            kid = "rsa1",
                            n = NestOidcAuth.Base64UrlEncode(rsaPub.Modulus!),
                            e = NestOidcAuth.Base64UrlEncode(rsaPub.Exponent!)
                        },
                        new
                        {
                            kty = "EC",
                            use = "sig",
                            alg = "ES256",
                            kid = "ec1",
                            crv = "P-256",
                            x = NestOidcAuth.Base64UrlEncode(ecPub.Q.X!),
                            y = NestOidcAuth.Base64UrlEncode(ecPub.Q.Y!)
                        }
                    }
                });
            });
            idp.MapGet("/authorize", (HttpContext ctx) =>
            {
                string method = ctx.Request.Query["code_challenge_method"].ToString();
                if (method != "S256") return Results.BadRequest("Expected S256 PKCE");
                expectedChallenge = ctx.Request.Query["code_challenge"].ToString();
                pendingNonce = ctx.Request.Query["nonce"].ToString();
                pendingRedirect = ctx.Request.Query["redirect_uri"].ToString();
                pendingState = ctx.Request.Query["state"].ToString();
                string callbackUrl = $"{pendingRedirect}?state={Uri.EscapeDataString(pendingState)}&code=authcode-123";
                return Results.Redirect(callbackUrl);
            });
            idp.MapPost("/token", async (HttpContext ctx) =>
            {
                var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
                string verifier = form["code_verifier"].ToString();
                string actualChallenge = NestOidcAuth.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                if (actualChallenge != expectedChallenge) return Results.BadRequest(new { error = "invalid_grant" });

                long nowS = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string kid = useAlg == "ES256" ? "ec1" : "rsa1";
                string jwtHeader = NestOidcAuth.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = useAlg, typ = "JWT", kid }));
                string jwtPayload = NestOidcAuth.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    iss = string.IsNullOrEmpty(overrideIss) ? idpIssuer : overrideIss,
                    aud = "bird-client-id",
                    sub = idpSubject,
                    nonce = string.IsNullOrEmpty(overrideNonce) ? pendingNonce : overrideNonce,
                    iat = nowS - 5,
                    exp = nowS + 300,
                    email = idpEmail,
                    email_verified = true,
                    preferred_username = idpEmail,
                    groups = new[] { idpGroup }
                }));
                byte[] input = Encoding.ASCII.GetBytes(jwtHeader + "." + jwtPayload);
                byte[] sig = useAlg switch
                {
                    "ES256" => ecdsa.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation),
                    "RS256" => rsa.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                    _ => []
                };
                if (tamperSig && sig.Length > 0) sig[0] ^= 0xff;
                string idToken = jwtHeader + "." + jwtPayload + "." + NestOidcAuth.Base64UrlEncode(sig);
                return Results.Json(new { access_token = "unused", token_type = "Bearer", id_token = idToken });
            });
            await idp.StartAsync();
            idpIssuer = idp.Urls.Single().TrimEnd('/');

            int FreePort()
            {
                using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                l.Start();
                return ((IPEndPoint)l.LocalEndpoint).Port;
            }
            int publicPort = FreePort();
            int adminPort = FreePort();
            string relayConfig = Path.Combine(root, "relay-endpoint.json");
            var cfg = new EndpointConfig(EndpointConfig.NewKey(), [], [], []);
            cfg.Save(relayConfig);
            await using var relay = new RelayServer(relayConfig).Create("127.0.0.1", publicPort, adminPort);
            await relay.StartAsync();

            Uri publicBase = new($"http://127.0.0.1:{publicPort}");
            Uri adminBase = new($"http://127.0.0.1:{adminPort}");

            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            var adminReq = new HttpRequestMessage(HttpMethod.Post, new Uri(adminBase, "/admin/identity"))
            {
                Content = JsonContent.Create(new
                {
                    mfaPolicy = "optional",
                    oidc = new
                    {
                        enabled = true,
                        providerName = "Entra ID Fixture",
                        issuer = idpIssuer,
                        clientId = "bird-client-id",
                        clientSecret = "fixture-secret",
                        allowJitProvisioning = true,
                        allowedDomains = new[] { "contoso.com" },
                        adminGroupClaim = "groups",
                        adminGroupValue = "bird-admins"
                    }
                }, options: Wire.Json)
            };
            adminReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.AdminKey);
            var adminResp = await client.SendAsync(adminReq);
            Check(adminResp.IsSuccessStatusCode, "admin /admin/identity configures OIDC SSO");

            var getIdentity = new HttpRequestMessage(HttpMethod.Get, new Uri(adminBase, "/admin/identity"));
            getIdentity.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.AdminKey);
            string getIdentityJson = await (await client.SendAsync(getIdentity)).Content.ReadAsStringAsync();
            Check(getIdentityJson.Contains("\"hasClientSecret\":true") && !getIdentityJson.Contains("fixture-secret"),
                "/admin/identity redacts clientSecret from reads");

            var methodsResp = await client.PostAsJsonAsync(new Uri(publicBase, "/relay"), new NestCommand("auth-methods"), Wire.Json);
            var methodsReply = await methodsResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
            Check(methodsReply?.AuthMethods is { OidcEnabled: true, OidcProviderName: "Entra ID Fixture" },
                "auth-methods advertises enabled SSO provider");

            // Valid ES256 SSO login -> JIT account created with Admin role from groups claim!
            var oidcStartResp = await client.PostAsJsonAsync(new Uri(publicBase, "/relay"), new NestCommand("oidc-login-start"), Wire.Json);
            var oidcStart = (await oidcStartResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json))?.OidcLink!;
            Check(oidcStart.Id is not null && oidcStart.Secret is not null && oidcStart.AuthorizeUrl is not null, "oidc-login-start issues link");

            var step1 = await client.GetAsync(oidcStart.AuthorizeUrl);
            Check(step1.StatusCode == HttpStatusCode.Found && step1.Headers.Location is not null, "Nest /relay/auth/oidc/start redirects to IdP");
            var step2 = await client.GetAsync(step1.Headers.Location);
            Check(step2.StatusCode == HttpStatusCode.Found && step2.Headers.Location is not null, "Mock IdP redirects back to Nest callback with code");
            var step3 = await client.GetAsync(step2.Headers.Location);
            Check(step3.StatusCode == HttpStatusCode.OK, "Nest /relay/auth/oidc/callback exchanges PKCE code & verifies ES256 ID token");

            var oidcClaimResp = await client.PostAsJsonAsync(new Uri(publicBase, "/relay"),
                new NestCommand("oidc-login-claim", OidcLink: new NestOidcLink(Id: oidcStart.Id, Secret: oidcStart.Secret)), Wire.Json);
            var oidcClaim = await oidcClaimResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
            Check(oidcClaim?.Login is { Username: "dana", Role: "Admin" },
                "oidc-login-claim completes SSO login with JIT provisioning and Admin group promotion");

            // Password login blocked for SSO account (returns 401/403 with no Login session).
            var pwdBlockResp = await client.PostAsJsonAsync(new Uri(publicBase, "/relay"),
                new NestCommand("login", "dana", "anything-12-characters"), Wire.Json);
            var pwdBlockReply = await pwdBlockResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
            Check((pwdBlockResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) && pwdBlockReply?.Login is null,
                "password login rejected for SSO-provisioned account");

            // Disallowed domain rejected via RS256 path.
            useAlg = "RS256";
            idpSubject = "sub-evil-999";
            idpEmail = "attacker@evil.example";
            var evilStart = (await (await client.PostAsJsonAsync(new Uri(publicBase, "/relay"), new NestCommand("oidc-login-start"), Wire.Json))
                .Content.ReadFromJsonAsync<NestReply>(Wire.Json))!.OidcLink!;
            var r1 = await client.GetAsync(evilStart.AuthorizeUrl);
            var r2 = await client.GetAsync(r1.Headers.Location);
            var r3 = await client.GetAsync(r2.Headers.Location);
            Check(r3.StatusCode == HttpStatusCode.Unauthorized, "disallowed email domain rejected at OIDC callback");
            var evilClaim = await client.PostAsJsonAsync(new Uri(publicBase, "/relay"),
                new NestCommand("oidc-login-claim", OidcLink: new NestOidcLink(Id: evilStart.Id, Secret: evilStart.Secret)), Wire.Json);
            Check(evilClaim.StatusCode == HttpStatusCode.Unauthorized, "oidc-login-claim reports domain rejection without creating user");

            // Tampered signature rejected & alg:none rejected.
            foreach (var badMode in new[] { "tamper", "alg-none", "bad-nonce", "bad-iss" })
            {
                useAlg = badMode == "alg-none" ? "none" : "RS256";
                tamperSig = badMode == "tamper";
                overrideNonce = badMode == "bad-nonce" ? "wrong-nonce" : "";
                overrideIss = badMode == "bad-iss" ? "https://wrong.issuer.invalid" : "";
                idpSubject = "sub-entra-1001";
                idpEmail = "dana@contoso.com";

                var s = (await (await client.PostAsJsonAsync(new Uri(publicBase, "/relay"), new NestCommand("oidc-login-start"), Wire.Json))
                    .Content.ReadFromJsonAsync<NestReply>(Wire.Json))!.OidcLink!;
                var b1 = await client.GetAsync(s.AuthorizeUrl);
                var b2 = await client.GetAsync(b1.Headers.Location);
                var b3 = await client.GetAsync(b2.Headers.Location);
                Check(b3.StatusCode == HttpStatusCode.Unauthorized, $"rejected malformed OIDC token mode: {badMode}");
            }

            // Verify backup & restore preserves MFA + SSO metadata cleanly.
            using (var reopened = new NestAccounts(Path.Combine(root, "nest.bin"), endpointConfigPath: endpointPath))
            {
                reopened.SetMfaPolicy("admins");
                var snap = reopened.Backup();
                NestAccounts.ValidateBackup(snap);
                string restoredPath = Path.Combine(root, "restored-nest.bin");
                NestAccounts.RestoreBackup(restoredPath, snap);
                using var afterRestore = new NestAccounts(restoredPath, endpointConfigPath: endpointPath);
                var restoredList = afterRestore.Admin(new("list")).Accounts;
                Check(afterRestore.CurrentMfaPolicy == "admins" &&
                    restoredList.Any(a => a.Username == "bobadmin" && a.MfaEnabled) &&
                    restoredList.Any(a => a.Username == "dana" && a.OidcProvider == "Entra ID Fixture"),
                    "backup/restore preserves Nest MFA policy and SSO/MFA account schema");
            }

            Console.WriteLine($"Identity (MFA + OIDC) self-tests passed: {checks}.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
