using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;
using Microsoft.AspNetCore.Http.Features;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestHttp
{
    internal static bool SecureRequest(HttpContext context) => context.Request.IsHttps || LocalRequest(context);
    internal static bool LocalRequest(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer) &&
        Uri.TryCreate($"http://{context.Request.Host}", UriKind.Absolute, out var address) && address.IsLoopback;

    internal sealed record IdentityAdminCommand(string? MfaPolicy = null, NestOidcConfigUpdate? Oidc = null);

    internal static async Task Viewer(HttpContext context, NestAccounts accounts, Func<string, string> deploymentProof,
        NestAndroidTvInstall androidTvInstall, Action<NestMachineManagementReply>? managementCommitted = null,
        NestOidcAuth? oidc = null, Func<HttpContext, string?>? publicBaseUrl = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!SecureRequest(context))
        {
            await Write(context, 403, new NestReply(Error: "Nest accounts require HTTPS through the configured reverse proxy."));
            return;
        }
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }

        try
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            var token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..] : null;
            string? reportHost = null;
            if (context.Request.Headers.TryGetValue(NestProtocol.HostReportHeader, out var reportHeader))
            {
                reportHost = reportHeader.Count == 1 ? reportHeader[0] : null;
                if (!accounts.CanReportHost(reportHost, token)) { context.Response.StatusCode = 403; return; }
                // The existing enrollment key authenticates this specific host
                // before a larger report (up to 64 viewer versions) is read.
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } reportLimit)
                    reportLimit.MaxRequestBodySize = NestProtocol.MaxHostReportBytes;
            }
            // Large chunks are available only to authenticated collaboration
            // members. Keep the small unauthenticated account-request limit.
            if (reportHost is null && context.Request.Headers[NestCollaborationProtocol.Header] == "1" && accounts.CanCollaborate(token) &&
                context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                bodyLimit.MaxRequestBodySize = 384 * 1024;
            var command = await context.Request.ReadFromJsonAsync<NestCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            if (reportHost is not null && (command.Op != "host-register" || command.HostId != reportHost))
            { context.Response.StatusCode = 400; return; }
            if (command.Op is "android-tv-install" or "android-tv-install-status")
            {
                var (installStatus, result) = androidTvInstall.Handle(command, () => accounts.AndroidTvInstallAccount(token));
                await Write(context, installStatus, result);
                return;
            }
            if (command.Op == "deployment-probe")
            {
                if (!HostDeploymentProtocol.ValidKey(command.Code)) { context.Response.StatusCode = 400; return; }
                await Write(context, 200, new DeploymentProbe(deploymentProof(command.Code!)));
                return;
            }
            var source = DeploymentTickets.NormalizeSource(context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            if (command.Op == "auth-methods")
            {
                await Write(context, 200, new NestReply(AuthMethods: accounts.GetAuthMethods(oidc)));
                return;
            }
            if (command.Op == "oidc-login-start")
            {
                if (oidc is null || !oidc.IsConfigured)
                { await Write(context, 404, new NestReply(Error: "Single Sign-On is not configured on this Nest.")); return; }
                string? baseUrl = publicBaseUrl?.Invoke(context);
                if (string.IsNullOrWhiteSpace(baseUrl))
                { await Write(context, 400, new NestReply(Error: "Configure this Nest's public address for SSO.")); return; }
                try
                {
                    var link = oidc.Start(baseUrl, source);
                    await Write(context, 200, new NestReply(OidcLink: link));
                }
                catch (DeviceLoginRejected ex) { await Write(context, ex.Status, new NestReply(Error: ex.Message)); }
                return;
            }
            if (command.Op == "oidc-login-claim")
            {
                if (oidc is null)
                { await Write(context, 404, new NestReply(Error: "Single Sign-On is not configured on this Nest.")); return; }
                try
                {
                    var (claimState, claimUser, claimErr) = oidc.PollClaim(command.OidcLink?.Id, command.OidcLink?.Secret);
                    if (claimState == "approved" && claimUser is not null)
                    {
                        var (loginStatus, loginReply) = accounts.CompleteOidcClaim(claimUser);
                        await Write(context, loginStatus, accounts.WithLocalHints(loginReply));
                    }
                    else if (claimState == "failed")
                    {
                        await Write(context, 401, new NestReply(Error: claimErr ?? "Single Sign-On failed."));
                    }
                    else
                    {
                        await Write(context, 200, new NestReply(OidcLink: new NestOidcLink(Id: command.OidcLink?.Id, State: "pending")));
                    }
                }
                catch (DeviceLoginRejected ex) { await Write(context, ex.Status, new NestReply(Error: ex.Message)); }
                return;
            }
            var (status, reply) = accounts.Execute(command, token, source, managementCommitted);
            await Write(context, status, accounts.WithLocalHints(reply));
        }
        catch (BadHttpRequestException ex) { context.Response.StatusCode = ex.StatusCode; }
        catch (JsonException) { context.Response.StatusCode = 400; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        { await Write(context, 503, new NestReply(Error: "Nest account storage is unavailable.")); }
    }

    internal static async Task IdentityAdmin(HttpContext context, NestAccounts accounts, NestOidcAuth oidc)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await Write(context, 200, new { mfaPolicy = accounts.CurrentMfaPolicy, oidc = oidc.RedactedConfig() });
            return;
        }
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<IdentityAdminCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            if (command.MfaPolicy is not null) accounts.SetMfaPolicy(command.MfaPolicy);
            if (command.Oidc is not null) oidc.UpdateConfig(command.Oidc);
            await Write(context, 200, new { mfaPolicy = accounts.CurrentMfaPolicy, oidc = oidc.RedactedConfig() });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            await Write(context, 400, new NestReply(Error: ex.Message));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        {
            context.Response.StatusCode = 503;
        }
    }

    internal static async Task Admin(HttpContext context, NestAccounts accounts, Action<Guid[]>? disconnect = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<NestAdminCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            await Write(context, 200, accounts.Admin(command, disconnect));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { context.Response.StatusCode = 400; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        { context.Response.StatusCode = 503; }
    }

    internal static async Task WireGuardAdmin(HttpContext context, NestAccounts accounts)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<NestWireGuardCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            var (status, reply) = accounts.AdminWireGuard(command);
            await Write(context, status, reply);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { await Write(context, 400, new NestReply(Error: ex.Message)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        { context.Response.StatusCode = 503; }
    }

    internal static async Task Reservations(HttpContext context, NestReservations reservations)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<NestCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            await Write(context, 200, reservations.Admin(command));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { context.Response.StatusCode = 400; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        { context.Response.StatusCode = 503; }
    }

    internal static async Task Enrollments(HttpContext context, NestAccounts accounts,
        Func<NestEnrollmentCommand, EndpointConfig> inventory, Func<string, bool> online, Func<string, string[]>? observed = null,
        Action<Guid[]>? disconnect = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<NestEnrollmentCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            var reply = accounts.Enrollments(command, inventory(command), online, disconnect);
            if (observed is not null)
                reply = reply with { Machines = reply.Machines.Select(m => m with { ObservedAddresses = observed(m.Id) }).ToArray() };
            await Write(context, 200, reply);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { await Write(context, 400, new NestReply(Error: ex.Message)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        { context.Response.StatusCode = 503; }
    }

    internal static async Task Seeds(HttpContext context, NestAccounts accounts, Action<Guid> disconnect)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<NestCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            if (command.Op is "admin-panel-open" or "admin-panel-proof")
            {
                var (code, panelReply) = accounts.AdminAgentPanel(command);
                await Write(context, code, panelReply);
                return;
            }
            if (command.Op is "admin-view-open" or "admin-view-proof" or "admin-view-close" or "message-feed" or "activity-feed" or "message-reply" or "message-reply-receipt")
            {
                var (code, viewerReply) = accounts.LocalViewer(command);
                if (code == 200 && command.Op == "admin-view-close") disconnect(command.Id);
                await Write(context, code, accounts.WithLocalHints(viewerReply));
                return;
            }
            if (command.Op == "grant-options")
            {
                await Write(context, 200, accounts.GrantOptions());
                return;
            }
            if (command.Op == "account-machine-revoke")
            {
                var removal = accounts.RevokeAccountMachine(command);
                foreach (var id in removal.Revoked) disconnect(id);
                await Write(context, removal.Status, removal.Reply);
                return;
            }
            if (command.Op == "host-promote-service")
            {
                var (status, reply) = accounts.PromoteServiceHost(command);
                await Write(context, status, reply);
                return;
            }
            if (command.Op is "seed-create" or "codex-seed-create" or "presentation-create" or "grant-access" or "grant-approve-pin")
            {
                var (status, reply) = command.Op switch
                {
                    "grant-access" => accounts.GrantAccess(command),
                    "grant-approve-pin" => accounts.ApproveHostPin(command),
                    _ => accounts.IssueSeed(command)
                };
                await Write(context, status, reply);
                return;
            }
            var result = accounts.AdminSeeds(command);
            if (command.Op == "seed-revoke") disconnect(command.Id);
            await Write(context, 200, result);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { context.Response.StatusCode = 400; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        { context.Response.StatusCode = 503; }
    }

    private static Task Write<T>(HttpContext context, int status, T body)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(body, Wire.Json, context.RequestAborted);
    }
}
