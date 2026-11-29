using System.Text.Json.Serialization;

namespace BetterRemoteDesktop;

public sealed record NestMachineManagementCommand(string Op, string? HostId = null, string? RequestId = null,
    string? Username = null, string? ExpectedRevision = null);
public sealed record NestMachineManagementUser(string Username, string Role, bool Inherited = false,
    bool Removable = false, bool Effective = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccessKind = null);
public sealed record NestMachineManagementRequest(string Id, string Name, string Kind, DateTimeOffset Expires, string Revision);
public sealed record NestMachineManagementCard(string Id, string Name, string? Kind, bool Online, bool Registered,
    bool ReviewRequired, bool NotForCodex, DateTimeOffset? EnrolledAt, string Revision, NestMachineManagementUser[] Users,
    bool Allowed, bool CanGrant, string? HostVersion = null, string? HostBuild = null, DateTimeOffset? LastCheckIn = null);
public sealed record NestMachineManagementReply(NestMachineManagementCard[] Machines, NestMachineManagementRequest[] Requests,
    NestMachineManagementUser[] Users, NestMachineManagementCard? Card = null)
{
    [JsonIgnore] public bool ConfigurationChanged { get; init; }
    [JsonIgnore] public Guid[] RevokedGrants { get; init; } = [];
}
