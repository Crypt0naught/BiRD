using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record NestOidcConfig(
    bool Enabled = false,
    string ProviderName = "Single Sign-On",
    string Issuer = "",
    string ClientId = "",
    string? ClientSecret = null,
    string Scopes = "openid profile email",
    bool AllowJitProvisioning = true,
    string[]? AllowedDomains = null,
    string? AdminGroupClaim = null,
    string? AdminGroupValue = null,
    string UsernameClaim = "preferred_username");

internal sealed record NestOidcConfigView(
    bool Enabled,
    string ProviderName,
    string Issuer,
    string ClientId,
    bool HasClientSecret,
    string Scopes,
    bool AllowJitProvisioning,
    string[] AllowedDomains,
    string? AdminGroupClaim,
    string? AdminGroupValue,
    string UsernameClaim);

internal sealed record NestOidcConfigUpdate(
    bool? Enabled = null,
    string? ProviderName = null,
    string? Issuer = null,
    string? ClientId = null,
    string? ClientSecret = null,
    bool ClearClientSecret = false,
    string? Scopes = null,
    bool? AllowJitProvisioning = null,
    string[]? AllowedDomains = null,
    string? AdminGroupClaim = null,
    string? AdminGroupValue = null,
    string? UsernameClaim = null);

/// <summary>
/// Enterprise OIDC / Entra ID Authorization Code + PKCE S256 authenticator with strict JWKS signature
/// verification (RS256/384/512, ES256/384) using pure .NET 10 BCL primitives.
/// </summary>
internal sealed class NestOidcAuth : IDisposable
{
    private const int MaxConfigBytes = 64 * 1024;
    private const int MaxPendingPerSource = 4;
    private const int MaxPendingGlobal = 64;
    private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DiscoveryTtl = TimeSpan.FromMinutes(15);

    private sealed record DiscoveryMetadata(string Issuer, string AuthorizationEndpoint, string TokenEndpoint, string JwksUri, DateTimeOffset LoadedUtc);
    private sealed record JwkEntry(string Kty, string? Kid, string? Use, string? Alg, string? N, string? E, string? Crv, string? X, string? Y);
    private sealed record JwksCache(string JwksUri, JwkEntry[] Keys, DateTimeOffset LoadedUtc);

    private sealed class PendingLogin
    {
        public required string Id { get; init; }
        public required byte[] SecretHash { get; init; }
        public required string State { get; init; }
        public required string Nonce { get; init; }
        public required string CodeVerifier { get; init; }
        public required string RedirectUri { get; init; }
        public required string Source { get; init; }
        public required DateTimeOffset Expires { get; init; }
        public bool CallbackStarted;
        public string? ApprovedUsername;
        public string? Error;
    }

    private readonly string configPath;
    private readonly Func<DateTimeOffset> clock;
    private readonly HttpClient http;
    private readonly object gate = new();
    private readonly Dictionary<string, PendingLogin> byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingLogin> byState = new(StringComparer.Ordinal);
    private NestOidcConfig? cachedConfig;
    private DiscoveryMetadata? cachedDiscovery;
    private JwksCache? cachedJwks;

    internal NestOidcAuth(string configPath, Func<DateTimeOffset>? clock = null, HttpMessageHandler? backchannelHandler = null)
    {
        this.configPath = Path.GetFullPath(configPath);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        var handler = backchannelHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        http = new HttpClient(handler, disposeHandler: backchannelHandler is null)
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 1024 * 1024
        };
    }

    public void Dispose() => http.Dispose();

    internal NestOidcConfig Config
    {
        get
        {
            lock (gate)
            {
                if (cachedConfig is not null) return cachedConfig;
                cachedConfig = PrivateNestFile.Read<NestOidcConfig>(configPath, MaxConfigBytes) ?? new NestOidcConfig();
                return cachedConfig;
            }
        }
    }

    internal bool IsConfigured
    {
        get
        {
            var cfg = Config;
            return cfg.Enabled &&
                Uri.TryCreate(cfg.Issuer, UriKind.Absolute, out _) &&
                !string.IsNullOrWhiteSpace(cfg.ClientId);
        }
    }

    internal string? ProviderName => IsConfigured ? Config.ProviderName : null;

    internal NestOidcConfigView RedactedConfig()
    {
        var cfg = Config;
        return new NestOidcConfigView(
            cfg.Enabled,
            cfg.ProviderName,
            cfg.Issuer,
            cfg.ClientId,
            HasClientSecret: !string.IsNullOrEmpty(cfg.ClientSecret),
            cfg.Scopes,
            cfg.AllowJitProvisioning,
            cfg.AllowedDomains ?? [],
            cfg.AdminGroupClaim,
            cfg.AdminGroupValue,
            cfg.UsernameClaim);
    }

    internal NestOidcConfigView UpdateConfig(NestOidcConfigUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (gate)
        {
            var cur = Config;
            string issuer = update.Issuer is not null ? NormalizeIssuer(update.Issuer) : cur.Issuer;
            string provider = update.ProviderName is not null ? NormalizeProviderName(update.ProviderName) : cur.ProviderName;
            string clientId = update.ClientId is not null ? update.ClientId.Trim() : cur.ClientId;
            if (clientId.Length > 256) throw new ArgumentException("OIDC ClientId exceeds 256 characters.");
            string? clientSecret = update.ClearClientSecret ? null : (update.ClientSecret is not null ? update.ClientSecret : cur.ClientSecret);
            string scopes = update.Scopes is not null ? NormalizeScopes(update.Scopes) : cur.Scopes;
            string[]? domains = update.AllowedDomains is not null
                ? update.AllowedDomains.Select(d => d.Trim().ToLowerInvariant()).Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : cur.AllowedDomains;
            string usernameClaim = string.IsNullOrWhiteSpace(update.UsernameClaim) ? cur.UsernameClaim : update.UsernameClaim.Trim();
            bool enabled = update.Enabled ?? cur.Enabled;
            if (enabled && (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(clientId)))
                throw new ArgumentException("Enabling OIDC requires a valid HTTPS issuer URL and ClientId.");

            var next = cur with
            {
                Enabled = enabled,
                ProviderName = provider,
                Issuer = issuer,
                ClientId = clientId,
                ClientSecret = clientSecret,
                Scopes = scopes,
                AllowJitProvisioning = update.AllowJitProvisioning ?? cur.AllowJitProvisioning,
                AllowedDomains = domains,
                AdminGroupClaim = update.AdminGroupClaim ?? cur.AdminGroupClaim,
                AdminGroupValue = update.AdminGroupValue ?? cur.AdminGroupValue,
                UsernameClaim = usernameClaim
            };
            PrivateNestFile.Write(configPath, next, MaxConfigBytes);
            cachedConfig = next;
            cachedDiscovery = null;
            cachedJwks = null;
            return RedactedConfig();
        }
    }

    internal NestOidcLink Start(string publicBaseUrl, string source)
    {
        if (!IsConfigured)
            throw new DeviceLoginRejected(404, "Single Sign-On is not configured on this Nest.");
        if (!Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var baseUri) || !AllowedEndpointUri(baseUri))
            throw new DeviceLoginRejected(400, "Invalid Nest public URL for OIDC.");

        string trimmedBase = baseUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        DateTimeOffset now = clock();
        lock (gate)
        {
            PruneLocked(now);
            if (byId.Values.Count(p => string.Equals(p.Source, source, StringComparison.Ordinal)) >= MaxPendingPerSource ||
                byId.Count >= MaxPendingGlobal)
                throw new DeviceLoginRejected(429, "Too many pending SSO sign-in attempts. Try again in a moment.");

            string id = Guid.NewGuid().ToString("N");
            byte[] secretBytes = RandomNumberGenerator.GetBytes(32);
            string secret = Convert.ToHexString(secretBytes).ToLowerInvariant();
            byte[] secretHash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            string state = Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
            string nonce = Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
            string verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            DateTimeOffset expires = now.Add(PendingTtl);
            string redirectUri = trimmedBase + "/relay/auth/oidc/callback";

            var entry = new PendingLogin
            {
                Id = id,
                SecretHash = secretHash,
                State = state,
                Nonce = nonce,
                CodeVerifier = verifier,
                RedirectUri = redirectUri,
                Source = source,
                Expires = expires
            };
            byId[id] = entry;
            byState[state] = entry;
            return new NestOidcLink(
                Id: id,
                Secret: secret,
                AuthorizeUrl: $"{trimmedBase}/relay/auth/oidc/start?id={Uri.EscapeDataString(id)}",
                Expires: expires,
                State: "pending");
        }
    }

    internal async Task<string> BuildRedirectUrlAsync(string id, CancellationToken ct)
    {
        if (!IsConfigured) throw new InvalidOperationException("OIDC is disabled.");
        PendingLogin entry;
        lock (gate)
        {
            PruneLocked(clock());
            if (!byId.TryGetValue(id, out entry!) || entry.ApprovedUsername is not null || entry.CallbackStarted)
                throw new InvalidOperationException("This sign-in link has expired or was already used.");
        }

        var cfg = Config;
        var meta = await GetDiscoveryAsync(cfg.Issuer, ct);
        string challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(entry.CodeVerifier)));
        var query = new StringBuilder();
        void Add(string k, string v)
        {
            if (query.Length > 0) query.Append('&');
            query.Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
        }
        Add("client_id", cfg.ClientId);
        Add("response_type", "code");
        Add("redirect_uri", entry.RedirectUri);
        Add("scope", string.IsNullOrWhiteSpace(cfg.Scopes) ? "openid profile email" : cfg.Scopes);
        Add("state", entry.State);
        Add("nonce", entry.Nonce);
        Add("code_challenge", challenge);
        Add("code_challenge_method", "S256");
        string sep = meta.AuthorizationEndpoint.Contains('?') ? "&" : "?";
        return meta.AuthorizationEndpoint + sep + query;
    }

    internal async Task HandleCallbackAsync(string state, string? code, string? remoteError, NestAccounts accounts, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state))
            throw new UnauthorizedAccessException("Missing OIDC state parameter.");
        PendingLogin entry;
        lock (gate)
        {
            PruneLocked(clock());
            if (!byState.TryGetValue(state, out entry!) || entry.CallbackStarted || entry.ApprovedUsername is not null)
                throw new UnauthorizedAccessException("This OIDC sign-in session is invalid or expired.");
            entry.CallbackStarted = true;
            byState.Remove(state);
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(remoteError))
                throw new UnauthorizedAccessException("Identity provider declined sign-in: " + SanitizeTokenError(remoteError));
            if (string.IsNullOrWhiteSpace(code))
                throw new UnauthorizedAccessException("Identity provider did not return an authorization code.");

            var cfg = Config;
            if (!cfg.Enabled) throw new UnauthorizedAccessException("Single Sign-On is disabled.");
            var meta = await GetDiscoveryAsync(cfg.Issuer, ct);

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = entry.RedirectUri,
                ["client_id"] = cfg.ClientId,
                ["code_verifier"] = entry.CodeVerifier
            };
            if (!string.IsNullOrEmpty(cfg.ClientSecret))
                form["client_secret"] = cfg.ClientSecret;

            using var tokenReq = new HttpRequestMessage(HttpMethod.Post, meta.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form)
            };
            tokenReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var tokenResp = await http.SendAsync(tokenReq, ct);
            string body = await tokenResp.Content.ReadAsStringAsync(ct);
            if (!tokenResp.IsSuccessStatusCode)
                throw new UnauthorizedAccessException("Identity provider token exchange failed.");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("id_token", out var idTokenProp) ||
                idTokenProp.GetString() is not { Length: > 20 } idToken)
                throw new UnauthorizedAccessException("Identity provider response did not include an id_token.");

            var verified = await VerifyIdTokenAsync(idToken, cfg, meta, entry.Nonce, ct);
            string username = accounts.SignInOidc(verified.Issuer, verified.Subject, cfg.ProviderName,
                verified.PreferredUsername, verified.Role, cfg.AllowJitProvisioning);

            lock (gate)
            {
                entry.ApprovedUsername = username;
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                entry.Error = ex is UnauthorizedAccessException ? ex.Message : "Single Sign-On authentication failed.";
            }
            throw;
        }
    }

    internal (string State, string? Username, string? Error) PollClaim(string? id, string? secret)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
            throw new DeviceLoginRejected(400, "Supply the OIDC sign-in identifier and secret.");
        byte[] suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(secret.Trim()));
        lock (gate)
        {
            PruneLocked(clock());
            if (!byId.TryGetValue(id, out var entry))
                throw new DeviceLoginRejected(404, "Sign-in request expired or was not found.");
            if (!CryptographicOperations.FixedTimeEquals(suppliedHash, entry.SecretHash))
                throw new DeviceLoginRejected(403, "Sign-in secret was rejected.");
            if (entry.Error is { } err)
            {
                RemoveEntryLocked(entry);
                return ("failed", null, err);
            }
            if (entry.ApprovedUsername is { } user)
            {
                RemoveEntryLocked(entry);
                return ("approved", user, null);
            }
            return ("pending", null, null);
        }
    }

    private sealed record VerifiedIdentity(string Issuer, string Subject, string? PreferredUsername, string Role);

    private async Task<VerifiedIdentity> VerifyIdTokenAsync(string jwt, NestOidcConfig cfg, DiscoveryMetadata meta, string expectedNonce, CancellationToken ct)
    {
        string[] parts = jwt.Split('.');
        if (parts.Length != 3) throw new UnauthorizedAccessException("Malformed ID token.");
        byte[] headerBytes = Base64UrlDecode(parts[0]);
        byte[] payloadBytes = Base64UrlDecode(parts[1]);
        byte[] sigBytes = Base64UrlDecode(parts[2]);

        string? alg, kid;
        using (var headerDoc = JsonDocument.Parse(headerBytes))
        {
            alg = headerDoc.RootElement.TryGetProperty("alg", out var a) ? a.GetString() : null;
            kid = headerDoc.RootElement.TryGetProperty("kid", out var k) ? k.GetString() : null;
        }
        if (alg is not ("RS256" or "RS384" or "RS512" or "ES256" or "ES384"))
            throw new UnauthorizedAccessException("Unsupported ID token signing algorithm.");

        byte[] signingInput = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        var jwk = await ResolveKeyAsync(meta.JwksUri, kid, alg, forceRefresh: false, ct)
            ?? await ResolveKeyAsync(meta.JwksUri, kid, alg, forceRefresh: true, ct)
            ?? throw new UnauthorizedAccessException("No matching signing key found in OIDC JWKS.");

        if (!VerifySignature(jwk, alg, signingInput, sigBytes))
            throw new UnauthorizedAccessException("ID token signature verification failed.");

        using var payloadDoc = JsonDocument.Parse(payloadBytes);
        var root = payloadDoc.RootElement;

        string iss = (root.TryGetProperty("iss", out var issEl) ? issEl.GetString() : null)?.Trim().TrimEnd('/') ?? "";
        string expectedIss = meta.Issuer.Trim().TrimEnd('/');
        if (!string.Equals(iss, expectedIss, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("ID token issuer mismatch.");

        bool audOk = false;
        if (root.TryGetProperty("aud", out var audEl))
        {
            if (audEl.ValueKind == JsonValueKind.String)
                audOk = string.Equals(audEl.GetString(), cfg.ClientId, StringComparison.Ordinal);
            else if (audEl.ValueKind == JsonValueKind.Array)
                audOk = audEl.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), cfg.ClientId, StringComparison.Ordinal));
        }
        if (!audOk) throw new UnauthorizedAccessException("ID token audience mismatch.");

        string nonce = root.TryGetProperty("nonce", out var nEl) ? (nEl.GetString() ?? "") : "";
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(nonce), Encoding.UTF8.GetBytes(expectedNonce)))
            throw new UnauthorizedAccessException("ID token nonce mismatch.");

        long nowUnix = clock().ToUnixTimeSeconds();
        if (!root.TryGetProperty("exp", out var expEl) || !expEl.TryGetInt64(out long exp) || nowUnix > exp + 60)
            throw new UnauthorizedAccessException("ID token has expired.");
        if (root.TryGetProperty("nbf", out var nbfEl) && nbfEl.TryGetInt64(out long nbf) && nowUnix + 60 < nbf)
            throw new UnauthorizedAccessException("ID token is not yet valid.");

        string sub = root.TryGetProperty("sub", out var subEl) ? (subEl.GetString() ?? "") : "";
        if (string.IsNullOrWhiteSpace(sub)) throw new UnauthorizedAccessException("ID token is missing sub claim.");

        string? email = root.TryGetProperty("email", out var mailEl) && mailEl.ValueKind == JsonValueKind.String ? mailEl.GetString() : null;
        string? upn = root.TryGetProperty("upn", out var upnEl) && upnEl.ValueKind == JsonValueKind.String ? upnEl.GetString() : null;
        string? customPreferred = !string.IsNullOrWhiteSpace(cfg.UsernameClaim) && root.TryGetProperty(cfg.UsernameClaim, out var prefEl) && prefEl.ValueKind == JsonValueKind.String
            ? prefEl.GetString() : null;
        string? preferred = customPreferred ?? email ?? upn;

        if (cfg.AllowedDomains is { Length: > 0 } allowedDomains)
        {
            if (root.TryGetProperty("email_verified", out var evEl) && evEl.ValueKind == JsonValueKind.False)
                throw new UnauthorizedAccessException("Email address is not verified by identity provider.");
            string? domainSource = email ?? upn ?? customPreferred;
            int at = domainSource?.LastIndexOf('@') ?? -1;
            string domain = at >= 0 ? domainSource![(at + 1)..].Trim().ToLowerInvariant() : "";
            if (domain.Length == 0 || !allowedDomains.Contains(domain, StringComparer.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("User domain is not permitted by Nest SSO policy.");
        }

        string role = "User";
        if (!string.IsNullOrWhiteSpace(cfg.AdminGroupClaim) && !string.IsNullOrWhiteSpace(cfg.AdminGroupValue) &&
            root.TryGetProperty(cfg.AdminGroupClaim, out var grpEl))
        {
            bool isAdmin = grpEl.ValueKind == JsonValueKind.String
                ? string.Equals(grpEl.GetString(), cfg.AdminGroupValue, StringComparison.OrdinalIgnoreCase)
                : grpEl.ValueKind == JsonValueKind.Array && grpEl.EnumerateArray().Any(e =>
                    e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), cfg.AdminGroupValue, StringComparison.OrdinalIgnoreCase));
            if (isAdmin) role = "Admin";
        }

        return new VerifiedIdentity(expectedIss, sub, preferred, role);
    }

    private async Task<DiscoveryMetadata> GetDiscoveryAsync(string issuer, CancellationToken ct)
    {
        lock (gate)
        {
            if (cachedDiscovery is { } hit && (clock() - hit.LoadedUtc) < DiscoveryTtl)
                return hit;
        }
        string normalized = issuer.Trim().TrimEnd('/');
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var issUri) || !AllowedEndpointUri(issUri))
            throw new UnauthorizedAccessException("OIDC issuer must be HTTPS.");
        string wellKnown = normalized + "/.well-known/openid-configuration";
        using var resp = await http.GetAsync(wellKnown, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string docIssuer = (root.TryGetProperty("issuer", out var iEl) ? iEl.GetString() : null)?.Trim().TrimEnd('/') ?? normalized;
        if (!string.Equals(docIssuer, normalized, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("OIDC discovery issuer mismatch.");

        string authEp = RequiredDiscoveryUri(root, "authorization_endpoint");
        string tokenEp = RequiredDiscoveryUri(root, "token_endpoint");
        string jwksEp = RequiredDiscoveryUri(root, "jwks_uri");
        var meta = new DiscoveryMetadata(docIssuer, authEp, tokenEp, jwksEp, clock());
        lock (gate) cachedDiscovery = meta;
        return meta;
    }

    private string RequiredDiscoveryUri(JsonElement root, string name)
    {
        string raw = root.TryGetProperty(name, out var el) ? (el.GetString() ?? "") : "";
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !AllowedEndpointUri(uri))
            throw new UnauthorizedAccessException($"Invalid OIDC discovery endpoint '{name}'.");
        return uri.AbsoluteUri;
    }

    private async Task<JwkEntry?> ResolveKeyAsync(string jwksUri, string? kid, string alg, bool forceRefresh, CancellationToken ct)
    {
        JwksCache? cache;
        lock (gate) cache = cachedJwks;
        if (forceRefresh || cache is null || !string.Equals(cache.JwksUri, jwksUri, StringComparison.Ordinal) ||
            (clock() - cache.LoadedUtc) >= DiscoveryTtl)
        {
            using var resp = await http.GetAsync(jwksUri, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("keys", out var keysArr) || keysArr.ValueKind != JsonValueKind.Array)
                return null;
            var list = new List<JwkEntry>();
            foreach (var item in keysArr.EnumerateArray())
            {
                string? kty = item.TryGetProperty("kty", out var ktyEl) ? ktyEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(kty)) continue;
                list.Add(new JwkEntry(
                    kty,
                    item.TryGetProperty("kid", out var kidEl) ? kidEl.GetString() : null,
                    item.TryGetProperty("use", out var useEl) ? useEl.GetString() : null,
                    item.TryGetProperty("alg", out var algEl) ? algEl.GetString() : null,
                    item.TryGetProperty("n", out var nEl) ? nEl.GetString() : null,
                    item.TryGetProperty("e", out var eEl) ? eEl.GetString() : null,
                    item.TryGetProperty("crv", out var cEl) ? cEl.GetString() : null,
                    item.TryGetProperty("x", out var xEl) ? xEl.GetString() : null,
                    item.TryGetProperty("y", out var yEl) ? yEl.GetString() : null));
            }
            cache = new JwksCache(jwksUri, [.. list], clock());
            lock (gate) cachedJwks = cache;
        }

        string wantKty = alg.StartsWith("ES", StringComparison.Ordinal) ? "EC" : "RSA";
        return cache.Keys.FirstOrDefault(k =>
            k.Kty == wantKty &&
            (k.Use is null or "sig") &&
            (k.Alg is null || k.Alg == alg) &&
            (kid is null || string.Equals(k.Kid, kid, StringComparison.Ordinal)));
    }

    private static bool VerifySignature(JwkEntry jwk, string alg, byte[] signingInput, byte[] signature)
    {
        if (alg.StartsWith("RS", StringComparison.Ordinal))
        {
            if (jwk.Kty != "RSA" || string.IsNullOrEmpty(jwk.N) || string.IsNullOrEmpty(jwk.E)) return false;
            var hashAlg = alg switch
            {
                "RS256" => HashAlgorithmName.SHA256,
                "RS384" => HashAlgorithmName.SHA384,
                "RS512" => HashAlgorithmName.SHA512,
                _ => throw new UnauthorizedAccessException("Unsupported RSA algorithm.")
            };
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = Base64UrlDecode(jwk.N),
                Exponent = Base64UrlDecode(jwk.E)
            });
            return rsa.VerifyData(signingInput, signature, hashAlg, RSASignaturePadding.Pkcs1);
        }

        if (alg.StartsWith("ES", StringComparison.Ordinal))
        {
            if (jwk.Kty != "EC" || string.IsNullOrEmpty(jwk.X) || string.IsNullOrEmpty(jwk.Y)) return false;
            var (curve, hashAlg) = alg switch
            {
                "ES256" when jwk.Crv is null or "P-256" => (ECCurve.NamedCurves.nistP256, HashAlgorithmName.SHA256),
                "ES384" when jwk.Crv is null or "P-384" => (ECCurve.NamedCurves.nistP384, HashAlgorithmName.SHA384),
                _ => throw new UnauthorizedAccessException("Unsupported ECDSA curve/algorithm.")
            };
            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = curve,
                Q = new ECPoint { X = Base64UrlDecode(jwk.X), Y = Base64UrlDecode(jwk.Y) }
            });
            return ecdsa.VerifyData(signingInput, signature, hashAlg, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        return false;
    }

    private void PruneLocked(DateTimeOffset now)
    {
        foreach (var expired in byId.Values.Where(p => p.Expires <= now).ToArray())
            RemoveEntryLocked(expired);
    }

    private void RemoveEntryLocked(PendingLogin entry)
    {
        byId.Remove(entry.Id);
        byState.Remove(entry.State);
    }

    private static bool AllowedEndpointUri(Uri uri) =>
        string.IsNullOrEmpty(uri.UserInfo) &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    private static string NormalizeIssuer(string raw)
    {
        string trimmed = raw.Trim().TrimEnd('/');
        if (trimmed.Length == 0) return "";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !AllowedEndpointUri(uri))
            throw new ArgumentException("OIDC issuer must be a valid https:// URL (or http:// loopback for local testing).");
        return trimmed;
    }

    private static string NormalizeProviderName(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length is < 1 or > 64)
            throw new ArgumentException("Use a 1–64 character SSO provider display name.");
        return trimmed;
    }

    private static string NormalizeScopes(string raw)
    {
        var tokens = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!tokens.Contains("openid", StringComparer.Ordinal))
            tokens = ["openid", .. tokens];
        return string.Join(' ', tokens);
    }

    private static string SanitizeTokenError(string raw) =>
        new string(raw.Where(c => !char.IsControl(c)).Take(48).ToArray());

    internal static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string s)
    {
        string padded = s.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
