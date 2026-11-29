namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly DataGridView deploymentRequests = Grid();
    private readonly Label requestSummary = new() { AutoSize = true, ForeColor = Muted };
    private Button? approveRequest, rejectRequest;

    private DeploymentRequestInfo? SelectedRequest => deploymentRequests.SelectedRows.Count == 1
        ? deploymentRequests.SelectedRows[0].Tag as DeploymentRequestInfo : null;

    private Panel EnrollmentRequestsPage()
    {
        AddColumns(deploymentRequests, ("Machine", 50), ("Type", 21), ("Expires", 29));
        deploymentRequests.CellDoubleClick += async (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && deploymentRequests.Rows[e.RowIndex].Tag is DeploymentRequestInfo request)
                await RunRequest(() => PreviewRequest(request));
        };
        deploymentRequests.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && SelectedRequest is { } request)
            { e.Handled = e.SuppressKeyPress = true; await RunRequest(() => PreviewRequest(request)); }
        };
        var tools = Toolbar();
        approveRequest = Action("Approve", () => ReviewRequest("approve"), primary: true);
        rejectRequest = Action("Reject", () => ReviewRequest("reject"));
        tools.Controls.AddRange([Action("Preview connection", () => SelectedRequest is { } request ? RunRequest(() => PreviewRequest(request)) : Task.CompletedTask),
            approveRequest, rejectRequest, Action("Details…", () => SelectedRequest is { } request ? OpenRequestCard(request) : Task.CompletedTask), Action("Refresh", RefreshDashboard)]);
        deploymentRequests.SelectionChanged += (_, _) => UpdateDeploymentRequestActions();
        return Page("Enrollment Requests", "Host Only approval requests", requestSummary, tools, deploymentRequests);
    }

    private void UpdateDeploymentRequestActions()
    {
        if (approveRequest is null || rejectRequest is null) return;
        var selected = SelectedRequest;
        rejectRequest.Enabled = !busy && selected is not null;
        approveRequest.Enabled = rejectRequest.Enabled;
    }

    private async Task ReadDeploymentRequests()
    {
        var response = await DeploymentRequest(new("requests"));
        if (IsDisposed) return;
        DisplayRequests(response.Requests ?? []);
    }

    private Task ReviewRequest(string operation)
    {
        var selected = SelectedRequest;
        if (selected is null)
            return Task.CompletedTask;
        return RunRequest(async () =>
        {
            var response = await DeploymentRequest(new(operation, Id: selected.Id));
            if (IsDisposed) return;
            DisplayRequests(response.Requests ?? []);
            feedback.Text = operation == "approve" ? $"Approved {selected.Name}. It will appear under New Enrollments." : $"Rejected {selected.Name}.";
        });
    }

    private void DisplayRequests(DeploymentRequestInfo[] requests)
    {
        var selected = SelectedRequest?.Id;
        if (!deploymentRequests.Rows.Cast<DataGridViewRow>().Select(r => r.Tag as DeploymentRequestInfo).SequenceEqual(requests))
        {
            deploymentRequests.Rows.Clear();
            foreach (var item in requests)
            {
                var row = deploymentRequests.Rows[deploymentRequests.Rows.Add(item.Name,
                    MachineCard.TypeLabel(item.MachineKind), item.Expires.LocalDateTime.ToString("g"))];
                row.Tag = item;
            }
            RestoreSelection(deploymentRequests, row => selected is not null && (row.Tag as DeploymentRequestInfo)?.Id == selected);
        }
        requestSummary.Text = requests.Length == 0 ? "No requests are waiting." :
            $"{requests.Length} pending. Double-click to preview, or select a machine and approve its enrollment.";
        UpdateDeploymentRequestActions();
    }

    private async Task PreviewRequest(DeploymentRequestInfo request)
    {
        var reply = await DeploymentRequest(new("preview", Id: request.Id));
        string id = reply.EnrollmentId ?? throw new IOException("Nest did not start a preview.");
        feedback.Text = $"Waiting for {request.Name} to start its administrator preview…";
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (!IsDisposed && DateTime.UtcNow < deadline)
        {
            var options = await Post<NestCommand, NestGrantOptions>("/admin/seeds", new("grant-options"));
            if (options.Hosts.Any(h => h.Id == id && h.Pending is null))
            {
                OpenBirdsEye();
                await nestViewer!.OpenDesktop(new(id, request.Name + " · Preview", true, true, true, null, DateTimeOffset.UtcNow, true));
                feedback.Text = $"Previewing {request.Name}. Approve or reject its enrollment from Enrollment Requests.";
                return;
            }
            await Task.Delay(1000);
        }
        if (!IsDisposed) feedback.Text = "The machine has not connected yet. Retry Preview while its Host Only service is running.";
    }
}
