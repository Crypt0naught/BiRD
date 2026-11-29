using System.Security.Cryptography;
using System.Text;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private const string InvalidMfaPolicyMessage = "Choose an MFA policy of optional, admins, or required.";
    private string mfaPolicy = "optional";

    internal string CurrentMfaPolicy
    {
        get { lock (gate) { _ = Accounts; return mfaPolicy; } }
    }

    internal NestAuthMethodsReply GetAuthMethods(NestOidcAuth? oidc)
    {
        lock (gate)
        {
            _ = Accounts;
            return new NestAuthMethodsReply(
                OidcEnabled: oidc?.IsConfigured == true,
                OidcProviderName: oidc?.ProviderName,
                MfaPolicy: mfaPolicy,
                PasswordLoginEnabled: true);
        }
    }

    internal string SetMfaPolicy(string? policy)
    {
        string valid = ValidMfaPolicy(policy, strict: true);
        lock (gate)
        {
            _ = Accounts;
            mfaPolicy = valid;
            Save(Accounts);
            return mfaPolicy;
        }
    }

    private static string ValidMfaPolicy(string? raw, bool strict = false) => raw?.Trim().ToLowerInvariant() switch
    {
        "optional" => "optional",
        "admins" => "admins",
        "required" => "required",
        null or "" when !strict => "optional",
        _ when !strict => "optional",
        _ => throw new ArgumentException(InvalidMfaPolicyMessage)
    };

    private bool RequiresMfaEnrollment(Account account)
    {
        if (account.TotpSecret is { Length: >= NestTotp.SecretBytes }) return false;
        return mfaPolicy == "required" || (mfaPolicy == "admins" && account.Role == "Admin");
    }

    private (int, NestReply) ExecuteMfa(NestCommand command, Account account)
    {
        string? suppliedCode = command.TotpCode ?? command.Code;
        if (command.Op == "mfa-status")
        {
            return (200, new NestReply(Mfa: new NestMfaReply(
                Enabled: account.TotpSecret is { Length: >= NestTotp.SecretBytes },
                Required: RequiresMfaEnrollment(account),
                RemainingRecoveryCodes: account.RecoveryCodeHashes?.Length ?? 0,
                Policy: mfaPolicy)));
        }

        if (command.Op == "mfa-enroll-start")
        {
            byte[] pending = NestTotp.GenerateSecret();
            Replace(account, account with { PendingTotpSecret = pending });
            string base32 = NestTotp.EncodeBase32(pending);
            string uri = NestTotp.BuildOtpAuthUri("BiRD Nest", account.Username, base32);
            return (200, new NestReply(Mfa: new NestMfaReply(
                Enabled: account.TotpSecret is { Length: >= NestTotp.SecretBytes },
                Required: RequiresMfaEnrollment(account),
                Secret: base32,
                OtpAuthUri: uri,
                RemainingRecoveryCodes: account.RecoveryCodeHashes?.Length ?? 0,
                Policy: mfaPolicy)));
        }

        if (command.Op == "mfa-enroll-confirm")
        {
            if (account.PendingTotpSecret is not { Length: >= NestTotp.SecretBytes } pending)
                return Error(409, "Start two-factor setup before confirming a code.");
            if (!NestTotp.Verify(pending, suppliedCode, SessionNow, account.LastTotpStep, out long step))
                return Error(401, "Authenticator code was not accepted.");

            string[] codes = NestTotp.GenerateRecoveryCodes();
            byte[] recoverySalt = RandomNumberGenerator.GetBytes(16);
            string[] hashes = codes.Select(c => Convert.ToHexString(NestTotp.HashRecoveryCode(recoverySalt, c))).ToArray();
            var updated = account with
            {
                TotpSecret = pending,
                PendingTotpSecret = null,
                LastTotpStep = step,
                RecoverySalt = recoverySalt,
                RecoveryCodeHashes = hashes
            };
            Replace(account, updated);
            return (200, new NestReply(Mfa: new NestMfaReply(
                Enabled: true,
                Required: false,
                RecoveryCodes: codes,
                RemainingRecoveryCodes: codes.Length,
                Policy: mfaPolicy)));
        }

        if (command.Op == "mfa-recovery-regenerate")
        {
            if (account.TotpSecret is not { Length: >= NestTotp.SecretBytes } secret)
                return Error(409, "Enable two-factor authentication first.");
            if (!NestTotp.Verify(secret, suppliedCode, SessionNow, account.LastTotpStep, out long step))
                return Error(401, "Authenticator code was not accepted.");

            string[] codes = NestTotp.GenerateRecoveryCodes();
            byte[] recoverySalt = RandomNumberGenerator.GetBytes(16);
            string[] hashes = codes.Select(c => Convert.ToHexString(NestTotp.HashRecoveryCode(recoverySalt, c))).ToArray();
            var updated = account with
            {
                LastTotpStep = step,
                RecoverySalt = recoverySalt,
                RecoveryCodeHashes = hashes
            };
            Replace(account, updated);
            return (200, new NestReply(Mfa: new NestMfaReply(
                Enabled: true,
                Required: false,
                RecoveryCodes: codes,
                RemainingRecoveryCodes: codes.Length,
                Policy: mfaPolicy)));
        }

        if (command.Op == "mfa-disable")
        {
            if (account.TotpSecret is not { Length: >= NestTotp.SecretBytes } secret)
                return (200, new NestReply(Mfa: new NestMfaReply(Enabled: false, Required: RequiresMfaEnrollment(account), Policy: mfaPolicy)));
            if (mfaPolicy == "required" || (mfaPolicy == "admins" && account.Role == "Admin"))
                return Error(403, "Nest administrator policy requires two-factor authentication for this account.");
            if (!NestTotp.Verify(secret, suppliedCode, SessionNow, account.LastTotpStep, out _))
                return Error(401, "Enter a current authenticator code to disable two-factor authentication.");

            var updated = account with
            {
                TotpSecret = null,
                PendingTotpSecret = null,
                LastTotpStep = 0,
                RecoverySalt = null,
                RecoveryCodeHashes = null
            };
            Replace(account, updated);
            return (200, new NestReply(Mfa: new NestMfaReply(Enabled: false, Required: false, Policy: mfaPolicy)));
        }

        return Error(400, "Unknown MFA operation.");
    }

    internal string SignInOidc(string issuer, string subject, string providerName, string? preferredUsername, string role, bool allowJit)
    {
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
            throw new UnauthorizedAccessException("OIDC token is missing issuer or subject claims.");
        string normalizedIssuer = issuer.Trim().TrimEnd('/');
        string normalizedSubject = subject.Trim();
        string normalizedRole = role is "Admin" or "User" ? role : "User";

        lock (gate)
        {
            var existing = Accounts.FirstOrDefault(a =>
                string.Equals(a.OidcIssuer, normalizedIssuer, StringComparison.Ordinal) &&
                string.Equals(a.OidcSubject, normalizedSubject, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (existing.Banned) throw new UnauthorizedAccessException("Account is suspended.");
                if (!IsAgenticEnabled && NestProtocol.IsAgenticRole(existing.Role))
                    throw new UnauthorizedAccessException(AgenticDisabledMessage);
                bool roleChanged = !string.Equals(existing.Role, normalizedRole, StringComparison.Ordinal) && !NestProtocol.IsAgenticRole(existing.Role);
                bool providerChanged = !string.Equals(existing.OidcProviderName, providerName, StringComparison.Ordinal);
                if (roleChanged || providerChanged)
                    Replace(existing, existing with { Role = roleChanged ? normalizedRole : existing.Role, OidcProviderName = providerName });
                return existing.Username;
            }

            if (!allowJit)
                throw new UnauthorizedAccessException("No provisioned Nest account matches this SSO identity.");
            if (Accounts.Length >= MaxAccounts)
                throw new InvalidOperationException("Nest has reached its account limit.");

            string username = AllocateOidcUsernameLocked(preferredUsername, normalizedSubject);
            byte[] salt = RandomNumberGenerator.GetBytes(32);
            byte[] hash = RandomNumberGenerator.GetBytes(32);
            var created = new Account(
                username,
                salt,
                hash,
                Banned: false,
                MustChange: false,
                Profiles: [],
                Removed: [],
                Role: normalizedRole,
                Collaboration: false,
                SelfRegistered: false,
                PasswordDisabled: true,
                OidcIssuer: normalizedIssuer,
                OidcSubject: normalizedSubject,
                OidcProviderName: providerName);
            Save([.. Accounts, created]);
            return created.Username;
        }
    }

    internal (int Status, NestReply Reply) CompleteOidcClaim(string username)
    {
        lock (gate)
        {
            if (FindAccount(username) is not { Banned: false } account)
                return Error(403, "This Nest account is unavailable.");
            if (!IsAgenticEnabled && NestProtocol.IsAgenticRole(account.Role))
                return Error(403, AgenticDisabledMessage);
            accountLockouts.Remove(account.Username);
            return SignedIn(account);
        }
    }

    private string AllocateOidcUsernameLocked(string? preferred, string subject)
    {
        string raw = string.IsNullOrWhiteSpace(preferred) ? "sso-" + subject : preferred;
        int at = raw.IndexOf('@');
        if (at > 0) raw = raw[..at];
        var sb = new StringBuilder(32);
        foreach (char c in raw.Trim())
        {
            char mapped = (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? char.ToLowerInvariant(c) : '.';
            if (sb.Length == 0 && !char.IsAsciiLetterOrDigit(mapped)) sb.Append('u');
            if (sb.Length < 26) sb.Append(mapped);
        }
        if (sb.Length < 3) sb.Append("sso".AsSpan(0, 3 - sb.Length));
        string baseName = sb.ToString();
        if (FindAccount(baseName) is null && ValidUsername(baseName)) return baseName;

        for (int suffix = 2; suffix <= 999; suffix++)
        {
            string tag = "-" + suffix;
            string prefix = baseName.Length + tag.Length <= 32 ? baseName : baseName[..(32 - tag.Length)];
            string candidate = prefix + tag;
            if (FindAccount(candidate) is null && ValidUsername(candidate)) return candidate;
        }
        string randomCandidate = "sso-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        return ValidUsername(randomCandidate) ? randomCandidate : throw new InvalidOperationException("Unable to allocate unique username.");
    }
}
