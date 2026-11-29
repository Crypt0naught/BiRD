using System.Reflection;

namespace BetterRemoteDesktop;

public sealed record BrdHostAbout(string Version, BrdUpdateStatus Updates, bool CanRequestUpdate = false, BrdUpdateProgress? Progress = null)
{
    internal const string Operation = "about";
    internal const string UpdateOperation = "update-host";
    internal const string RestartOperation = "restart-host";
    internal static readonly string RunningVersion =
        typeof(Host).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Host).Assembly.GetName().Version?.ToString() ?? "Unknown";
}

public sealed partial class Host
{
    private readonly object updateStatusGate = new();
    private Task<BrdUpdateStatus>? updateStatus;
    private long nextUpdateStatusCheck;

    private async Task<BrdHostAbout> About(CancellationToken ct)
    {
        if (consoleDesktop is null || !BrdUpdate.Enabled || enrollments.Length == 0)
            return new(BrdHostAbout.RunningVersion, new(BrdUpdateState.Disabled));

        Task<BrdUpdateStatus> check;
        lock (updateStatusGate)
        {
            if (updateStatus is null || (updateStatus.IsCompleted && Environment.TickCount64 >= nextUpdateStatusCheck))
            {
                nextUpdateStatusCheck = Environment.TickCount64 + 60_000;
                updateStatus = Check();
            }
            check = updateStatus;
        }
        return new(BrdHostAbout.RunningVersion, await check.WaitAsync(ct), requestUpdate is not null, ServiceUpdates.ReadProgress());

        async Task<BrdUpdateStatus> Check()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var statuses = await Task.WhenAll(enrollments.Select(CheckNest));
            return statuses.Where(item => item.State == BrdUpdateState.Available)
                .OrderByDescending(item => item.Sequence).FirstOrDefault()
                ?? statuses.FirstOrDefault(item => item.State == BrdUpdateState.CheckFailed)
                ?? statuses.FirstOrDefault(item => item.State == BrdUpdateState.Current)
                ?? new(BrdUpdateState.NotPublished);

            async Task<BrdUpdateStatus> CheckNest(CloudEndpoint endpoint)
            {
                try { return await BrdUpdate.CheckAvailability(endpoint.Url, BrdUpdate.Service, deadline.Token, endpoint); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                { return new(BrdUpdateState.CheckFailed); }
            }
        }
    }
}
