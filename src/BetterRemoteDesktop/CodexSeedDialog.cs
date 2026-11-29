using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed class CodexSeedDialog : Form
{
    private const int Limit = 8192;
    private readonly TextBox handoff = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical };
    private readonly Label status = new() { AutoSize = true };
    private readonly Button generate = new() { Text = "Generate New", AutoSize = true };
    private readonly Button copy = new() { Text = "Copy Agentic Handoff", AutoSize = true, Enabled = false };
    private readonly ComboBox nests = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CancellationTokenSource closing = new();

    internal CodexSeedDialog()
    {
        Text = "View BiRD SEED";
        Icon = AppBrand.WindowIcon;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(680, 475);
        MinimumSize = new Size(540, 390);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = "Agentic Seed · one account-free desktop claim", AutoSize = true });
        nests.AccessibleName = "Nest relay";
        nests.DisplayMember = nameof(CloudEndpoint.Url);
        layout.Controls.Add(nests);
        layout.Controls.Add(handoff);
        layout.Controls.Add(status);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.AddRange([generate, copy]);
        layout.Controls.Add(actions);
        Controls.Add(layout);
        AppAppearance.StyleButton(generate, primary: true);
        AppAppearance.StyleButton(copy);
        var endpoints = CloudTransport.ReadHostEndpoints(WindowsHostService.StateDirectory);
        CloudTransport.RequireSeparateHostEnrollments(WindowsHostService.StateDirectory, endpoints);
        nests.Items.AddRange(endpoints);
        nests.Visible = endpoints.Length > 1;
        generate.Enabled = endpoints.Length > 0;
        if (endpoints.Length > 0) nests.SelectedIndex = 0;
        else status.Text = "Wait for this service to finish enrolling with Nest.";
        Shown += async (_, _) => await RefreshSeed(false);
        nests.SelectedIndexChanged += async (_, _) => await RefreshSeed(false);
        generate.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "Generating a new Agentic Seed revokes the previous Agentic Seed and disconnects its session. Continue?",
                "Generate new Agentic Seed", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                await RefreshSeed(true);
        };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, handoff.Text), true, 10, 60);
                status.Text = "Copied to this computer’s clipboard.";
            }
            catch (ExternalException) { status.Text = "Windows clipboard is unavailable. Try again."; }
        };
        FormClosed += (_, _) => closing.Cancel();
    }

    private async Task RefreshSeed(bool create)
    {
        if (nests.SelectedItem is not CloudEndpoint endpoint) return;
        generate.Enabled = nests.Enabled = copy.Enabled = false;
        handoff.Clear();
        status.Text = "Checking with Nest…";
        try
        {
            // A host ID is scoped to its Nest. DPAPI binds the displayed code to the administrator who issued it.
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(endpoint.Url + "\n" + endpoint.HostId)));
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterRemoteDesktop", "CodexSeeds");
            string path = Path.Combine(dir, id + ".bin");
            BirdSeed? seed;
            if (create)
            {
                Directory.CreateDirectory(dir);
                seed = (await NestCli.Send(endpoint.Url, new NestCommand("codex-seed-create", HostId: endpoint.HostId),
                    endpoint.Key, closing.Token)).Seed ?? throw new IOException("Nest did not return an Agentic Seed.");
                PrivateNestFile.Write(path, seed, Limit);
            }
            else
            {
                seed = PrivateNestFile.Read<BirdSeed>(path, Limit);
                if (seed?.Expires > DateTimeOffset.UtcNow)
                    await NestCli.Send(endpoint.Url, new NestCommand("codex-seed-status", HostId: endpoint.HostId, Code: seed.Code),
                        endpoint.Key, closing.Token);
                else seed = null;
            }
            if (IsDisposed) return;
            if (seed is null)
            {
                status.Text = "No unclaimed Agentic Seed. Choose Generate New to issue one.";
                return;
            }
            handoff.Text = NestProtocol.CodexSeedHandoff(seed, endpoint.Url, Environment.MachineName);
            handoff.SelectionStart = 0;
            copy.Enabled = true;
            status.Text = "Share this handoff privately with the Agentic session.";
        }
        catch (NestRequestFailed ex) when (!create && ex.Status == HttpStatusCode.NotFound)
        {
            if (!IsDisposed) status.Text = "The previous Seed was claimed, replaced, or revoked.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or HttpRequestException or
            System.Security.Cryptography.CryptographicException or OperationCanceledException)
        {
            if (!IsDisposed) status.Text = ex.Message;
        }
        finally
        {
            if (!IsDisposed) generate.Enabled = nests.Enabled = true;
        }
    }
}
