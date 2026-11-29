using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop.Presentation;

// Session-scoped Named Pipe IPC between the host service (ConsoleWorker / standalone Host)
// and the local desktop tray menu (AppTray / ServiceTray / Show-BRDHostOnlyTray.ps1).
internal sealed class PresentationControlServer : IDisposable
{
    private const int MaxMessageBytes = 1024;
    private readonly LocalPresentationServer server;
    private readonly string pipeName;
    private readonly uint expectedSessionId;
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;

    internal string PipeName => pipeName;

    internal static string DefaultPipeNameForCurrentSession()
    {
        using var proc = Process.GetCurrentProcess();
        return $"BiRD.LocalPresentation.{proc.SessionId}";
    }

    internal PresentationControlServer(LocalPresentationServer server, string? customPipeName = null)
    {
        this.server = server;
        using var proc = Process.GetCurrentProcess();
        expectedSessionId = (uint)proc.SessionId;
        pipeName = customPipeName ?? $"BiRD.LocalPresentation.{expectedSessionId}";
        loop = Task.Run(() => RunAsync(cts.Token), CancellationToken.None);
    }

    private static PipeSecurity BuildPipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        // Also allow current user explicitly (needed for non-interactive self-tests / standalone hosts).
        if (WindowsIdentity.GetCurrent().User is { } currentUser)
        {
            security.AddAccessRule(new PipeAccessRule(
                currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        return security;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var security = BuildPipeSecurity();
        int activeInstances = 0;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            bool counted = false;
            try
            {
                bool requireFirst = Volatile.Read(ref activeInstances) == 0;
                var options = PipeOptions.Asynchronous | (requireFirst ? PipeOptions.FirstPipeInstance : PipeOptions.None);
                pipe = NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    options,
                    inBufferSize: 2048,
                    outBufferSize: 2048,
                    security);
                Interlocked.Increment(ref activeInstances);
                counted = true;
                await pipe.WaitForConnectionAsync(ct);
                if (!VerifyClientSession(pipe))
                {
                    pipe.Dispose();
                    Interlocked.Decrement(ref activeInstances);
                    continue;
                }
                var connected = pipe;
                pipe = null;
                counted = false;
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(connected, ct); }
                    finally { Interlocked.Decrement(ref activeInstances); }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException) { pipe?.Dispose(); if (counted) Interlocked.Decrement(ref activeInstances); break; }
            catch (ObjectDisposedException) { pipe?.Dispose(); if (counted) Interlocked.Decrement(ref activeInstances); break; }
            catch { pipe?.Dispose(); if (counted) Interlocked.Decrement(ref activeInstances); await Task.Delay(250, ct); }
        }
    }

    private bool VerifyClientSession(NamedPipeServerStream pipe)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint clientPid))
                return false;
            if (!ProcessIdToSessionId(clientPid, out uint clientSession))
                return false;
            return clientSession == expectedSessionId;
        }
        catch { return false; }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true) { AutoFlush = true };

                string? line = await reader.ReadLineAsync(timeout.Token);
                if (string.IsNullOrWhiteSpace(line) || line.Length > MaxMessageBytes) return;

                object response;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    string op = doc.RootElement.TryGetProperty("op", out var opEl) ? (opEl.GetString() ?? "") : "";
                    PresentationStatus status = op switch
                    {
                        "status" => server.GetStatus(),
                        "enable" => server.Enable(
                            doc.RootElement.TryGetProperty("requirePin", out var rp) && rp.ValueKind == JsonValueKind.True,
                            doc.RootElement.TryGetProperty("pin", out var pinEl) && pinEl.ValueKind == JsonValueKind.String ? pinEl.GetString() : null),
                        "disable" => DisableAndStatus(),
                        _ => throw new InvalidOperationException("Unknown presentation command.")
                    };
                    response = new { ok = true, error = (string?)null, data = status };
                }
                catch (Exception ex)
                {
                    response = new { ok = false, error = ex.Message, data = (PresentationStatus?)null };
                }

                await writer.WriteLineAsync(JsonSerializer.Serialize(response));
            }
            catch { }
        }
    }

    private PresentationStatus DisableAndStatus()
    {
        server.Disable();
        return server.GetStatus();
    }

    public void Dispose()
    {
        try { cts.Cancel(); } catch { }
        // Unblock WaitForConnectionAsync cleanly by waking nothing — async WaitForConnectionAsync honors cts.
        try { loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
        cts.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(nint pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
}

public static class PresentationControlClient
{
    public static bool TryGetStatus(out PresentationStatusInfo? status, string? pipeName = null, int timeoutMs = 400)
    {
        status = null;
        try
        {
            var resp = SendCommand(new { op = "status" }, pipeName, timeoutMs);
            if (resp is { Ok: true, Data: { } data })
            {
                status = data;
                return true;
            }
        }
        catch { }
        return false;
    }

    public static PresentationStatusInfo Enable(bool requirePin, string? pin = null, string? pipeName = null)
    {
        var resp = SendCommand(new { op = "enable", requirePin, pin }, pipeName, 2500);
        if (resp is not { Ok: true, Data: { } data })
            throw new InvalidOperationException(resp?.Error ?? "Could not reach the running BiRD host service.");
        return data;
    }

    public static PresentationStatusInfo Disable(string? pipeName = null)
    {
        var resp = SendCommand(new { op = "disable" }, pipeName, 2500);
        if (resp is not { Ok: true, Data: { } data })
            throw new InvalidOperationException(resp?.Error ?? "Could not reach the running BiRD host service.");
        return data;
    }

    private sealed record PipeResponse(bool Ok, string? Error, PresentationStatusInfo? Data);

    private static PipeResponse? SendCommand(object payload, string? pipeName, int timeoutMs)
    {
        string target = pipeName ?? PresentationControlServer.DefaultPipeNameForCurrentSession();
        using var client = new NamedPipeClientStream(".", target, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        client.Connect(timeoutMs);
        HostResourceBridge.VerifyTrustedPipeServer(client);
        using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, Encoding.UTF8, false, 1024, leaveOpen: true);
        writer.WriteLine(JsonSerializer.Serialize(payload));
        string? line = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(line)) return null;
        return JsonSerializer.Deserialize<PipeResponse>(line, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }
}

public sealed record PresentationStatusInfo(
    bool Enabled,
    string? Url,
    string? Pin,
    bool RequirePin,
    int Viewers,
    int Port,
    string? LanAddress);

public sealed class PresentationDialog : Form
{
    private readonly Label titleLabel = new() { AutoSize = true, Font = new Font("Segoe UI", 12, FontStyle.Bold), ForeColor = Color.FromArgb(236, 244, 252) };
    private readonly Label subtitleLabel = new() { AutoSize = false, Height = 36, Font = new Font("Segoe UI", 9), ForeColor = Color.FromArgb(154, 180, 206) };
    private readonly CheckBox pinCheck = new() { Text = "Require 4-digit PIN in browser", AutoSize = true, ForeColor = Color.FromArgb(226, 238, 250) };
    private readonly TextBox pinBox = new() { MaxLength = 4, Width = 86, TextAlign = HorizontalAlignment.Center, Font = new Font("Consolas", 13, FontStyle.Bold), BackColor = Color.FromArgb(10, 20, 32), ForeColor = Color.FromArgb(236, 244, 252), BorderStyle = BorderStyle.FixedSingle };
    private readonly TextBox urlBox = new() { ReadOnly = true, Width = 380, Font = new Font("Consolas", 10), BackColor = Color.FromArgb(10, 20, 32), ForeColor = Color.FromArgb(125, 211, 252), BorderStyle = BorderStyle.FixedSingle };
    private readonly Label pinDisplay = new() { AutoSize = true, Font = new Font("Consolas", 11, FontStyle.Bold), ForeColor = Color.FromArgb(250, 204, 21) };
    private readonly Label viewerLabel = new() { AutoSize = true, Font = new Font("Segoe UI", 9, FontStyle.Bold), ForeColor = Color.FromArgb(74, 222, 128) };
    private readonly Label noteLabel = new() { AutoSize = true, Font = new Font("Segoe UI", 8.5f), ForeColor = Color.FromArgb(148, 163, 184) };
    private readonly Button primaryBtn = new() { Width = 148, Height = 34, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(2, 132, 199), ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
    private readonly Button copyBtn = new() { Text = "Copy Link", Width = 110, Height = 34, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(28, 46, 66), ForeColor = Color.FromArgb(236, 244, 252), Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
    private readonly Button closeBtn = new() { Text = "Close", Width = 88, Height = 34, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(22, 34, 48), ForeColor = Color.FromArgb(200, 216, 232), Font = new Font("Segoe UI", 9.5f) };
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 1500 };

    private PresentationStatusInfo currentStatus;

    public PresentationDialog(PresentationStatusInfo initial)
    {
        currentStatus = initial;
        Text = "BiRD Presentation";
        Icon = AppBrand.WindowIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(14, 26, 40);
        ForeColor = Color.FromArgb(236, 244, 252);
        ClientSize = new Size(428, 252);

        primaryBtn.FlatAppearance.BorderSize = 0;
        copyBtn.FlatAppearance.BorderColor = Color.FromArgb(56, 86, 118);
        closeBtn.FlatAppearance.BorderColor = Color.FromArgb(44, 64, 86);

        titleLabel.Location = new Point(22, 18);
        subtitleLabel.Location = new Point(22, 46);
        subtitleLabel.Width = 384;

        pinCheck.Location = new Point(22, 92);
        pinBox.Location = new Point(250, 88);
        pinBox.Text = RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
        pinBox.Enabled = false;
        pinCheck.CheckedChanged += (_, _) => pinBox.Enabled = pinCheck.Checked;

        urlBox.Location = new Point(22, 92);
        pinDisplay.Location = new Point(22, 126);
        viewerLabel.Location = new Point(22, 152);
        noteLabel.Location = new Point(22, 174);

        primaryBtn.Location = new Point(22, 202);
        copyBtn.Location = new Point(180, 202);
        closeBtn.Location = new Point(318, 202);

        primaryBtn.Click += (_, _) => TogglePresentation();
        copyBtn.Click += (_, _) => CopyLinkToClipboard();
        closeBtn.Click += (_, _) => Close();

        Controls.AddRange([titleLabel, subtitleLabel, pinCheck, pinBox, urlBox, pinDisplay, viewerLabel, noteLabel, primaryBtn, copyBtn, closeBtn]);
        ApplyState(currentStatus);

        refreshTimer.Tick += (_, _) =>
        {
            if (PresentationControlClient.TryGetStatus(out var latest) && latest is not null)
                ApplyState(latest);
        };
        refreshTimer.Start();
    }

    private void TogglePresentation()
    {
        try
        {
            if (currentStatus.Enabled)
            {
                currentStatus = PresentationControlClient.Disable();
                ApplyState(currentStatus);
            }
            else
            {
                string? pin = pinCheck.Checked ? pinBox.Text.Trim() : null;
                if (pinCheck.Checked && (pin is null || pin.Length != 4 || !pin.All(char.IsAsciiDigit)))
                {
                    MessageBox.Show(this, "Enter a 4-digit numeric PIN.", "BiRD Presentation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    pinBox.Focus();
                    return;
                }
                currentStatus = PresentationControlClient.Enable(pinCheck.Checked, pin);
                ApplyState(currentStatus);
                CopyLinkToClipboard(silent: true);
                noteLabel.Text = "Link copied to clipboard. Anyone on your local network can view.";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "BiRD Presentation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void CopyLinkToClipboard(bool silent = false)
    {
        if (string.IsNullOrEmpty(currentStatus.Url)) return;
        string text = currentStatus.RequirePin && !string.IsNullOrEmpty(currentStatus.Pin)
            ? $"{currentStatus.Url} (PIN: {currentStatus.Pin})"
            : currentStatus.Url;
        try
        {
            Clipboard.SetText(text);
            if (!silent) noteLabel.Text = "Copied presentation link to clipboard.";
        }
        catch { }
    }

    private void ApplyState(PresentationStatusInfo state)
    {
        currentStatus = state;
        if (state.Enabled)
        {
            titleLabel.Text = "Presentation is Live (View Only)";
            subtitleLabel.Text = "Share this LAN link for view-only browser access. Audio starts muted with an Unmute option.";
            pinCheck.Visible = false;
            pinBox.Visible = false;
            urlBox.Visible = true;
            urlBox.Text = state.Url ?? "";
            pinDisplay.Visible = state.RequirePin && !string.IsNullOrEmpty(state.Pin);
            pinDisplay.Text = pinDisplay.Visible ? $"Browser PIN:  {state.Pin}" : "";
            viewerLabel.Visible = true;
            viewerLabel.Text = state.Viewers == 1 ? "● 1 browser viewer connected" : $"● {state.Viewers} browser viewers connected";
            if (string.IsNullOrEmpty(noteLabel.Text))
                noteLabel.Text = "Closing this window keeps Presentation running until you disable it.";
            primaryBtn.Text = "Disable Presentation";
            primaryBtn.BackColor = Color.FromArgb(185, 28, 28);
            copyBtn.Visible = true;
        }
        else
        {
            titleLabel.Text = "Enable LAN Presentation";
            subtitleLabel.Text = "Creates a temporary local-network URL so anyone on your LAN can watch this screen in a browser (View Only).";
            pinCheck.Visible = true;
            pinBox.Visible = true;
            urlBox.Visible = false;
            pinDisplay.Visible = false;
            viewerLabel.Visible = false;
            noteLabel.Text = "Stays active until you click Disable Presentation or restart the host.";
            primaryBtn.Text = "Enable Presentation";
            primaryBtn.BackColor = Color.FromArgb(2, 132, 199);
            copyBtn.Visible = false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) refreshTimer.Dispose();
        base.Dispose(disposing);
    }
}
