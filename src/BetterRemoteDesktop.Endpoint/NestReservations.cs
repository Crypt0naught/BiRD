using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class NestReservations(string path, Func<Enrollment[]> inventory, Func<string, bool> online)
{
    private const int MaxBytes = 1024 * 1024;
    private readonly object gate = new();
    private sealed record Entry(NestReservation Lease, string Owner, Guid RequestId);
    private sealed record Store(Entry[] Entries);
    private Entry[]? entries;

    internal static bool HasPairing(Enrollment host, NestProfile[] profiles) => profiles.Any(p =>
        p.Endpoint.Cloud.Any(cloud => cloud.HostId == host.Id && Wire.SecretEquals(cloud.Key, host.ViewerKey)));

    internal (int, NestReply) Viewer(NestCommand command, string owner, Func<Enrollment, bool> canUse, Func<string, string[]> workerTags)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            var hosts = inventory().Where(canUse).ToArray();
            var active = Active(now);
            if (command.Op == "machines") return (200, new NestReply(Machines: Describe(hosts, active, owner, workerTags)));
            var existing = active.FirstOrDefault(e => e.Lease.HostId == command.HostId);
            if (command.Op == "reservation-release")
            {
                if (existing is null || existing.Lease.Id != command.Id || existing.Owner != owner)
                    return (404, new NestReply(Error: "No matching reservation for this account."));
                Save(active.Where(e => e != existing).ToArray());
                return (200, new NestReply());
            }
            if (!hosts.Any(h => h.Id == command.HostId))
                return (404, new NestReply(Error: "Save the machine's Nest pairing before reserving it."));
            if (command.Id == Guid.Empty || command.Minutes is < 1 or > 120)
                return (400, new NestReply(Error: "Supply a request ID and a reservation duration of 1–120 minutes."));
            if (existing is not null)
            {
                if (existing.Owner == owner && existing.RequestId == command.Id)
                    return (200, new NestReply(Reservation: existing.Lease));
                return (409, new NestReply(Error: "This machine is already reserved."));
            }
            var lease = new NestReservation(Guid.NewGuid(), command.HostId!, now.AddMinutes(command.Minutes));
            Save([.. active, new Entry(lease, owner, command.Id)]);
            return (200, new NestReply(Reservation: lease));
        }
    }

    internal NestReservation? Verify(NestCommand command, string? hostKey, Func<string, Enrollment, bool> canUse)
    {
        if (command.Id == Guid.Empty || hostKey is not { Length: 64 }) return null;
        lock (gate)
        {
            var host = inventory().FirstOrDefault(h => h.Id == command.HostId);
            if (host is null || !Wire.SecretEquals(hostKey, host.HostKey)) return null;
            var entry = Active(DateTimeOffset.UtcNow).FirstOrDefault(e => e.Lease.HostId == host.Id && e.Lease.Id == command.Id);
            return entry is not null && canUse(entry.Owner, host) ? entry.Lease : null;
        }
    }

    internal NestReply Admin(NestCommand command)
    {
        lock (gate)
        {
            var active = Active(DateTimeOffset.UtcNow);
            if (command.Op == "reservation-revoke" && command.HostId is { Length: > 0 } && command.Id != Guid.Empty)
            {
                var updated = active.Where(e => e.Lease.HostId != command.HostId || e.Lease.Id != command.Id).ToArray();
                if (updated.Length != active.Length) Save(updated);
                active = updated;
            }
            else if (command.Op != "machines") throw new ArgumentException("Unknown reservation action.");
            return new NestReply(Machines: Describe(inventory(), active, null));
        }
    }

    internal HashSet<string> ReservedHostIds()
    {
        lock (gate) return Active(DateTimeOffset.UtcNow).Select(e => e.Lease.HostId).ToHashSet(StringComparer.Ordinal);
    }

    internal void RemoveHost(string hostId)
    {
        lock (gate) Save(Active(DateTimeOffset.UtcNow).Where(e => e.Lease.HostId != hostId).ToArray());
    }

    internal void RemoveOwner(string owner, string? hostId = null)
    {
        lock (gate)
        {
            var active = Active(DateTimeOffset.UtcNow);
            var updated = active.Where(e => !(string.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase) &&
                (hostId is null || e.Lease.HostId == hostId))).ToArray();
            if (updated.Length != active.Length) Save(updated);
        }
    }

    private NestMachine[] Describe(Enrollment[] hosts, Entry[] active, string? owner, Func<string, string[]>? workerTags = null) => hosts.Select(host =>
    {
        var entry = active.FirstOrDefault(e => e.Lease.HostId == host.Id);
        return new NestMachine(host.Id, host.Name, host.MachineKind!, entry?.Lease.Expires,
            entry is not null && entry.Owner == owner, owner is null ? entry?.Owner : null, online(host.Id),
            owner is null ? entry?.Lease.Id : null, workerTags?.Invoke(host.Id));
    }).ToArray();

    private Entry[] Active(DateTimeOffset now) =>
        (entries ??= PrivateNestFile.Read<Store>(path, MaxBytes)?.Entries ?? []).Where(e => e.Lease.Expires > now).ToArray();

    private void Save(Entry[] updated)
    {
        PrivateNestFile.Write(path, new Store(updated), MaxBytes);
        entries = updated;
    }
}
