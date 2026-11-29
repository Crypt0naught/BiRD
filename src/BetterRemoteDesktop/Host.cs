using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using System.Diagnostics;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private readonly string directory;
    private readonly IPAddress address;
    private readonly bool synthetic;
    private readonly bool awake;
    private readonly bool jiggle;
    private readonly string? transferFolder;
    private readonly ConsoleDesktop? consoleDesktop;
    private readonly Action? secureAttention;
    private readonly Action? requestUpdate;
    private readonly Action? requestRestart;
    private readonly Func<bool> lockLocalInput;
    private readonly Func<bool> allowLocalInputPause;
    private readonly Func<bool> allowMediaHub;
    private Func<ILocalInputBlock?>? startLocalInputBlock;
    private ILocalInputBlock? localInputBlock;
    private bool awaitingLocalDesktop;
    internal HostConnectionDiagnostics? ConnectionDiagnostics { private get; init; }
    internal bool EphemeralLoopbackPort { get; init; }
    internal bool HeadlessRelayOnly { get; init; }
    internal Func<bool>? MediaHubAllowed { private get; init; }
    private string? ActiveTransferFolder => consoleDesktop is null || ServerAccess.ServiceFileSharingEnabled ? transferFolder : null;
    private readonly JobRunner? jobs;
    private CloudEndpoint[] enrollments = [];
    private VideoCodecSupport encoders;
    private string? activeDesktop;
    private long desktopGeneration;
    private long lastInteractiveInput;
    private long lastInteractiveAction;
    private long audioDesktopInvalidation, audioDesktopReconciled;
    // Test-only desktop source exercises the real transport/capture transition without switching Windows.
    internal Func<string>? DesktopTestSource;
    private readonly object desktopTestGate = new();
    private sealed class DesktopUnavailableException(Exception inner) : InvalidOperationException("The console desktop is unavailable.", inner);
    private sealed class DesktopChangedException() : IOException("Windows switched desktops. Reconnect to the new desktop.");
    private const int MaximumSessions = 64;
    private readonly SemaphoreSlim slots = new(MaximumSessions);
    private readonly object admissionGate = new();
    private bool updateDrain;
    private const int MaximumVideoSessions = 16;
    private readonly SemaphoreSlim videoSlot = new(MaximumVideoSessions);
    private readonly SemaphoreSlim transferSlot = new(1);
    private readonly object inputGate = new();
    private readonly ControlLease control = new(TimeProvider.System);
    private ControlLease.Session? dragOwner;
    private Point dragStart;
    private Point dragPosition;
    private bool dragPressed;
    private long dragActivity;
    private int viewers;
    private readonly ViewerRegistry viewerRegistry = new();
    private readonly HashSet<string> codexExclusions = new(StringComparer.Ordinal);
    private readonly FocusTracker focus = new();
    public Host(string directory, IPAddress address, bool synthetic, bool awake, bool jiggle, bool shareFiles = false)
        : this(directory, address, synthetic, awake, jiggle, shareFiles, lockLocalInput: true) { }

    internal Host(string directory, IPAddress address, bool synthetic, bool awake, bool jiggle, bool shareFiles, bool lockLocalInput)
        : this(directory, address, synthetic, awake, jiggle, shareFiles, null, lockLocalInput: () => lockLocalInput) { }

    internal Host(string directory, IPAddress address, bool synthetic, bool awake, bool jiggle, bool shareFiles,
        ConsoleDesktop? consoleDesktop, JobRunner? jobs = null, Action? secureAttention = null, Action? requestUpdate = null,
        Func<bool>? lockLocalInput = null, Func<bool>? allowLocalInputPause = null, Action? requestRestart = null,
        Func<bool>? allowMediaHub = null)
    {
        if (synthetic && !IPAddress.IsLoopback(address)) throw new ArgumentException("Test-pattern hosts must bind to loopback.");
        this.directory = directory; this.address = address; this.synthetic = synthetic; this.awake = awake; this.jiggle = jiggle;
        this.consoleDesktop = consoleDesktop;
        this.secureAttention = secureAttention;
        this.requestUpdate = requestUpdate;
        this.requestRestart = requestRestart;
        this.lockLocalInput = lockLocalInput ?? (() => true);
        this.allowLocalInputPause = allowLocalInputPause ?? this.lockLocalInput;
        this.allowMediaHub = allowMediaHub ?? (() => consoleDesktop is not null ? ServerAccess.ServiceMediaHubAllowed : ServerAccess.DesktopMediaHubAllowed);
        this.jobs = jobs;
        transferFolder = !synthetic && (shareFiles || consoleDesktop is not null) ? Path.Combine(directory, "Transfers") : null;
    }
    public async Task Run(CancellationToken ct, Action<string>? log = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = lifetime.Token;
        using var caretEvents = synthetic || jobs is not null ? null : new TypingCaretEvents(
            TypingCaretReader.Invalidate, revision => { _ = TypingCaretReader.Read(revision); }, consoleSession: consoleDesktop is not null);
        textFocusEvents = caretEvents;
        using var resumeCleanup = new System.Threading.Timer(_ =>
        {
            if (!resumeGate.Wait(0)) return;
            try { ResumeStore.Cleanup(); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            finally { resumeGate.Release(); }
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
        var settings = Identity.Create(directory, 47990);
        enrollments = CloudTransport.ReadHostEndpoints(directory);
        if (ActiveTransferFolder is { } folder) FileTransfer.PrepareFolder(folder, machine: consoleDesktop is not null);
        // Windows Schannel requires a user key container for the server key.
        // No certificate-store registration or machine-level key is needed.
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "host.pfx"), settings.Password, X509KeyStorageFlags.UserKeySet);
        var listener = new TcpListener(address, EphemeralLoopbackPort ? 0 : settings.Port);
        listener.Start(8);
        int actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        hostStopToken = ct;
        using var stop = ct.Register(listener.Stop);
        if (!synthetic && jobs is null)
            startLocalInputBlock = () => LocalInputBlock.TryStart(log ?? (consoleDesktop is not null ? WindowsHostService.Log : null));
        Task? keepAwake = awake ? Task.Factory.StartNew(() => Desktop.KeepAwake(ct, jiggle), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default) : null;
        Task watchInput = synthetic || jobs is not null ? Task.CompletedTask : WatchInput(ct);
        Task watchAudio = synthetic || jobs is not null ? Task.CompletedTask : WatchAudioRouting(ct, log);
        Task? notice = jobs is null && !synthetic && consoleDesktop is null && Environment.UserInteractive
            ? ControlNotice.Run(ShowOrdinaryControlNotice, ct, log) : null;
        log?.Invoke($"Listening on {address}:{actualPort}; TLS certificate pin {settings.Fingerprint}; synthetic={synthetic}");
        var active = new List<Task>();
        try
        {
            if (jobs is null && !synthetic && !HeadlessRelayOnly) active.Add(RunOptionalWireGuard(ct, log));
            if (jobs is null && !synthetic && !HeadlessRelayOnly) active.Add(RunLocalResourceBridge(ct, log));
            if (jobs is null && !HeadlessRelayOnly && (!synthetic || SshConfiguration is not null))
            {
                if (OptionalSshWaitsForWireGuard()) active.Add(StartOptionalSsh(ct, log));
                else await StartOptionalSsh(ct, log);
            }
            if (consoleDesktop is not null && jobs is null) active.Add(PublishTrayActivity(ct));
            if (jobs is null) encoders = await VideoCodecSupport.Encoders.WaitAsync(ct);
            if (!HeadlessRelayOnly) active.Add(RunLocalQuicListener(address, actualPort, certificate, settings, ct, log));
            Task ServeRelayedStream(Stream relayStream, CancellationToken token)
            {
                if (!TryAdmit()) return Task.CompletedTask;
                return ServeCore(tcp: null, preAuthenticatedStream: null, certificate, settings, token, log, rawTransport: relayStream);
            }
            active.Add(CloudTransport.RunHostDirect(directory, ServeRelayedStream, ct, log));
            active.Add(CloudTransport.RunHostQuicDirect(directory, ServeRelayedStream, ct, log));
            if (!synthetic && jobs is null)
            {
                Volatile.Write(ref videoCapacity, null);
                Action<string>? benchmarkLog = consoleDesktop is not null ? WindowsHostService.Log : log;
                active.Add(MeasureStartupVideo(ct, benchmarkLog));
            }
            if (!synthetic && !HeadlessRelayOnly)
            {
                string advertised = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
                    ? Environment.MachineName : address.ToString();
                var target = new BirdSeedTarget(advertised, actualPort, certificate.GetCertHashString(HashAlgorithmName.SHA256));
                string kind = jobs is not null ? "runner" : consoleDesktop is null ? "desktop" : "service";
                var inventory = NestHostReport.Capture(null, address);
                var inventoryAt = Stopwatch.GetTimestamp();
                active.AddRange(enrollments.Select(endpoint => NestCli.ReportHost(endpoint, target, kind, ct, () =>
                {
                    lock (inputGate)
                    {
                        if (Stopwatch.GetElapsedTime(inventoryAt) > TimeSpan.FromMinutes(1))
                        { inventory = NestHostReport.Capture(null, address); inventoryAt = Stopwatch.GetTimestamp(); }
                        var presence = viewerRegistry.Snapshot(control.Owner);
                        return inventory with { Controller = presence.Controller, Viewers = presence.Viewers, Activity = presence.Activity,
                            CodexActivities = viewerRegistry.ToolActivities, LiveViews = presence.LiveViews,
                            VideoCapacity = Volatile.Read(ref videoCapacity), VideoTiming = CurrentVideoTiming() };
                    }
                }, excluded =>
                {
                    lock (inputGate)
                    {
                        if (excluded) codexExclusions.Add(endpoint.HostId); else codexExclusions.Remove(endpoint.HostId);
                        if (codexExclusions.Count != 0) viewerRegistry.DisconnectCodex();
                    }
                })));
            }
            if (jobs is null)
            {
                log?.Invoke($"Video encoders: {encoders}");
                if (encoders.HardwareNames is { Length: > 0 } hardware)
                    log?.Invoke($"Hardware video encoders: {string.Join(", ", hardware)}");
                DisablePowerThrottling();
                StartLocalPresentationControl(log);
            }
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                if (!TryAdmit()) { client.Dispose(); continue; }
                active.RemoveAll(t => t.IsCompleted);
                active.Add(Serve(client, certificate, settings, ct, log));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        finally
        {
            StopLocalPresentationControl();
            lifetime.Cancel();
            listener.Stop();
            try
            {
                await watchAudio;
                await Task.WhenAll(active);
            }
            finally { await RetireOptionalSsh(); }
            await watchInput;
            if (keepAwake is not null) await keepAwake;
            if (notice is not null) await notice;
        }
    }

    private static void DisablePowerThrottling()
    {
        // Prevent Windows 11 EcoQoS from parking the service-hosted capture/encode/input
        // process on throttled low-clock cores or coalescing its timers.
        try
        {
            var state = new ProcessPowerThrottlingState { Version = 1, ControlMask = 1, StateMask = 0 };
            nint proc = GetCurrentProcess();
            SetProcessInformation(proc, 4, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
            SetPriorityClass(proc, 0x00008000); // ABOVE_NORMAL_PRIORITY_CLASS
        }
        catch { /* Best-effort OS scheduling hint. */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessInformation(nint process, int infoClass, ref ProcessPowerThrottlingState info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetPriorityClass(nint process, uint priorityClass);

    private bool TryAdmit()
    {
        lock (admissionGate) return !updateDrain && slots.Wait(0);
    }

    internal bool DrainForUpdate(bool requested)
    {
        lock (admissionGate) return updateDrain = requested && slots.CurrentCount == MaximumSessions;
    }

    private bool ShowOrdinaryControlNotice()
    {
        lock (inputGate) return control.Owner is not null && localInputBlock is null;
    }

    private bool HasController()
    {
        lock (inputGate) return control.Owner is not null;
    }

    internal string GetTrayActivity()
    {
        string baseActivity;
        lock (inputGate) baseActivity = viewerRegistry.TrayActivity(control.Owner);
        if (ActiveMediaHubIngestCount > 0)
        {
            const string hubNotice = "Nest Media Hub active (video E2E bypassed)";
            baseActivity = string.IsNullOrEmpty(baseActivity) ? hubNotice : $"{baseActivity} · {hubNotice}";
        }
        return AppendPresentationTrayActivity(baseActivity);
    }

    internal void DisconnectAllViewers()
    {
        lock (inputGate)
        {
            viewerRegistry.DisconnectAll();
            if (control.Owner is { } owner)
            {
                control.Drop(owner);
                focus.Enabled = false;
                pictureZoom.Clear();
                RestoreLocalInput();
            }
        }
    }

    private static bool IsAgenticSession(ControlLease.Session session) =>
        session.Agent is not null ||
        string.Equals(session.ClientKind, "codex", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(session.ClientKind, "agentic", StringComparison.OrdinalIgnoreCase);

    private bool IsSecureDesktopActive() =>
        (consoleDesktop is not null || DesktopTestSource is not null) &&
        !string.IsNullOrEmpty(activeDesktop) &&
        !string.Equals(activeDesktop, "Default", StringComparison.OrdinalIgnoreCase);

    private async Task PublishTrayActivity(CancellationToken stop)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TrayActivityDisplay.ServiceKey, writable: true);
            if (key is null) return;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(750));
            string? previous = null;
            try
            {
                do
                {
                    string description = GetTrayActivity();
                    if (description.Length != 0)
                        key.SetValue(TrayActivityDisplay.ServiceValue, TrayActivityDisplay.EncodeServiceActivity(description, DateTime.UtcNow));
                    else if (previous != description)
                        key.DeleteValue(TrayActivityDisplay.ServiceValue, throwOnMissingValue: false);
                    previous = description;
                }
                while (await timer.WaitForNextTickAsync(stop));
            }
            finally { key.DeleteValue(TrayActivityDisplay.ServiceValue, throwOnMissingValue: false); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            WindowsHostService.Log($"Could not publish remote activity to the tray ({ex.GetType().Name}).");
        }
    }

    private T OnDesktop<T>(Func<T> action, long? expected = null)
    {
        if (consoleDesktop is null && DesktopTestSource is null) return action();
        if (consoleDesktop is { } desktop) return desktop.Invoke(Attached);
        lock (desktopTestGate) return Attached();

        T Attached()
        {
            ReconcileAudioDesktop();
            string name;
            try { name = consoleDesktop is { } worker ? worker.Attach() : DesktopTestSource!(); }
            catch (InvalidOperationException ex)
            {
                if (activeDesktop is not null) Interlocked.Increment(ref desktopGeneration);
                activeDesktop = null;
                ResetDesktopInput();
                throw new DesktopUnavailableException(ex);
            }
            ReconcileAudioDesktop();
            if (activeDesktop != name)
            {
                activeDesktop = name;
                Interlocked.Increment(ref desktopGeneration);
                ResetDesktopInput();
            }
            if (expected is { } generation && desktopGeneration != generation)
                throw new DesktopChangedException();
            return action();
        }
    }

    // A fast audio probe may observe a desktop boundary that disappears before
    // this worker can attach. Preserve that boundary and reset input here, where
    // attachment/generation/input transitions have always been serialized.
    private void ReconcileAudioDesktop()
    {
        long observed = Volatile.Read(ref audioDesktopInvalidation);
        if (observed == Volatile.Read(ref audioDesktopReconciled)) return;
        Interlocked.Increment(ref desktopGeneration);
        activeDesktop = null;
        ResetDesktopInput();
        Volatile.Write(ref audioDesktopReconciled, observed);
    }

    private void ResetDesktopInput()
    {
        lock (inputGate)
        {
            if (localInputBlock is not null) RevokeLocalInputBlock();
            focus.Enabled = false;
            pictureZoom.Clear();
            if (control.Owner is { FollowsDesktopWithControl: false } owner) control.Drop(owner);
            if (dragOwner is { } dragging)
            {
                try { ReleaseDrag(dragging); }
                catch (InvalidOperationException) { /* The release stays queued until Windows accepts it. */ }
            }
        }
    }
    private async Task RunLocalQuicListener(IPAddress address, int port, X509Certificate2 certificate, HostConfig settings, CancellationToken ct, Action<string>? log)
    {
        if (!QuicTransport.IsSupported) return;
        await using var quicListener = await QuicTransport.TryStartListenerAsync(address, port, certificate, ct, log).ConfigureAwait(false);
        if (quicListener is null) return;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                System.Net.Quic.QuicConnection conn;
                try { conn = await quicListener.AcceptConnectionAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is System.Net.Quic.QuicException or IOException or ObjectDisposedException) { continue; }

                _ = Task.Run(async () =>
                {
                    await using (conn)
                    {
                        try
                        {
                            while (!ct.IsCancellationRequested)
                            {
                                var stream = await conn.AcceptInboundStreamAsync(ct).ConfigureAwait(false);
                                if (!TryAdmit())
                                {
                                    try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
                                    continue;
                                }
                                var qStream = new QuicTransportStream(conn, stream, ownsConnection: false);
                                _ = ServeCore(tcp: null, preAuthenticatedStream: qStream, certificate: null, settings, ct, log);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                        catch (Exception ex) when (ex is System.Net.Quic.QuicException or IOException or ObjectDisposedException) { }
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private Task Serve(TcpClient tcp, X509Certificate2 certificate, HostConfig settings, CancellationToken stop, Action<string>? log) =>
        ServeCore(tcp, preAuthenticatedStream: null, certificate, settings, stop, log);

    private async Task ServeCore(TcpClient? tcp, Stream? preAuthenticatedStream, X509Certificate2? certificate, HostConfig settings, CancellationToken stop, Action<string>? log, Stream? rawTransport = null)
    {
        var inputSession = new ControlLease.Session();
        var sshTickets = new List<string>();
        var controlChallenge = (!synthetic || embeddedSsh is not null) && jobs is null && enrollments.Length != 0
            ? new NestControlChallenge(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                enrollments.Select(enrollment => new NestControlEnrollment(enrollment.Url, enrollment.HostId)).ToArray())
            : null;
        long desktopAtAuthentication = 0;
        long commandDesktop = 0;
        try
        {
        using (tcp)
        using (Stream ssl = preAuthenticatedStream ?? new SslStream(rawTransport ?? tcp!.GetStream(), leaveInnerStreamOpen: rawTransport is not null))
        using (var authorization = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            var trace = new HostConnectionTrace(ConnectionDiagnostics is { } sink ? sink.Enqueue : null, stop, authorization.Token);
            stop = authorization.Token;
            Task? watchSeed = null;
            string? seedKey = null;
            bool presentation = false;
            bool adminPanel = false;
            bool authenticationReceived = false;
            string transferOwner = "";
            int negotiatedPlayoutMs = AudioPlayout.DelayMs;
            try
            {
                if (tcp is not null) tcp.NoDelay = true;
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    handshake.CancelAfter(TimeSpan.FromSeconds(8));
                    if (ssl is SslStream tlsStream)
                        await tlsStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate!, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, handshake.Token);
                    var auth = await Wire.Read<Request>(ssl, 4096, handshake.Token);
                    authenticationReceived = true;
                    if (auth.Op != "auth" || (!Wire.SecretEquals(auth.Token, settings.Token) &&
                        !(NestProtocol.IsBirdSeedKey(auth.Token) && await StartSeedWatch(auth.Token!, handshake.Token))))
                    {
                        await Wire.Write(ssl, new Reply(false, "Authentication failed."), handshake.Token);
                        return;
                    }
                    presentation = NestProtocol.IsPresentationKey(seedKey);
                    adminPanel = NestProtocol.IsAdminPanelKey(seedKey);
                    transferOwner = TransferResumeStore.Owner(auth.Token!);
                    if (jobs is not null && (presentation || adminPanel || NestProtocol.IsCodexKey(seedKey)))
                    {
                        await Wire.Write(ssl, new Reply(false, "Guest Seeds are for desktop hosts."), handshake.Token);
                        return;
                    }
                    trace.Authenticated = true;
                    if (jobs is null)
                        desktopAtAuthentication = OnDesktop(() =>
                        {
                            if (presentation && !synthetic) NativeClipboard.RequireNormalDesktop();
                            return commandDesktop = desktopGeneration;
                        });
                    inputSession.ConnectionStop = stop;
                    int requestedPlayout = auth.MinPlayoutDelayMs is int minDelay && AudioPlayout.IsSupportedDelay(minDelay)
                        ? Math.Max(AudioPlayout.HostPreferredDelayMs, minDelay) : AudioPlayout.DelayMs;
                    inputSession.MinPlayoutDelayMs = requestedPlayout;
                    lock (inputGate)
                    {
                        inputSession.Disconnect = authorization.Cancel;
                        viewerRegistry.Add(inputSession, transferOwner);
                        negotiatedPlayoutMs = Math.Max(requestedPlayout, viewerRegistry.WatchingMinPlayoutDelayMs());
                    }
                    bool input = !synthetic && !presentation && !adminPanel;
                    await Wire.Write(ssl, new Reply(true, Data: jobs is not null ? new { protocol = 1 } : new
                        { protocol = 1, diagnosticId = trace.DiagnosticId, agentSessions = true, viewerPresence = true, sharedVideo = true, viewerLink = inputSession.ViewerLink, video = VideoStream.Operation, videoDetail = true, focusVideo = true, videoRelayDetail = true, videoFast = true,
                            videoRelay30 = true, visualClick = input, drag = input, modifiedClick = input, agentControlRequests = input, cursorShape = input, cliActivity = true,
                            presentationPointer = presentation && !synthetic,
                            liveDesktopView = !presentation && !adminPanel, liveDesktopKeyframes = !presentation && !adminPanel,
                            exclusiveControl = input, controlHandoff = input, localInputLeaseControl = input, clipboard = input, clipboardShared = input, transferResume = input,
                            clipboardCapture = input, focusZoom = !synthetic, audio = !synthetic, publicTimeCheck = !adminPanel, mediaClock = !adminPanel,
                            aacLcAudio = !synthetic && !adminPanel, audioPlayout = !synthetic && !adminPanel, audioRestart = input,
                            videoPlayoutMs = !synthetic && !adminPanel ? negotiatedPlayoutMs : 0,
                            typingPreview = !synthetic || typingTestSource is not null ? 1 : 0,
                            typingManualPreview = !presentation && !adminPanel && (!synthetic || typingManualTestSource is not null) ? 1 : 0,
                            typingSharedFocus = !presentation && !adminPanel && (!synthetic || typingSharedFocusTest) ? 1 : 0,
                            textFocus = input ? 1 : 0,
                            pictureZoom = input,
                            userHandoff = !presentation && !adminPanel && (!synthetic || handoffTestUser is not null) ? 1 : 0,
                            userHandoffStatus = !presentation && !adminPanel && (!synthetic || handoffTestUser is not null) ? 1 : 0,
                            controlChallenge,
                            embeddedSsh = embeddedSsh?.CapabilityVersion ?? 0,
                            secureAttention = input && secureAttention is not null && SecureAttention.PolicyAllowsService,
                            hostRestart = input && requestRestart is not null,
                            screenshotKey = input ? inputSession.ScreenshotKey : null }), handshake.Token);
                }
                log?.Invoke("Authenticated connection.");
                while (!stop.IsCancellationRequested)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(ReferenceEquals(dragOwner, inputSession) ? DragGesture.Lease : TimeSpan.FromSeconds(30));
                    var request = await Wire.Read<Request>(ssl, 512 * 1024, deadline.Token);
                    if (request.ToolActivity is { } tool && (!tool.Valid() ||
                        inputSession.ClientKind is not ("cli" or "codex") && request is not { Op: ViewerRegistry.Register, ClientKind: "cli" or "codex" }))
                        throw new ArgumentException("Invalid tool activity.");
                    trace.Channel = HostConnectionDiagnostics.RequestChannel(request.Op);
                    if (adminPanel && request.Op is not ("status" or BrdHostAbout.Operation or "viewer-register" or "agent-read" or "agent-prompt"))
                    {
                        await Wire.Write(ssl, new Reply(false, "This administrator connection is limited to the Codex panel."), deadline.Token);
                        continue;
                    }
                    if (presentation && request.Op is not ("status" or BrdHostAbout.Operation or "screenshot" or "screenshot-focused" or
                        FocusedWindowBounds.Operation or VideoStream.Operation or AudioStream.Operation or PublicTimeCheck.Operation or
                        Remote.MediaClockOperation or ViewerRegistry.Register or AgentProtocol.Read or RemoteCursor.PresentationPointer))
                    {
                        await Wire.Write(ssl, new Reply(false, "This Presentation Seed allows viewing only."), deadline.Token);
                        continue;
                    }
                    if (jobs is not null)
                    {
                        await Wire.Write(ssl, await jobs.Handle(request, seedKey, deadline.Token), deadline.Token);
                        continue;
                    }
                    if (request.Op == AudioDiagnosticsGrant.Operation)
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(55));
                        await ServeAudioComparison(ssl, request, inputSession, controlChallenge, deadline.Token);
                        return;
                    }
                    if (request.Op == EmbeddedSsh.Operation)
                    {
                        if (embeddedSsh is null || sshTickets.Count >= 128 || request.Ssh is not { Operations: not null } open ||
                            controlChallenge is null || request.ControlProof?.Verify(enrollments, controlChallenge.Nonce, DateTimeOffset.UtcNow) is not { } sshAccount)
                        {
                            await Wire.Write(ssl, new Reply(false, "SSH_UNAVAILABLE_OR_UNAUTHORIZED"), deadline.Token);
                            continue;
                        }
                        try
                        {
                            var endpoint = await embeddedSsh.Open(open.Agent, open.Operations, sshAccount, request.ControlProof.HostId, deadline.Token);
                            sshTickets.Add(endpoint.Username);
                            await Wire.Write(ssl, new Reply(true, Data: endpoint), deadline.Token);
                        }
                        catch (UnauthorizedAccessException)
                        {
                            await Wire.Write(ssl, new Reply(false, "SSH_GRANT_DENIED"), deadline.Token);
                        }
                        continue;
                    }
                    if (request.Op == BrdHostAbout.Operation)
                    {
                        await Wire.Write(ssl, new Reply(true, Data: await About(deadline.Token)), deadline.Token);
                        continue;
                    }
                    if (request.Op == PublicTimeCheck.Operation)
                    {
                        await Wire.Write(ssl, new Reply(true, Data: await PublicTimeCheck.Run(deadline.Token)), deadline.Token);
                        continue;
                    }
                    if (request.Op == Remote.MediaClockOperation)
                    {
                        long received = AudioStream.ClockNow;
                        await Wire.Write(ssl, new Reply(true, Data: new MediaClockReply(received, AudioStream.ClockNow)), deadline.Token);
                        continue;
                    }
                    if (request.Op == RemoteCursor.PresentationPointer && presentation && !synthetic)
                    {
                        var point = OnDesktop(() =>
                        {
                            NativeClipboard.RequireNormalDesktop();
                            return RemoteCursor.VisiblePosition();
                        }, desktopAtAuthentication);
                        await Wire.Write(ssl, new Reply(true, Data: new { cursor = point is { } p ? new { p.X, p.Y } : null }), deadline.Token);
                        continue;
                    }
                    if (request.Op.StartsWith("resume-", StringComparison.Ordinal))
                    {
                        await ServeResume(ssl, request, transferOwner, inputSession, desktopAtAuthentication, stop);
                        continue;
                    }
                    if (ClipboardWire.IsCapture(request.Op))
                    {
                        await ServeScreenshot(ssl, request, inputSession, desktopAtAuthentication, stop);
                        if (request.Token is not null) return;
                        continue;
                    }
                    if (request.Op is ClipboardWire.Get or ClipboardWire.Put)
                    {
                        await ServeClipboard(ssl, request, inputSession, desktopAtAuthentication, stop);
                        continue;
                    }
                    if (request.Op is FileTransfer.Send or FileTransfer.Receive)
                    {
                        using (TrackFileTransfer(inputSession)) await ServeTransfer(ssl, request, deadline.Token, stop);
                        return;
                    }
                    if (request.Op is UserHandoff.Info or UserHandoff.Send or UserHandoff.Status)
                    {
                        using (request.Op == UserHandoff.Send ? TrackFileTransfer(inputSession) : null)
                            await ServeUserHandoff(ssl, request, desktopAtAuthentication, stop);
                        if (request.Op == UserHandoff.Send) return;
                        continue;
                    }
                    if (request.Op == AudioStream.Operation)
                    {
                        ReleaseControl(inputSession);
                        lock (inputGate) viewerRegistry.AttachAudio(inputSession);
                        try
                        {
                            await ServeAudio(ssl, request.AudioCodec, desktopAtAuthentication, deadline.Token, stop, log, trace.DiagnosticId, negotiatedPlayoutMs);
                        }
                        finally
                        {
                            lock (inputGate) viewerRegistry.DetachAudio(inputSession);
                        }
                        return;
                    }
                    if (request.Op == VideoStream.Operation)
                    {
                        ReleaseControl(inputSession);
                        if (request.VideoCast && !presentation) request = request with { VideoCast = false };
                        if (!request.SharedVideo || !request.FocusVideo)
                        {
                            await Wire.Write(ssl, new Reply(false, "Update this viewer to join the host's shared stream."), deadline.Token);
                            return;
                        }
                        if (!videoSlot.Wait(0))
                        {
                            await Wire.Write(ssl, new Reply(false, VideoStream.Busy), deadline.Token);
                            return;
                        }
                        ControlLease.Session? viewer = null;
                        LiveDesktopSnapshotQueue? liveSnapshots = null;
                        Guid liveView = Guid.Empty;
                        try
                        {
                            try
                            {
                                lock (inputGate)
                                {
                                    if (codexExclusions.Count != 0 && (inputSession.ClientKind == "codex" || request.ClientKind == "codex"))
                                        throw new InvalidOperationException("This machine is marked Not For Codex.");
                                    viewer = viewerRegistry.Attach(request.ViewerLink, transferOwner);
                                    if (request.LiveDesktopView && (presentation || viewer.ClientKind != "cli" &&
                                        (viewer.ClientKind != "codex" || viewer.Agent is null || codexExclusions.Count != 0)))
                                        throw new InvalidOperationException("Live desktop viewing is unavailable for this connection.");
                                    if (request.LiveDesktopView && viewer.ClientKind == "codex")
                                    {
                                        if (viewer.LiveSnapshots is not null) throw new InvalidOperationException("A live desktop stream is already open for this observer.");
                                        viewer.LiveSnapshots = liveSnapshots = new();
                                    }
                                    viewer.VideoProfile = request;
                                }
                            }
                            catch (InvalidOperationException ex)
                            {
                                await Wire.Write(ssl, new Reply(false, ex.Message), deadline.Token);
                                return;
                            }
                            using var viewLifetime = request.LiveDesktopView
                                ? CancellationTokenSource.CreateLinkedTokenSource(stop, viewer.ConnectionStop) : null;
                            await ServeFocusedVideo(ssl, request, desktopAtAuthentication, deadline.Token, viewLifetime?.Token ?? stop, trace,
                                followsDesktop: !presentation, onFirstFrame: request.LiveDesktopView ? () =>
                                {
                                    lock (inputGate) liveView = viewerRegistry.StartLiveView(viewer);
                                } : null, liveSnapshots: liveSnapshots,
                                blockSecureDesktop: IsAgenticSession(viewer));
                        }
                        finally
                        {
                            try
                            {
                                if (viewer is not null) lock (inputGate)
                                {
                                    if (liveView != Guid.Empty) viewerRegistry.EndLiveView(liveView);
                                    if (liveSnapshots is not null) viewer.LiveSnapshots = null;
                                    viewerRegistry.Detach(viewer);
                                }
                            }
                            finally { videoSlot.Release(); }
                        }
                        return;
                    }
                    if (request.Op is TypingPreviewStream.Operation or TypingManualStream.Operation)
                    {
                        ReleaseControl(inputSession);
                        ControlLease.Session? viewer = null;
                        try
                        {
                            lock (inputGate)
                            {
                                viewer = viewerRegistry.Attach(request.ViewerLink, transferOwner);
                                if (codexExclusions.Count != 0 && viewer.ClientKind == "codex") throw new InvalidOperationException("This machine is marked Not For Codex.");
                            }
                            if (request.Op == TypingManualStream.Operation)
                                await ServeTypingManual(ssl, request, desktopAtAuthentication, deadline.Token, stop, trace);
                            else await ServeTypingPreview(ssl, request, desktopAtAuthentication, deadline.Token, stop, trace);
                        }
                        finally { if (viewer is not null) lock (inputGate) viewerRegistry.Detach(viewer); }
                        return;
                    }
                    using var screenshotPriority = request.Op is "screenshot" or "screenshot-focused"
                        ? screenshotVideoPriority.Begin(System.Diagnostics.Stopwatch.GetTimestamp()) : null;
                    Reply response;
                    try
                    {
                        var account = controlChallenge is not null && request.Op is (ControlLease.Claim or ControlLease.RequestTransfer or ViewerRegistry.Register or AgentProtocol.Prompt or BrdHostAbout.RestartOperation)
                            ? request.ControlProof?.Verify(enrollments, controlChallenge.Nonce, DateTimeOffset.UtcNow) : null;
                        if (request.Op == ViewerRegistry.Register)
                        {
                            // Viewer registration only updates in-memory presence metadata under inputGate.
                            // Keep it off the single ConsoleDesktop thread so desktop transitions or D3D11 init
                            // cannot stall or fail initial viewer registration.
                            object regResult;
                            lock (inputGate)
                            {
                                regResult = Handle(request, inputSession, account);
                                viewerRegistry.RecordTool(inputSession, request.ToolActivity);
                                viewerRegistry.RecordActivity(inputSession);
                            }
                            response = new Reply(true, Data: regResult);
                        }
                        else if (request.Op == BrdHostAbout.RestartOperation)
                        {
                            // Keep remote host restart off the single ConsoleDesktop thread so a
                            // headless, locked, or stalled desktop cannot block recovery.
                            object restartResult;
                            lock (inputGate)
                            {
                                ExpireControl();
                                restartResult = HandleHostRestart(inputSession, account);
                                viewerRegistry.RecordTool(inputSession, request.ToolActivity);
                                viewerRegistry.RecordActivity(inputSession);
                            }
                            response = new Reply(true, Data: restartResult);
                        }
                        else if (request.Op == MediaHubProtocol.IngestOp)
                        {
                            // Keep Media Hub ingest startup off the single ConsoleDesktop thread so
                            // desktop transitions cannot reject it with "Windows switched desktops".
                            object ingestResult = HandleMediaHubIngestRequest(request);
                            lock (inputGate)
                            {
                                viewerRegistry.RecordTool(inputSession, request.ToolActivity);
                                viewerRegistry.RecordActivity(inputSession);
                            }
                            response = new Reply(true, Data: ingestResult);
                        }
                        else
                        {
                            response = new Reply(true, Data: OnDesktop(() =>
                            {
                                bool changed = commandDesktop != desktopGeneration;
                                commandDesktop = desktopGeneration;
                                lock (inputGate)
                                {
                                    // Viewers that follow the desktop bind input to the displayed frame.
                                    // Older clients and agents must still obtain a fresh lease.
                                    if (inputSession.FollowsDesktopWithControl && IsDesktopInput(request.Op))
                                    {
                                        if (request.DesktopGeneration != desktopGeneration)
                                            throw new InvalidOperationException("Windows switched desktops. Wait for the updated picture.");
                                    }
                                    else if (changed && request.Op is not ("status" or ControlLease.Poll or ControlLease.Release or
                                        ViewerRegistry.Register or AgentProtocol.Read or LiveDesktopSnapshot.Operation))
                                        throw new InvalidOperationException("Windows switched desktops. Request control again.");
                                    if (adminPanel && request.Op is "agent-read" or "agent-prompt" && control.Owner?.PublicId != request.Token)
                                        throw new InvalidOperationException("The controlling session changed. Reopen its Codex badge.");
                                    var result = Handle(request, inputSession, account);
                                    if (IsDesktopInput(request.Op))
                                    {
                                        long inputTs = Stopwatch.GetTimestamp();
                                        Volatile.Write(ref lastInteractiveInput, inputTs);
                                        if (request.Op != "move") Volatile.Write(ref lastInteractiveAction, inputTs);
                                    }
                                    viewerRegistry.RecordTool(inputSession, request.ToolActivity);
                                    viewerRegistry.RecordActivity(inputSession);
                                    return result;
                                }
                            }, presentation ? desktopAtAuthentication : null));
                            // Release the desktop/input locks before waiting for the audio thread.
                            if (response.Data is Task<AudioCapture.RestartResult> restarted)
                                response = new Reply(true, Data: await restarted.WaitAsync(deadline.Token));
                        }
                    }
                    catch (DesktopUnavailableException) when (!presentation && request.Op is ControlLease.Poll or ControlLease.Release)
                    {
                        if (request.Op == ControlLease.Release)
                        {
                            ReleaseControl(inputSession);
                            response = new Reply(true, Data: new { applied = true, operation = request.Op });
                        }
                        else
                        {
                            lock (inputGate)
                            {
                                ExpireControl();
                                control.Touch(inputSession);
                                response = new Reply(true, Data: control.State(inputSession) with
                                { Presence = viewerRegistry.Snapshot(control.Owner), Notice = "Windows is switching desktops." });
                            }
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
                    { response = new Reply(false, ex.Message); }
                    await Wire.Write(ssl, response, deadline.Token);
                }
            }
            catch (EndOfStreamException) when (!authenticationReceived)
            { /* A certificate-only local identity check closes before application auth. */ }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException
                or System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                or System.Runtime.InteropServices.ExternalException)
            {
                trace.Failure(HostFailurePhase.Connection, ex);
                log?.Invoke("Connection closed: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (embeddedSsh is not null && sshTickets.Count != 0)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    foreach (string ticket in sshTickets)
                        try { await embeddedSsh.Cancel(ticket, cleanup.Token); }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException)
                        {
                            embeddedSsh.Abort();
                            log?.Invoke("SSH cleanup failed closed: " + ex.GetType().Name);
                            break;
                        }
                }
                try
                {
                    try { ReleaseControl(inputSession); }
                    catch (InvalidOperationException ex) { log?.Invoke("Could not release the mouse button: " + ex.Message); }
                    await authorization.CancelAsync();
                    if (watchSeed is not null) await watchSeed;
                }
                finally { lock (inputGate) viewerRegistry.Remove(inputSession); }
            }

            async Task<bool> StartSeedWatch(string token, CancellationToken ct)
            {
                foreach (var enrollment in enrollments)
                {
                    if (!await SeedAccepted(enrollment, token, ct)) continue;
                    seedKey = token;
                    watchSeed = WatchSeed(enrollment, token, authorization, trace);
                    return true;
                }
                return false;
            }
        }
        }
        catch (Exception ex) when (ex is InvalidOperationException or SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            log?.Invoke($"Connection setup ended early ({ex.GetType().Name}).");
        }
        finally
        {
            tcp?.Dispose();
            preAuthenticatedStream?.Dispose();
            slots.Release();
        }
    }

    internal static async Task<bool> SeedAccepted(CloudEndpoint endpoint, string token, CancellationToken ct, bool tolerateUnavailable = false)
        => await ValidateSeed(endpoint, token, ct, tolerateUnavailable) == SeedValidationOutcome.Accepted;

    internal static SeedValidationOutcome SeedFailureOutcome(Exception error) =>
        error is NestRequestFailed { Status: HttpStatusCode.Forbidden } ? SeedValidationOutcome.Rejected : SeedValidationOutcome.Unavailable;

    private static async Task<SeedValidationOutcome> ValidateSeed(CloudEndpoint endpoint, string token, CancellationToken ct, bool tolerateUnavailable = false)
    {
        try
        {
            await NestCli.Send(endpoint.Url, new NestCommand("seed-check", HostId: endpoint.HostId, Code: token), endpoint.Key, ct);
            return SeedValidationOutcome.Accepted;
        }
        catch (NestRequestFailed ex) when (ex.Status == HttpStatusCode.Forbidden) { return SeedValidationOutcome.Rejected; }
        catch (Exception ex) when (!tolerateUnavailable &&
            ex is IOException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { return SeedFailureOutcome(ex); }
    }

    private static async Task WatchSeed(CloudEndpoint endpoint, string token, CancellationTokenSource connection, HostConnectionTrace trace)
    {
        int consecutiveUnavailable = 0;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), connection.Token);
                var outcome = await ValidateSeed(endpoint, token, connection.Token);
                if (outcome == SeedValidationOutcome.Accepted)
                {
                    consecutiveUnavailable = 0;
                    continue;
                }
                // Fail closed immediately on explicit 403 revocation; tolerate up to 2 transient
                // WAN/HTTP hiccups (~9s total) before closing an active session on Unavailable.
                if (outcome == SeedValidationOutcome.Unavailable && ++consecutiveUnavailable < 3)
                    continue;
                trace.AuthorizationFailure(outcome); // Record before the existing fail-closed cancellation.
                await connection.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
    }
    private async Task ServeTransfer(Stream stream, Request request, CancellationToken setup, CancellationToken stop)
    {
        var folder = ActiveTransferFolder;
        if (folder is null || !transferSlot.Wait(0))
        {
            await Wire.Write(stream, new Reply(false, folder is null
                ? "File sharing is disabled on this host." : "Another file transfer is in progress."), setup);
            return;
        }
        string? temporary = null;
        try
        {
            if (request.Op == FileTransfer.Receive)
            {
                FileStream source;
                try { source = FileTransfer.OpenDownload(folder, request.Text); }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
                {
                    await Wire.Write(stream, new Reply(false, "Could not open that shared file."), setup);
                    return;
                }
                await using (source)
                {
                    long length = source.Length;
                    if (length > FileTransfer.MaximumLength)
                    {
                        await Wire.Write(stream, new Reply(false, "The file exceeds 2 GiB."), setup);
                        return;
                    }
                    await Wire.Write(stream, new Reply(true, Data: new { length }), setup);
                    await FileTransfer.CopyExactly(source, stream, length, null, stop);
                }
                return;
            }
            string destination;
            FileStream output;
            try
            {
                destination = Path.Combine(folder, FileTransfer.ValidateName(request.Text));
                FileTransfer.ValidateLength(request.Length);
                if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("A file with that name already exists.");
                temporary = FileTransfer.TemporaryPath(folder);
                output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                await Wire.Write(stream, new Reply(false, ex is ArgumentException ? ex.Message :
                    "Could not create that file. Check that its name is available and the transfer folder is writable."), setup);
                return;
            }
            await using (output)
            {
                await Wire.Write(stream, new Reply(true, Data: new { ready = true }), setup);
                await FileTransfer.CopyExactly(stream, output, request.Length, null, stop);
            }
            using var receipt = CancellationTokenSource.CreateLinkedTokenSource(stop);
            receipt.CancelAfter(TimeSpan.FromSeconds(15));
            try { File.Move(temporary, destination); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Wire.Write(stream, new Reply(false, "Could not save the uploaded file."), receipt.Token);
                return;
            }
            temporary = null;
            await Wire.Write(stream, new Reply(true, Data: new { length = request.Length }), receipt.Token);
        }
        finally
        {
            try { if (temporary is not null) File.Delete(temporary); }
            finally { transferSlot.Release(); }
        }
    }
    private static bool IsDesktopInput(string operation) =>
        operation is "move" or "click" or ModifiedClick.Operation or VisualTarget.Operation or "scroll" or "key" or "text" or DragGesture.Start or
            DragGesture.Move or DragGesture.End or DragGesture.Cancel or SecureAttention.Operation or FocusVideo.Toggle or
            FocusVideo.TypingFocus or SharedPictureZoom.Operation;

    private object Handle(Request r, ControlLease.Session inputSession, ControlAccount? account)
    {
        if (r.Text is null || r.Button is null) throw new ArgumentException("Text and button fields must not be null.");
        if (AgentProtocol.IsOperation(r.Op))
            lock (inputGate) { ExpireControl(); return HandleAgent(r, inputSession, account); }
        if (r.Op == LiveDesktopSnapshot.Operation) return QueueLiveDesktopSnapshot(r, inputSession);
        if (r.Op == ViewerRegistry.Register)
        {
            lock (inputGate)
            {
                if (!ViewerClientMetadata.ValidViewerPlatform(r.ViewerPlatform)) throw new ArgumentException("Invalid viewer platform.");
                ViewerRegistry.Identify(inputSession, r.Text, account, r.ClientKind, r.ClientVersion, r.InteractionPlatform);
                inputSession.ViewerPlatform = r.ViewerPlatform;
                inputSession.FollowDesktopControl = r.FollowDesktopControl;
                return new { presence = viewerRegistry.Snapshot(control.Owner) };
            }
        }
        if (r.Op == "status")
        {
            ViewerPresence presence;
            bool localInputPaused, nativeCompatible;
            object? localMouse;
            lock (inputGate)
            {
                ExpireControl();
                control.Heartbeat(inputSession);
                presence = viewerRegistry.Snapshot(control.Owner);
                localInputPaused = localInputBlock is not null;
                localMouse = localInputBlock?.MouseDiagnostics;
                nativeCompatible = viewerRegistry.SupportsNativeVideo;
            }
            var bounds = synthetic ? new Rectangle(0, 0, 1280, 720) : Desktop.Bounds;
            using var process = Process.GetCurrentProcess();
            return new { version = BrdHostAbout.RunningVersion, protocol = 1, synthetic, sessionId = process.SessionId,
                display = new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height },
                workingSetBytes = process.WorkingSet64, keepAwake = awake, mouseJiggle = jiggle, fileSharing = ActiveTransferFolder is not null,
                localInputPaused, localMouse, localInputAutoPause = lockLocalInput(),
                videoEncoders = encoders.Names, videoCapacity = Volatile.Read(ref videoCapacity), videoTiming = CurrentVideoTiming(),
                hardwareEncoder = Volatile.Read(ref hardwareEncoderStatus),
                hardwareEncoderMinimum = encoders.HardwareMinimum.IsEmpty ? null :
                    new { width = encoders.HardwareMinimum.Width, height = encoders.HardwareMinimum.Height },
                nativeVideoTrial = new { armed = CurrentNativeTrial() is not null, expiresUtc = CurrentNativeTrial()?.ExpiresUtc,
                    compatibleViewers = nativeCompatible, hardwareFailed = nativeTrialHardwareFailed },
                viewerCount = presence.Count, presence,
                serviceMode = consoleDesktop is not null, secureDesktop = consoleDesktop is not null &&
                    !string.Equals(activeDesktop, "Default", StringComparison.OrdinalIgnoreCase),
                capabilities = new[] { "screenshot", "screenshot-focused", VideoStream.Operation, VisualTarget.Operation, "move", "click", ModifiedClick.Operation, "scroll", "key", "text",
                    DragGesture.Start, DragGesture.Move, DragGesture.End, DragGesture.Cancel, FocusVideo.TypingFocus, SharedPictureZoom.Operation, ControlLease.Claim, ControlLease.Release,
                    ControlLease.Poll, ControlLease.RequestTransfer, ControlLease.Approve, ControlLease.Decline, "local-input-pause", "local-input-resume" } };
        }
        if (r.Op == ClipboardWire.Info)
        {
            ClipboardPermission(inputSession, desktopGeneration);
            // Windows may keep the previous revision until the browser renders copied text.
            return new { revision = NativeClipboard.RenderRevisionOnCurrentDesktop() };
        }
        if (r.Op == FileTransfer.List)
        {
            var folder = ActiveTransferFolder ?? throw new InvalidOperationException("File sharing is disabled on this host.");
            try { return FileTransfer.GetFiles(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new InvalidOperationException("Could not read the transfer folder.", ex); }
        }
        if (r.Op is "screenshot" or "screenshot-focused")
        {
            if (IsAgenticSession(inputSession) && IsSecureDesktopActive())
                throw new InvalidOperationException("Automated agent sessions cannot capture Windows sign-in or UAC screens.");
            if (!synthetic) Desktop.CheckInteractive();
            lock (inputGate) viewerRegistry.RecordObservation(inputSession, "screenshot");
            return Desktop.Capture(r.Quality, r.Width, synthetic, focusedWindow: r.Op == "screenshot-focused");
        }
        if (r.Op == FocusedWindowBounds.Operation)
        {
            if (synthetic) throw new InvalidOperationException("A synthetic host has no focused window.");
            Desktop.CheckInteractive();
            NativeClipboard.RequireNormalDesktop();
            var (_, bounds) = ClipboardCapture.FocusedWindow();
            return new FocusedWindowBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }
        bool dragCommand = r.Op is DragGesture.Start or DragGesture.Move or DragGesture.End or DragGesture.Cancel;
        if (!IsDesktopInput(r.Op) && r.Op is not (ControlLease.Claim or ControlLease.Release or ControlLease.Poll
            or ControlLease.RequestTransfer or ControlLease.Approve or ControlLease.Decline or BrdHostAbout.UpdateOperation
            or AudioCapture.RestartOperation or "local-input-pause" or "local-input-resume"))
            throw new ArgumentException("Unknown operation.");
        if (synthetic && !(typingSharedFocusTest && r.Op == FocusVideo.TypingFocus) &&
            !(DesktopTestSource is not null && r.Op is (ControlLease.Poll or ControlLease.Claim or ControlLease.Release or "local-input-pause" or "local-input-resume")))
            throw new InvalidOperationException("Input disabled on synthetic test host.");
        lock (inputGate)
        {
            ExpireControl();
            control.Touch(inputSession);
            if (r.Op is "local-input-pause" or "local-input-resume")
            {
                if (control.Owner != inputSession) throw new InvalidOperationException("Take control before changing this lease's local input pause.");
                if (r.Op == "local-input-resume") RestoreLocalInput();
                else {
                    if (!allowLocalInputPause()) throw new InvalidOperationException("Local input pausing is disabled by the Host user.");
                    localInputBlock ??= startLocalInputBlock?.Invoke();
                    if (localInputBlock is null) throw new InvalidOperationException("Local input could not be paused; local input remains available.");
                }
                return new { localInputPaused = localInputBlock is not null };
            }
            if (r.Op == ControlLease.Poll) return control.State(inputSession) with
            { Presence = viewerRegistry.Snapshot(control.Owner), Cursor = !synthetic && control.Owner == inputSession ? RemoteCursor.Capture() : null,
                TextFocus = r.TextFocus ? ReadTextFocus(inputSession) : null };
            if (r.Op is ControlLease.Approve or ControlLease.Decline)
            {
                var previous = control.Owner;
                control.Decide(inputSession, r.Text, r.Op == ControlLease.Approve, () => ReleaseHandoffInputs(inputSession));
                PauseLocalInput(previous);
                return control.State(inputSession) with { Presence = viewerRegistry.Snapshot(control.Owner) };
            }
            if (r.Op == ControlLease.RequestTransfer)
            {
                if (IsAgenticSession(inputSession) && IsSecureDesktopActive())
                    throw new InvalidOperationException("Automated agent sessions cannot acquire control on Windows sign-in or UAC screens.");
                var previous = control.Owner;
                if (previous is null) CheckControlAvailable(inputSession);
                control.Ask(inputSession, account, ReleaseHandoffInputs);
                PauseLocalInput(previous);
                return control.State(inputSession) with { Presence = viewerRegistry.Snapshot(control.Owner) };
            }
            if (r.Op == ControlLease.Release)
            {
                ReleaseControl(inputSession);
                return new { applied = true, operation = r.Op };
            }
            if (r.Op == ControlLease.Claim)
            {
                if (IsAgenticSession(inputSession) && IsSecureDesktopActive())
                    throw new InvalidOperationException("Automated agent sessions cannot acquire control on Windows sign-in or UAC screens.");
                CheckControlAvailable(inputSession);
                var previous = control.Owner;
                control.Take(inputSession, account);
                PauseLocalInput(previous);
                return new { applied = true, operation = r.Op };
            }
            if (r.Op == FocusVideo.TypingFocus)
            {
                if (r.Text == "on" && control.Owner != inputSession)
                    throw new InvalidOperationException("Take control before focusing the shared typing region.");
                Rectangle bounds = default;
                if (r.Text == "on")
                {
                    if (!synthetic) { Desktop.CheckInteractive(); NativeClipboard.RequireNormalDesktop(); }
                    bounds = DisplayLayout.AllBounds(synthetic ? DisplayLayout.TestPattern : DisplayLayout.Read());
                }
                return ApplyTypingFocus(r, inputSession, bounds);
            }
            if ((inputSession.Agent is not null || consoleDesktop is not null || control.Owner is not null ||
                inputSession.RequiresNewControl || Volatile.Read(ref viewers) > 0) && control.Owner != inputSession)
                throw new InvalidOperationException("This connection does not have control.");
            if (r.Op == BrdHostAbout.UpdateOperation)
            {
                if (control.Owner != inputSession) throw new InvalidOperationException("Take control before updating this host.");
                if (!BrdUpdate.Enabled || requestUpdate is null) throw new InvalidOperationException("This host does not support signed updates from the viewer.");
                requestUpdate();
                return new { queued = true };
            }
            if (r.Op == AudioCapture.RestartOperation)
            {
                if (control.Owner != inputSession) throw new InvalidOperationException("Take control before restarting shared audio.");
                NativeClipboard.RequireNormalDesktop();
                lock (audioGate)
                    return (sharedAudio ?? throw new InvalidOperationException("There is no active shared audio capture to restart.")).Restart();
            }
            if (r.Op == SecureAttention.Operation)
            {
                if (IsAgenticSession(inputSession))
                    throw new InvalidOperationException("Automated agent sessions cannot invoke Secure Attention (Ctrl+Alt+Del).");
                if (secureAttention is null || !SecureAttention.PolicyAllowsService)
                    throw new InvalidOperationException("The Windows host service and a policy that allows software secure attention are required.");
                ReleaseDrag(inputSession);
                RestoreLocalInput();
                secureAttention();
                control.InputApplied(inputSession);
                return new { queued = true, operation = r.Op };
            }
            if (r.Op == FocusVideo.Toggle)
            {
                if (control.Owner != inputSession) throw new InvalidOperationException("This connection does not have control.");
                if (r.Text is not ("on" or "off")) throw new ArgumentException("FWZ expects on or off.");
                pictureZoom.Clear();
                focus.Enabled = r.Text == "on";
                control.InputApplied(inputSession);
                return new { applied = true };
            }
            if (r.Op == SharedPictureZoom.Operation) return ApplyPictureZoom(r, inputSession);
            RemoteMonitor[]? zoomMonitors = null;
            if (r.Op is ("move" or "click" or ModifiedClick.Operation or VisualTarget.Operation or DragGesture.Start or DragGesture.Move or DragGesture.End) &&
                (pictureZoom.Region is not null || r.PictureZoomRevision != 0))
            {
                zoomMonitors = DisplayLayout.Read();
                pictureZoom.Validate(zoomMonitors);
                if (r.PictureZoomRevision != pictureZoom.Revision)
                {
                    if (r.Op == "move") return new { applied = false };
                    if (dragCommand) ReleaseDrag(inputSession);
                    throw new InvalidOperationException("The shared picture moved. Wait for the updated picture.");
                }
                if (pictureZoom.Region is { } area && r.Op != "move" && !area.Contains(r.X, r.Y))
                {
                    if (dragCommand) ReleaseDrag(inputSession);
                    throw new InvalidOperationException("The pointer is outside the shared picture.");
                }
            }
            if (IsAgenticSession(inputSession) && IsSecureDesktopActive())
                throw new InvalidOperationException("Automated agent sessions cannot inject input on Windows sign-in or UAC screens.");
            using var route = Desktop.RouteInput(localInputBlock);
            Desktop.RetryInputReleases();
            if (dragCommand) HandleDrag(r, inputSession);
            else
            {
                if (dragOwner is not null) throw new InvalidOperationException("Another gesture is holding the mouse button.");
                Desktop.CheckInteractive();
                switch (r.Op)
                {
                    case "move":
                        if (zoomMonitors is not null && pictureZoom.Region is not null) MoveZoomPointer(r, zoomMonitors);
                        else Desktop.Move(r.X, r.Y);
                        break;
                    case "click": Desktop.Click(r.X, r.Y, r.Button); break;
                    case ModifiedClick.Operation: Desktop.Click(r.X, r.Y, r.Button, r.Modifiers ?? throw new ArgumentException("Click modifiers are required.")); break;
                    case VisualTarget.Operation: Desktop.ClickVisual(r.X, r.Y, r.Target ?? throw new ArgumentException("Visual target required.")); break;
                    case "scroll": Desktop.Scroll(r.Delta); break;
                    case "key": Desktop.Chord(r.Text); break;
                    case "text": Desktop.Type(r.Text); break;
                }
                control.InputApplied(inputSession);
            }
        }
        return new { applied = true, operation = r.Op, cursor = RemoteCursor.Capture() };
    }

    private void ReleaseHandoffInputs(ControlLease.Session owner)
    {
        focus.ClearTyping(owner);
        pictureZoom.Clear();
        ReleaseDrag(owner);
        using var route = Desktop.RouteInput(localInputBlock);
        Desktop.RetryInputReleases();
    }

    private object HandleHostRestart(ControlLease.Session inputSession, ControlAccount? account)
    {
        if (synthetic) throw new InvalidOperationException("Input disabled on synthetic test host.");
        if (requestRestart is null)
            throw new InvalidOperationException("This host is not running as a Windows service and cannot be restarted remotely.");
        bool authorized = control.Owner == inputSession;
        if (!authorized && account is not null && inputSession.ClientKind is not ("codex" or "cli"))
        {
            if (control.Owner is null || control.Owner.Account == account) authorized = true;
            else throw new InvalidOperationException("Another viewer has control. Take control before restarting this host.");
        }
        if (!authorized)
            throw new InvalidOperationException("Take control before restarting this host.");
        requestRestart();
        return new { queued = true };
    }

    private void CheckControlAvailable(ControlLease.Session session)
    {
        if (IsAgenticSession(session) && IsSecureDesktopActive())
            throw new InvalidOperationException("Automated agent sessions cannot acquire control on Windows sign-in or UAC screens.");
        if (awaitingLocalDesktop)
        {
            bool normalDesktop = DesktopTestSource is null ? ConsoleDesktop.IsNormalInputDesktop() :
                string.Equals(activeDesktop, "Default", StringComparison.OrdinalIgnoreCase);
            if (!normalDesktop)
                throw new InvalidOperationException("The host user took back control. Wait for the Windows desktop before requesting it again.");
            awaitingLocalDesktop = false;
        }
        if ((control.Owner is not null && control.Owner != session) || (dragOwner is not null && dragOwner != session))
            throw new InvalidOperationException("Another viewer has control.");
        using var route = Desktop.RouteInput(localInputBlock);
        Desktop.RetryInputReleases();
    }

    private void HandleDrag(Request request, ControlLease.Session session)
    {
        ExpireDrag();
        if (request.Op == DragGesture.Start)
        {
            if (dragOwner is not null) throw new InvalidOperationException("A drag is already active.");
            Desktop.CheckInteractive();
            dragStart = dragPosition = new Point(request.X, request.Y);
            Desktop.CheckPoint(dragStart);
            dragActivity = Stopwatch.GetTimestamp();
            dragOwner = session;
            return;
        }
        if (!ReferenceEquals(dragOwner, session)) throw new InvalidOperationException("This connection has no active drag.");
        if (request.Op == DragGesture.Move)
        {
            try { AdvanceDrag(new Point(request.X, request.Y)); }
            catch { ReleaseDrag(session); throw; }
            dragActivity = Stopwatch.GetTimestamp();
            return;
        }
        try
        {
            if (request.Op == DragGesture.End)
                AdvanceDrag(new Point(request.X, request.Y));
        }
        finally { ReleaseDrag(session); }
    }

    private void AdvanceDrag(Point point)
    {
        Desktop.CheckInteractive();
        Desktop.CheckPoint(point);
        if (point == dragPosition) return;
        if (!dragPressed)
        {
            // A start packet without movement is only an armed drag. It cannot
            // produce a click or a held button if the connection drops.
            Desktop.BeginDrag(dragStart.X, dragStart.Y);
            dragPressed = true;
        }
        Desktop.Move(point.X, point.Y);
        dragPosition = point;
        if (dragOwner is { } owner) control.InputApplied(owner);
    }

    private void ReleaseDrag(ControlLease.Session session)
    {
        lock (inputGate)
        {
            if (!ReferenceEquals(dragOwner, session)) return;
            dragOwner = null;
            if (!dragPressed) return;
            dragPressed = false;
            using var route = Desktop.RouteInput(localInputBlock);
            Desktop.ReleaseDrag();
        }
    }

    private async Task WatchInput(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { OnDesktop(CheckReleases); }
                catch (InvalidOperationException) { /* Windows can block input until the desktop is active again. */ }
            }

            bool CheckReleases()
            {
                lock (inputGate)
                {
                    ExpireControl();
                    ExpireDrag();
                    using var route = Desktop.RouteInput(localInputBlock);
                    Desktop.RetryInputReleases();
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            lock (inputGate)
            {
                startLocalInputBlock = null;
                RestoreLocalInput();
            }
        }
    }

    private void ExpireDrag()
    {
        if (dragOwner is { } owner && Stopwatch.GetElapsedTime(dragActivity) >= DragGesture.Lease)
            ReleaseDrag(owner);
    }

    private void ExpireControl()
    {
        if (localInputBlock is { Interrupted: true }) RevokeLocalInputBlock();
        if (control.Expire() is not { } owner) return;
        focus.Enabled = false;
        pictureZoom.Clear();
        try { ReleaseDrag(owner); }
        finally { RestoreLocalInput(); }
    }

    private void PauseLocalInput(ControlLease.Session? previous)
    {
        if (control.Owner is null || control.Owner == previous) return;
        if (lockLocalInput()) localInputBlock ??= startLocalInputBlock?.Invoke();
        else RestoreLocalInput();
    }

    private void RestoreLocalInput()
    {
        var block = localInputBlock;
        localInputBlock = null;
        block?.Dispose();
    }

    private void RevokeLocalInputBlock()
    {
        RestoreLocalInput();
        awaitingLocalDesktop = true;
        if (control.Owner is not { } owner) return;
        control.Drop(owner);
        owner.RequiresNewControl = true;
        owner.Notice = "Control returned to the host. Request control again when the Windows desktop is available.";
        focus.Enabled = false;
        pictureZoom.Clear();
        try { ReleaseDrag(owner); }
        catch (InvalidOperationException) { /* The release stays queued until Windows accepts it. */ }
    }

    private void ReleaseControl(ControlLease.Session session)
    {
        if (consoleDesktop is { } desktop) desktop.Invoke(Release);
        else Release();

        bool Release()
        {
            lock (inputGate)
            {
                bool owned = control.Owner == session;
                if (owned) { focus.Enabled = false; pictureZoom.Clear(); }
                control.Drop(session);
                try { ReleaseDrag(session); }
                finally { if (owned) RestoreLocalInput(); }
                return true;
            }
        }
    }
}
