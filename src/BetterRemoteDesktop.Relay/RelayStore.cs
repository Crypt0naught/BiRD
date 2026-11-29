using System.Text.Json;

namespace BetterRemoteDesktop.Relay;

public sealed record EnrolledHostRecord(
    string HostId,
    string HostKeySha256,
    string Label,
    DateTimeOffset EnrolledAt);

public sealed record HostStateFile(int Version, EnrolledHostRecord[] Hosts);

public sealed record EnrollHostResult(string HostId, string HostKey, string Label, DateTimeOffset EnrolledAt);

public sealed class ViewerTicket
{
    public required string TicketId { get; init; }
    public required string HostId { get; init; }
    public required string TicketKeySha256 { get; init; }
    public required string Actor { get; init; }
    public string Scope { get; init; } = "desktop";
    public string? ResourceId { get; init; }
    public string? ConversationId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset SessionHardDeadline { get; init; }
    public int MaxChannels { get; init; } = 12;
    public int UsedChannels { get; set; }
    public bool Revoked { get; set; }
}

public sealed record MintTicketResult(
    string TicketId,
    string HostId,
    string TicketKey,
    string Scope,
    string? ResourceId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset SessionHardDeadline);

public sealed class RelayStore
{
    private readonly string stateFile;
    private readonly object gate = new();
    private readonly Dictionary<string, EnrolledHostRecord> hosts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ViewerTicket> tickets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> ticketKeyHashToId = new(StringComparer.Ordinal);

    public RelayStore(string stateFile)
    {
        this.stateFile = Path.GetFullPath(stateFile);
        Load();
    }

    public int EnrolledHostCount { get { lock (gate) return hosts.Count; } }

    public static bool ValidHostId(string? hostId) =>
        hostId is { Length: >= 8 and <= 100 } &&
        hostId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public EnrollHostResult EnrollHost(string? requestedHostId, string? label, bool rotateKey)
    {
        string hostId = string.IsNullOrWhiteSpace(requestedHostId)
            ? Guid.NewGuid().ToString("N")
            : requestedHostId.Trim();
        if (!ValidHostId(hostId))
            throw new ArgumentException("HostId must be 8-100 ASCII letters, digits, hyphens, or underscores.");

        string cleanLabel = SanitizeLabel(label, hostId);
        string hostKey = WireCompat.NewHexKey(32);
        string keyHash = WireCompat.Sha256Hex(hostKey);
        var now = DateTimeOffset.UtcNow;

        lock (gate)
        {
            if (hosts.ContainsKey(hostId))
            {
                // Revoke all previously minted viewer tickets whenever an existing host's key rotates.
                foreach (var t in tickets.Values.Where(t => t.HostId == hostId))
                    t.Revoked = true;
            }
            hosts[hostId] = new EnrolledHostRecord(hostId, keyHash, cleanLabel, now);
            SaveLocked();
        }
        return new EnrollHostResult(hostId, hostKey, cleanLabel, now);
    }

    public bool TryGetHost(string hostId, out EnrolledHostRecord? record)
    {
        lock (gate) return hosts.TryGetValue(hostId, out record);
    }

    public EnrolledHostRecord[] ListHosts()
    {
        lock (gate) return hosts.Values.OrderBy(h => h.Label, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.HostId, StringComparer.Ordinal).ToArray();
    }

    public bool RemoveHost(string hostId)
    {
        lock (gate)
        {
            bool removed = hosts.Remove(hostId);
            if (removed) SaveLocked();
            // Also revoke any tickets bound to this host.
            foreach (var t in tickets.Values.Where(t => t.HostId == hostId))
                t.Revoked = true;
            return removed;
        }
    }

    public bool AuthorizeHost(string hostId, string key)
    {
        lock (gate)
        {
            return hosts.TryGetValue(hostId, out var host) && WireCompat.HashEquals(key, host.HostKeySha256);
        }
    }

    public MintTicketResult MintTicket(
        string hostId,
        string actor,
        string? conversationId,
        int ttlSeconds,
        int maxSessionSeconds,
        int maxChannels = 12,
        string? scope = "desktop",
        string? resourceId = null)
    {
        if (!ValidHostId(hostId)) throw new ArgumentException("Invalid hostId.");
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 200 || actor.Any(char.IsControl))
            throw new ArgumentException("Supply a valid actor identifier.");
        if (conversationId is not null && (conversationId.Length > 128 || conversationId.Any(char.IsControl)))
            throw new ArgumentException("Invalid conversationId.");

        string normalizedScope = string.IsNullOrWhiteSpace(scope) ? "desktop" : scope.Trim().ToLowerInvariant();
        if (normalizedScope is not ("desktop" or "resource"))
            throw new ArgumentException("Scope must be 'desktop' or 'resource'.");
        string? cleanResourceId = string.IsNullOrWhiteSpace(resourceId) ? null : resourceId.Trim();
        if (normalizedScope == "resource" && (cleanResourceId is null || cleanResourceId.Length > 100 || cleanResourceId.Any(char.IsControl)))
            throw new ArgumentException("Resource tickets require a valid resourceId.");

        ttlSeconds = Math.Clamp(ttlSeconds, 15, 3600);
        maxSessionSeconds = Math.Clamp(maxSessionSeconds, Math.Max(ttlSeconds, 60), 28_800);
        maxChannels = Math.Clamp(maxChannels, 2, normalizedScope == "resource" ? 512 : 64);

        var now = DateTimeOffset.UtcNow;
        string ticketId = Guid.NewGuid().ToString("D");
        string ticketKey = WireCompat.NewHexKey(32);
        string keyHash = WireCompat.Sha256Hex(ticketKey);

        lock (gate)
        {
            PruneTicketsLocked(now);
            if (!hosts.ContainsKey(hostId))
                throw new KeyNotFoundException("Host is not enrolled on this relay.");

            var ticket = new ViewerTicket
            {
                TicketId = ticketId,
                HostId = hostId,
                TicketKeySha256 = keyHash,
                Actor = actor.Trim(),
                Scope = normalizedScope,
                ResourceId = cleanResourceId,
                ConversationId = string.IsNullOrWhiteSpace(conversationId) ? null : conversationId.Trim(),
                CreatedAt = now,
                ExpiresAt = now.AddSeconds(ttlSeconds),
                SessionHardDeadline = now.AddSeconds(maxSessionSeconds),
                MaxChannels = maxChannels
            };
            tickets[ticketId] = ticket;
            ticketKeyHashToId[keyHash] = ticketId;
            return new MintTicketResult(ticketId, hostId, ticketKey, normalizedScope, cleanResourceId, now, ticket.ExpiresAt, ticket.SessionHardDeadline);
        }
    }

    public bool TryAuthorizeViewer(string hostId, string key, string? traffic, bool consumeChannel, out ViewerTicket? matched)
    {
        matched = null;
        if (string.IsNullOrEmpty(key) || key.Length is < 32 or > 256) return false;
        string keyHash = WireCompat.Sha256Hex(key);
        var now = DateTimeOffset.UtcNow;

        lock (gate)
        {
            PruneTicketsLocked(now);
            if (!hosts.ContainsKey(hostId)) return false;
            if (!ticketKeyHashToId.TryGetValue(keyHash, out string? ticketId)) return false;
            if (!tickets.TryGetValue(ticketId, out var ticket)) return false;
            if (ticket.Revoked || ticket.HostId != hostId) return false;
            if (now >= ticket.ExpiresAt || now >= ticket.SessionHardDeadline) return false;

            // Strict channel-scope isolation: resource tickets can NEVER open desktop/audio tunnels,
            // and desktop tickets can NEVER open resource tunnels.
            if (ticket.Scope == "resource")
            {
                if (!string.Equals(traffic, "resource", StringComparison.Ordinal)) return false;
            }
            else
            {
                if (traffic is not (null or "audio")) return false;
            }

            if (consumeChannel)
            {
                if (ticket.UsedChannels >= ticket.MaxChannels) return false;
                ticket.UsedChannels++;
            }
            matched = ticket;
            return true;
        }
    }

    public bool RevokeTicket(string ticketId)
    {
        lock (gate)
        {
            if (!tickets.TryGetValue(ticketId, out var ticket)) return false;
            ticket.Revoked = true;
            return true;
        }
    }

    public string[] RevokeByActor(string actor)
    {
        string clean = actor.Trim();
        lock (gate)
        {
            var matched = tickets.Values
                .Where(t => !t.Revoked && string.Equals(t.Actor, clean, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var t in matched) t.Revoked = true;
            return matched.Select(t => t.TicketId).ToArray();
        }
    }

    public ViewerTicket[] ListTickets()
    {
        var now = DateTimeOffset.UtcNow;
        lock (gate)
        {
            PruneTicketsLocked(now);
            return tickets.Values.Where(t => !t.Revoked && now < t.SessionHardDeadline)
                .OrderByDescending(t => t.CreatedAt).ToArray();
        }
    }

    private void PruneTicketsLocked(DateTimeOffset now)
    {
        var expired = tickets.Values
            .Where(t => (t.Revoked && now >= t.CreatedAt.AddMinutes(5)) || now >= t.SessionHardDeadline.AddMinutes(5))
            .Select(t => t.TicketId).ToArray();
        foreach (string id in expired)
        {
            if (tickets.Remove(id, out var t))
                ticketKeyHashToId.Remove(t.TicketKeySha256);
        }
    }

    private static string SanitizeLabel(string? label, string fallback)
    {
        string clean = (label ?? "").Trim();
        if (clean.Length == 0) return fallback;
        clean = new string(clean.Where(c => !char.IsControl(c)).Take(120).ToArray()).Trim();
        return clean.Length == 0 ? fallback : clean;
    }

    private void Load()
    {
        if (!File.Exists(stateFile)) return;
        using var fs = new FileStream(stateFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        var loaded = JsonSerializer.Deserialize<HostStateFile>(fs, WireCompat.Json);
        if (loaded?.Hosts is null) return;
        foreach (var h in loaded.Hosts)
        {
            if (ValidHostId(h.HostId) && h.HostKeySha256 is { Length: 64 })
                hosts[h.HostId] = h;
        }
    }

    private void SaveLocked()
    {
        string dir = Path.GetDirectoryName(stateFile)!;
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch { }
        }
        string temp = stateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var payload = new HostStateFile(1, hosts.Values.OrderBy(h => h.HostId, StringComparer.Ordinal).ToArray());
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, payload, WireCompat.Json);
                fs.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch { }
            }
            File.Move(temp, stateFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch { }
        }
    }
}
