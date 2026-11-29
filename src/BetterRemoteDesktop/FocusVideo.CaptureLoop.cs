using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private sealed partial class SharedFocusStream
    {
        internal FocusPacket? Next(long cursor, bool prime = false)
        {
            // One shared retry budget avoids native desktop probes every 5ms per subscriber.
            if (desktopInterruptedAt != 0 && Stopwatch.GetElapsedTime(desktopInterruptedAt).TotalMilliseconds < 100)
                return FrozenDesktopFrame(cursor);
            desktopInterruptedAt = 0;
            // Rebuild capture even when dimensions did not change. Old desktop reference
            // frames must never be used after the boundary; subscribers keep their sockets.
            long currentDesktop = host.OnDesktop(() => host.desktopGeneration);
            if (currentDesktop != desktop)
            {
                desktop = currentDesktop;
                EndRegions();
                regionChanges.Clear();
                history.Clear();
                capture?.Dispose(); capture = null;
                restart = true;
                captureDue = 0;
            }
            bool behind = history.Count != 0 && cursor < history.Peek().Format.FrameId - 1;
            if (behind)
            {
                var fresh = history.LastOrDefault(p => p.RandomAccess && p.Format.Epoch == format.Epoch);
                if (fresh is not null) return fresh;
                if (catchupUnsupported)
                    throw new HostConnectionDiagnostics.SharedStreamBehind(new(rate.Fps,
                        format.Width, format.Height, history.Count, history.Peek().Format.FrameId - cursor - 1));
                catchupRequested = true;
            }
            else foreach (var packet in history)
                if (packet.Format.FrameId > cursor) return packet;
            if (Stopwatch.GetTimestamp() < encoderRetryAt) return EncoderRecoveryFrame(cursor);
            UpdateScreenshotPriority();
            if (Stopwatch.GetTimestamp() < encoderRetryAt) return EncoderRecoveryFrame(cursor);
            int fps = key.Motion && key.BitrateFloor == 0 ? key.FrameRate : rate.Fps;
            if (!host.synthetic && key.NativeSize && smoothedWorkMs > 0)
            {
                if (key.FrameRate >= 60)
                {
                    if (smoothedWorkMs > 15.0) smoothPaceReduced = true;
                    else if (smoothedWorkMs < 12.5) smoothPaceReduced = false;
                    if (smoothPaceReduced) fps = Math.Min(fps, 45);
                }
                else if (key.FrameRate == 30)
                {
                    // DWM-paced GDI capture on a 30 Hz monitor-off output blocks for ~27-30 ms waiting on
                    // DWM's 30 Hz tick; stepping down to 24 FPS causes a 24-vs-30 Hz beat stutter without
                    // reducing GPU/CPU load, so give hardware-encoded GDI headroom to stay locked at 30 FPS.
                    bool gdiHardware = encoder?.Backend.Hardware == true && capture?.LastTiming.Backend == "GDI";
                    double reduceAt = gdiHardware ? 36.0 : 29.0;
                    double recoverAt = gdiHardware ? 32.0 : 24.0;
                    if (smoothedWorkMs > reduceAt) smoothPaceReduced = true;
                    else if (smoothedWorkMs < recoverAt) smoothPaceReduced = false;
                    if (smoothPaceReduced) fps = Math.Min(fps, 24);
                }
            }
            if (regionActive) fps = Math.Min(fps, 15);
            if (screenshotPriority) fps = Math.Min(fps, ScreenshotVideoPriority.VideoFps);
            long now = Stopwatch.GetTimestamp();
            long interval = Stopwatch.Frequency / fps;
            if (captureCadence != fps) { captureCadence = fps; captureDue = 0; }
            long inputAt = Volatile.Read(ref host.lastInteractiveInput);
            if (inputAt > lastInputCaptureWake && captureDue > now)
            {
                // Interactive input arrived: pull the next frame forward (bounded to <= 60 Hz)
                // so clicks, drags, and typing appear immediately instead of waiting a full frame interval.
                long earliest = lastFrame == 0 ? now : lastFrame + Stopwatch.Frequency / 60;
                if (earliest < captureDue) captureDue = earliest;
                lastInputCaptureWake = inputAt;
            }
            if (now < captureDue) return null;
            bool hadNoFrame = consecutiveNoFrame > 0;
            bool changed = Refresh();
            int bitrate = CurrentBitrate();
            bool boosting = !screenshotPriority && clarity.Active;
            bool forceKeyframe = catchupRequested && (lastCatchupKeyframe == 0 ||
                Stopwatch.GetElapsedTime(lastCatchupKeyframe) >= TimeSpan.FromMilliseconds(500));
            bool observationKeyframe = observationViewers > 0 &&
                Stopwatch.GetElapsedTime(lastObservationKeyframe) >= ObservationKeyframeInterval &&
                Stopwatch.GetElapsedTime(lastObservationRequest) >= ObservationKeyframeInterval;
            long captureStarted = Stopwatch.GetTimestamp();
            byte[]? pixels = null;
            long capturedAt = key.Timed ? AudioStream.ClockNow : 0;
            bool stillnessRefine = !host.synthetic && !screenshotPriority && stillnessRefinementsRemaining > 0 && now >= nextStillnessRefineAt;
            double idleHeartbeatMs = host.synthetic ? 750 : 1800;
            bool heartbeatFrame = changed || restart || forceKeyframe || joinKeyframePending || observationKeyframe || lastFrame == 0 ||
                boosting || stillnessRefine || Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds >= idleHeartbeatMs;
            if (encoder is { AcceptsGpuSurface: true } && capture?.GpuDevice != encoderD3D11Device)
                restart = true;
            // If DXGI/D3D11 recovered after a temporary open failure (e.g. desktop/mode switch),
            // promote back to zero-copy GPU encoding instead of staying stuck on CPU NV12 upload (~6.5 ms).
            if (!screenshotKeyframe && !zeroCopyFailed && !host.zeroCopyDisabled && !host.synthetic &&
                capture is { GpuDevice: not 0, GpuNv12Texture: not 0 } &&
                encoder is { AcceptsGpuSurface: false })
                restart = true;
            bool useZeroCopyGpu = !screenshotKeyframe && !zeroCopyFailed && !host.zeroCopyDisabled && !host.synthetic &&
                capture is { GpuDevice: not 0, GpuNv12Texture: not 0 } &&
                (restart || (encoder is { AcceptsGpuSurface: true } && encoderD3D11Device == capture.GpuDevice));
            long actionAt = Volatile.Read(ref host.lastInteractiveAction);
            if (!host.synthetic && capture is { DxgiHasFrame: true } &&
                actionAt > capture.LastDxgiFrameAt && actionAt > lastDxgiStallCheckAction &&
                Stopwatch.GetElapsedTime(actionAt, now).TotalMilliseconds >= 1200)
            {
                // Interactive click/key/scroll arrived >= 1.2s ago with zero DXGI presents since
                // (e.g. physical monitor powered off / DPMS standby mid-session). Mark DXGI dormant
                // so GrabGpuSurface/GrabSubmit immediately switch to live GDI capture (still using
                // GPU upload + zero-copy NVENC when available) while probing DXGI non-blockingly at 1 Hz.
                lastDxgiStallCheckAction = actionAt;
                capture.MarkDxgiDormant();
            }
            bool probeZeroCopyUpgrade = !useZeroCopyGpu && zeroCopyUpgradePending && now >= nextZeroCopyProbe &&
                !screenshotKeyframe && !zeroCopyFailed && !host.zeroCopyDisabled && !host.synthetic &&
                capture is { GpuDevice: not 0, GpuNv12Texture: not 0 };
            bool gpuReady = false;
            bool pendingGpuReadback = false;
            try
            {
                if (probeZeroCopyUpgrade)
                {
                    gpuReady = host.OnDesktop(() => capture!.GrabGpuSurface(frameId + 1, false), key.Desktop);
                    if (gpuReady)
                    {
                        zeroCopyUpgradePending = false;
                        nextZeroCopyProbe = 0;
                        useZeroCopyGpu = true;
                        restart = true;
                    }
                    else
                    {
                        nextZeroCopyProbe = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    }
                }
                if (useZeroCopyGpu && !gpuReady)
                {
                    gpuReady = host.OnDesktop(() => capture!.GrabGpuSurface(frameId + 1, heartbeatFrame, allowGdiFallback: true), key.Desktop);
                    // Only fall back to the CPU staging path if the GPU device was lost or GPU upload failed
                    // before populating any GPU surface. Dormant DXGI (monitor off) now stays on zero-copy
                    // GPU encoding via GDI -> UpdateSubresource -> VideoProcessor -> NVENC (~1 ms encode).
                    if (!gpuReady && (capture is { GpuDevice: 0 } || !capture!.HasGpuPrevious))
                    {
                        if (capture is { GpuDevice: not 0 } && !capture.HasGpuPrevious)
                        {
                            zeroCopyUpgradePending = true;
                            nextZeroCopyProbe = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                        }
                        useZeroCopyGpu = false;
                        restart = true;
                        pixels = host.OnDesktop(() => capture!.GrabSubmit(frameId + 1, heartbeatFrame, false, out pendingGpuReadback), key.Desktop);
                        if (pendingGpuReadback)
                            pixels = capture!.FinishGpuReadback(heartbeatFrame, false);
                    }
                    else if (gpuReady)
                    {
                        zeroCopyUpgradePending = false;
                        nextZeroCopyProbe = 0;
                    }
                }
                else if (!useZeroCopyGpu)
                {
                    pixels = host.OnDesktop(() => screenshotKeyframe ? capture!.GrabScreenshot(frameId + 1) :
                        capture!.GrabSubmit(frameId + 1, heartbeatFrame, false, out pendingGpuReadback), key.Desktop);
                    // Complete D3D11 staging Map + NV12 copy outside Host.OnDesktop so GPU readback
                    // stalls never block interactive mouse/keyboard input on the desktop thread.
                    if (pendingGpuReadback)
                        pixels = capture!.FinishGpuReadback(heartbeatFrame, false);
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ExternalException ||
                ex is InvalidOperationException { Message: "Interactive input desktop is unavailable or locked." })
            {
                // A GDI/DXGI failure during the switch may precede the next attachment.
                // Only a confirmed desktop change/unavailability is retried; other capture errors stay visible.
                host.OnDesktop(() => true, key.Desktop);
                if (ex is InvalidOperationException) throw new DesktopUnavailableException(ex);
                throw;
            }
            // A desktop can change during native capture, after the pre-capture fence.
            host.OnDesktop(() => true, key.Desktop);
            if (useZeroCopyGpu ? !gpuReady : pixels is null)
            {
                consecutiveNoFrame = Math.Min(consecutiveNoFrame + 1, 100);
                // Phase-lock onto DWM presents during motion (including 23.976/24/25p film cadence up to ~60 ms
                // between presents) without dropping into the 10 ms idle poll right before every film frame.
                long retryDelay = consecutiveNoFrame <= 22
                    ? Stopwatch.Frequency / (fps >= 45 ? 500 : 333)
                    : Stopwatch.Frequency / 100;
                captureDue = Stopwatch.GetTimestamp() + retryDelay;
                return null;
            }
            consecutiveNoFrame = 0;
            bool contentChanged = capture!.LastGrabChanged;
            if (contentChanged)
            {
                if (!host.synthetic && !screenshotPriority)
                {
                    stillnessRefinementsRemaining = 2;
                    nextStillnessRefineAt = now + Stopwatch.Frequency * 120 / 1000;
                }
            }
            else if (stillnessRefine)
            {
                stillnessRefinementsRemaining = Math.Max(0, stillnessRefinementsRemaining - 1);
                nextStillnessRefineAt = now + Stopwatch.Frequency * 120 / 1000;
            }
            // Compensate for polling jitter, phase-locking after a WaitTimeout or leaving missed frames behind after a stall.
            captureDue = !hadNoFrame && captureDue != 0 && now - captureDue < interval ? captureDue + interval : now + interval;
            double captureMs = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
            if (!useZeroCopyGpu && TryRegionPacket(pixels!, bitrate, capturedAt, captureMs, now) is { } regionPacket) return regionPacket;
            // Some transforms accept a force request without emitting an IDR. Reopen only
            // if the previous observation request still has no random-access picture.
            if (observationKeyframe && observationKeyframePending) restart = true;
            bool inBandJoin = joinKeyframePending && !restart && encoder is not null;
            if (inBandJoin && !encoder!.TryRequestKeyFrame())
            {
                inBandJoin = false;
                restart = true;
            }
            bool reopened = restart;
            byte[] data;
            (byte[] Data, bool RandomAccess) access;
            long encodeStarted;
            int targetEncoderBitrate = EncoderBitrateFor(bitrate, fps);
            string encoderPhase = restart ? "Open" : "Bitrate";
            try
            {
                if (restart)
                {
                    if (!TryOpenEncoderAndFallback(ref useZeroCopyGpu, ref pendingGpuReadback, ref pixels, targetEncoderBitrate, invokeTestHook: true))
                    {
                        captureDue = 0;
                        return null;
                    }
                    restart = false;
                }
                else if (encoderBitrate != targetEncoderBitrate)
                {
                    host.sharedEncoderFailureTest?.Invoke("Bitrate");
                    encoder!.SetBitrate(targetEncoderBitrate);
                    encoderBitrate = targetEncoderBitrate;
                }
                if (forceKeyframe || observationKeyframe)
                {
                    // Unsupported keyframe forcing must never tear down the healthy
                    // subscriber which happened to advance the shared encoder.
                    bool requested = reopened || inBandJoin || encoder!.TryRequestKeyFrame();
                    if (forceKeyframe)
                    {
                        if (!requested) catchupUnsupported = true;
                        lastCatchupKeyframe = Stopwatch.GetTimestamp();
                        catchupRequested = false;
                    }
                    if (observationKeyframe)
                    {
                        lastObservationRequest = Stopwatch.GetTimestamp();
                        observationKeyframePending = true;
                    }
                }
                encoderPhase = "Encode";
                host.sharedEncoderFailureTest?.Invoke("Encode");
                encodeStarted = Stopwatch.GetTimestamp();
                // Attach DXGI/GDI dirty rectangles on sparse P-frames so unchanged text stays untouched;
                // omit on keyframes and stillness crisp-up passes so any soft motion blocks refine cleanly.
                bool useDirtyRects = !reopened && !inBandJoin && !forceKeyframe && !observationKeyframe && !stillnessRefine && contentChanged;
                ReadOnlySpan<Rectangle> dirtyRects = useDirtyRects ? capture!.LastDirtyRects : default;
                data = (useZeroCopyGpu && encoder!.AcceptsGpuSurface
                    ? encoder.ConvertGpuTexture(capture!.GpuNv12Texture, ++encoderSequence, dirtyRects)
                    : encoder!.ConvertFrame(pixels!, ++encoderSequence, dirtyRects))
                    ?? throw new InvalidOperationException("The FWZ encoder buffered a frame.");
                access = randomAccess.Prepare(data, hevc: false);
                if (inBandJoin)
                {
                    if (access.RandomAccess)
                    {
                        joinKeyframePending = false;
                        format = format with { Epoch = ++epoch };
                    }
                    else
                    {
                        // Fallback if a driver accepted ForceKeyFrame but did not emit an IDR:
                        // immediately reopen and re-encode this frame inside codec recovery handling
                        // so a driver failure never leaves encoder == null with restart == false.
                        reopened = true;
                        restart = true;
                        encoderPhase = "Open";
                        if (!TryOpenEncoderAndFallback(ref useZeroCopyGpu, ref pendingGpuReadback, ref pixels, targetEncoderBitrate, invokeTestHook: false))
                        {
                            restart = false;
                            captureDue = 0;
                            return null;
                        }
                        restart = false;
                        encoderPhase = "Encode";
                        encodeStarted = Stopwatch.GetTimestamp();
                        data = (useZeroCopyGpu && encoder!.AcceptsGpuSurface
                            ? encoder.ConvertGpuTexture(capture!.GpuNv12Texture, ++encoderSequence)
                            : encoder!.ConvertFrame(pixels!, ++encoderSequence))
                            ?? throw new InvalidOperationException("The FWZ encoder buffered a frame.");
                        access = randomAccess.Prepare(data, hevc: false);
                    }
                }
            }
            catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex))
            {
                if (useZeroCopyGpu && encoderSequence <= 2)
                {
                    // If the hardware MFT rejected DXGI surface input on startup (including during prime),
                    // disable zero-copy for this host and immediately recover on the WC-safe staging path.
                    zeroCopyFailed = true;
                    host.zeroCopyDisabled = true;
                    restart = true;
                    encoder?.Dispose();
                    encoder = null;
                    encoderD3D11Device = 0;
                    capture?.ResetPrevious();
                    if (prime) return Next(cursor, prime: true);
                    return null;
                }
                RecoverHardwareEncoder(ex, encoderPhase);
                if (prime || (lastRandomAccessPacket is null && consecutiveEncoderFailures >= 3))
                    throw new InvalidOperationException("Hardware video encoding is unavailable. Software encoding is disabled.", ex);
                return EncoderRecoveryFrame(cursor);
            }
            // Hardware encoding does not remove desktop readback/conversion work.
            // Skip the initial MFT/DXGI warmup frames right after reopening so startup surface allocation
            // and the opening IDR keyframe do not falsely trip the 30 FPS work limiter.
            if (!host.synthetic && !reopened && encoderSequence > 8 && !key.Readability && !screenshotPriority)
                ObserveFrameWork(captureMs + Stopwatch.GetElapsedTime(encodeStarted).TotalMilliseconds, Stopwatch.GetTimestamp());
            RecordTiming(captureMs, encodeStarted, bitrate, key.FrameRate, fps, encoder!.Backend.Hardware);
            format = format with { FrameId = ++frameId, DesktopGeneration = desktop };
            var next = new FocusPacket(format, access.Data, bitrate, capturedAt, screenshotKeyframe, boosting, access.RandomAccess, desktop);
            if (next.RandomAccess)
            {
                if (encoder!.Backend.Hardware)
                {
                    consecutiveEncoderFailures = 0;
                    encoderRetryAt = 0;
                    var previous = Volatile.Read(ref host.hardwareEncoderStatus);
                    Volatile.Write(ref host.hardwareEncoderStatus, new(false, encoderFailures, previous?.FailurePhase,
                        previous?.HResult, previous?.LastFailure, encoder.Backend.Name));
                }
                lastRandomAccessPacket = next;
                lastObservationKeyframe = Stopwatch.GetTimestamp();
                observationKeyframePending = false;
            }
            frozenDesktopPacket = null;
            // The constructor's probe is replaced on Join. Reserve the budget
            // for the first delivered keyframe, then restore it for the very
            // next picture; there is no timed burst of follow-up frames.
            if (!prime) clarity.CompleteKeyframe();
            screenshotKeyframe = false;
            Remember(next);
            return behind && !next.RandomAccess ? null : next;
        }

        private FocusPacket? EncoderRecoveryFrame(long cursor) =>
            lastRandomAccessPacket?.Desktop == desktop ? FrozenDesktopFrame(cursor) : null;

        private void RecoverHardwareEncoder(Exception error, string phase)
        {
            encoderFailures++;
            consecutiveEncoderFailures = Math.Min(consecutiveEncoderFailures + 1, 4);
            encoderRetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (1 << (consecutiveEncoderFailures - 1)) / 4;
            Volatile.Write(ref host.hardwareEncoderStatus, new(true, encoderFailures, phase, error.HResult,
                DateTimeOffset.UtcNow, encoder?.Backend.Name));
            try { encoder?.Dispose(); }
            catch (Exception cleanup) when (VideoCodecSupport.IsCodecFailure(cleanup)) { }
            encoder = null;
            restart = true;
            catchupUnsupported = catchupRequested = false;
            timingSince = captureDue = 0;
            // Keep subscribers and their bounded history. The next successful
            // hardware instance starts a new epoch with an independently decodable picture.
        }

        private void UpdateEncoderBitrate(int bitrate)
        {
            if (encoder is null) return;
            try { host.sharedEncoderFailureTest?.Invoke("Bitrate"); encoder.SetBitrate(bitrate); encoderBitrate = bitrate; }
            catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex)) { RecoverHardwareEncoder(ex, "Bitrate"); }
        }

        internal void ObserveFrameWork(double workMs, long now)
        {
            smoothedWorkMs = smoothedWorkMs == 0 ? workMs : smoothedWorkMs * 0.85 + workMs * 0.15;
            if (key.FrameRate >= 60)
            {
                slowWorkFrames = 0;
                if (workLimitStreak > 0 && Stopwatch.GetElapsedTime(profileSince, now).TotalSeconds >= 15)
                    workLimitStreak = 0;
                if (highFpsDropStreak > 0 && Stopwatch.GetElapsedTime(profileSince, now).TotalSeconds >= 300)
                    highFpsDropStreak = 0;
                // Require sustained load (smoothedWorkMs > 18 ms) alongside slow frames so a brief 5-frame
                // keyframe/scene-cut burst on an 8 ms encoder does not ping-pong 60 -> 30 -> 60 FPS.
                highFpsSlowFrames = CountSlowFrames(highFpsSlowFrames, workMs > 24.0 && smoothedWorkMs > 18.0);
                if (highFpsSlowFrames == 10 || CurrentBitrate() < 3_000_000)
                {
                    int cooldownSeconds = highFpsDropStreak switch { 0 => 60, 1 => 180, _ => 300 };
                    highFpsDropStreak = Math.Min(highFpsDropStreak + 1, 2);
                    highFpsUnlocked = false;
                    highFpsReadyFrames = 0;
                    highFpsSlowFrames = 0;
                    highFpsCooldownUntil = now + cooldownSeconds * Stopwatch.Frequency;
                }
                slowDetailFrames = 0;
                slowCompatibilityFrames = 0;
                return;
            }
            if (key.FrameRate > 15)
            {
                if (slowWorkFrames == 0 && workLimitStreak > 0 &&
                    Stopwatch.GetElapsedTime(profileSince, now).TotalSeconds >= 15)
                    workLimitStreak = 0;
                bool slow30 = host.synthetic
                    ? workMs > 38.0
                    : fallbackLevel == 0 && Stopwatch.GetElapsedTime(profileSince, now).TotalSeconds >= 3.0 &&
                        (workMs > 55.0 || (workMs > 38.0 && smoothedWorkMs > 34.0));
                slowWorkFrames = CountSlowFrames(slowWorkFrames, slow30);
                if (slowWorkFrames == 10)
                {
                    int backoffSeconds = workLimitStreak switch { 0 => 8, 1 => 20, _ => 45 };
                    workLimitStreak = Math.Min(workLimitStreak + 1, 2);
                    workLimitUntil = now + backoffSeconds * Stopwatch.Frequency;
                    highFpsUnlocked = false;
                    highFpsReadyFrames = 0;
                }
                else if (!host.synthetic && key.NativeSize && encoder?.Backend.Hardware == true &&
                    !host.viewerRegistry.HasCloudViewer && !host.viewerRegistry.HasPhoneViewer &&
                    now >= highFpsCooldownUntil && now >= workLimitUntil && fallbackLevel == 0 &&
                    CurrentBitrate() >= 4_500_000)
                {
                    if (workMs <= 18.5)
                    {
                        if (++highFpsReadyFrames >= 30 && smoothedWorkMs <= 17.5)
                        {
                            highFpsUnlocked = true;
                            highFpsReadyFrames = 0;
                            highFpsSlowFrames = 0;
                        }
                    }
                    else highFpsReadyFrames = Math.Max(0, highFpsReadyFrames - 2);
                }
                else highFpsReadyFrames = 0;
            }
            else
            {
                // At 15 FPS the frame budget is 66.7 ms; never let 30 FPS thresholds re-extend workLimitUntil.
                slowWorkFrames = 0;
                highFpsUnlocked = false;
                highFpsReadyFrames = 0;
                highFpsSlowFrames = 0;
            }
            // When a monitor-off/headless host falls back to DWM-paced GDI capture (~67 ms) on a hardware
            // encoder, dropping from 1080p to 480p saves negligible capture time and only blurs text.
            double detailBudgetMs = encoder?.Backend.Hardware == true && capture?.LastTiming.Backend == "GDI"
                ? 100.0 : 1000.0 / 15;
            slowDetailFrames = CountSlowFrames(slowDetailFrames, key.FrameRate == 15 &&
                key.Width > HostVideoBenchmark.Profile480p.Width && workMs > detailBudgetMs);
            if (slowDetailFrames == 10) detailLimitUntil = now + 8 * Stopwatch.Frequency;
            if (key.FrameRate != 15 || key.Width > HostVideoBenchmark.Profile480p.Width || key.Height > HostVideoBenchmark.Profile480p.Height)
            {
                slowCompatibilityFrames = 0;
                return;
            }
            slowCompatibilityFrames = CountSlowFrames(slowCompatibilityFrames, workMs > 1000.0 / 15);
            if (slowCompatibilityFrames == 10) lowProfileLimitUntil = now + 30 * Stopwatch.Frequency;
        }

        private static int CountSlowFrames(int count, bool slow) => slow ? Math.Min(10, count + 2) : Math.Max(0, count - 1);

        private FocusPacket? TryRegionPacket(byte[] pixels, int bitrate, long timestamp, double captureMs, long now)
        {
            var capacity = Volatile.Read(ref host.videoCapacity);
            if (!host.synthetic || Viewers == 0 || Viewers != regionViewers || capacity is null || format.Focused || screenshotPriority ||
                !DesktopRegions.Fits(format.Width, format.Height) || encoder?.Backend.Hardware == true ||
                host.consoleDesktop is not null && host.activeDesktop != "Default")
            {
                regionChanges.Clear();
                regionSparseSince = 0;
                EndRegions();
                return null;
            }

            if (regionChanges.Dense(pixels, format.Width, format.Height))
            {
                regionSparseSince = now;
                EndRegions();
                return null;
            }
            if (!regionActive && Stopwatch.GetElapsedTime(regionSparseSince, now).TotalMilliseconds < 1500) return null;

            bool reset = !regionActive || restart || catchupRequested;
            long encodeStarted = Stopwatch.GetTimestamp();
            byte[] data = DesktopRegions.Encode(pixels, format.Width, format.Height, reset, regionChanges.Tiles);
            int maxBytes = reset ? Math.Clamp(bitrate / 8, 32 * 1024, 384 * 1024) : bitrate / (8 * 15);
            if (data.Length > maxBytes)
            {
                regionSparseSince = now;
                EndRegions();
                return null;
            }

            if (!regionActive)
            {
                history.Clear();
                encoder?.Dispose();
                encoder = null;
                regionActive = true;
                timingSince = 0;
            }
            if (reset)
            {
                format = format with { Epoch = ++epoch, Encoder = null };
                catchupRequested = catchupUnsupported = restart = false;
            }
            format = format with { FrameId = ++frameId, DesktopGeneration = desktop };
            var regionFormat = format with { RegionBatch = true, RegionReset = reset, FrameRate = 15, Encoder = DesktopRegions.Backend };
            var packet = new FocusPacket(regionFormat, data, bitrate, timestamp, RandomAccess: reset, Desktop: desktop);
            if (reset) lastRandomAccessPacket = packet;
            frozenDesktopPacket = null;
            RecordTiming(captureMs, encodeStarted, bitrate, 15, captureCadence, hardware: false);
            Remember(packet);
            return packet;
        }

        private void EndRegions()
        {
            if (!regionActive) return;
            regionActive = false;
            history.Clear();
            lastRandomAccessPacket = frozenDesktopPacket = null;
            restart = true;
            captureDue = timingSince = 0;
        }

        private void Remember(FocusPacket packet)
        {
            history.Enqueue(packet);
            int maxHistory = key.FrameRate >= 60 ? 24 : 12;
            while (history.Count > maxHistory) history.Dequeue();
            lastFrame = Stopwatch.GetTimestamp();
        }

        private void RecordTiming(double captureMs, long encodeStarted, int bitrate, int fps, int scheduledFps, bool hardware)
        {
            if (host.synthetic) return;
            long now = Stopwatch.GetTimestamp();
            if (timingSince == 0)
            {
                timingSince = now;
                timingFrames = 0;
                captureTotal = encodeTotal = 0;
            }
            timingFrames++;
            captureTotal += captureMs;
            encodeTotal += Stopwatch.GetElapsedTime(encodeStarted, now).TotalMilliseconds;
            double seconds = Stopwatch.GetElapsedTime(timingSince, now).TotalSeconds;
            if (seconds < 2) return;
            var result = new HostVideoTiming(format.Width, format.Height, fps, bitrate,
                Math.Round((timingFrames - 1) / seconds, 1), Math.Round(captureTotal / timingFrames, 2),
                Math.Round(encodeTotal / timingFrames, 2), hardware)
            {
                ScheduledFps = scheduledFps,
                LastCapture = capture?.LastTiming,
                CaptureDispatchMs = Math.Round(Math.Max(0, captureMs - (capture?.LastTiming.TotalMs ?? captureMs)), 2),
                FastCaptureOpenAttempts = capture?.FastOpenAttempts ?? 0,
                FastCaptureFailure = capture?.FastCaptureFailure,
                NativeResolution = key.NativeSize,
                NativeResolutionTrial = key.NativeSize && host.CurrentNativeTrial() is not null,
                FallbackLevel = fallbackLevel
            };
            if (result.Valid()) Volatile.Write(ref host.videoTiming, new(now, result));
            timingSince = 0;
        }

        internal void Observe(double receiptMs, long received, long sent, bool boosted = false)
        {
            UpdateScreenshotPriority();
            if (screenshotPriority || boosted) return;
            if (sent < profileSince) return;
            if (!measuredLatency)
            {
                // Learn normal delivery latency before treating excess delay as congestion.
                rate = CreateRate(receiptMs, rate.Bitrate);
                measuredLatency = true;
                return;
            }
            int beforeBitrate = rate.Bitrate;
            bool rateChanged = rate.Observe(receiptMs, received, sent);
            if (rate.LearnedBitrateCeiling is { } learned)
            {
                learnedVolatileBitrate = learnedVolatileBitrate is { } existing ? Math.Min(existing, learned) : learned;
                // Keep extending the steady 720p hold-off if the volatile link continues hitting congestion.
                if (rateChanged && rate.Bitrate < beforeBitrate && volatile720Until != 0)
                    volatile720Until = Math.Max(volatile720Until, received + 180 * Stopwatch.Frequency);
            }
            else if (learnedVolatileBitrate is not null && !rate.IsVolatile)
            {
                // Rate fully recovered its volatile ceiling after sustained clean delivery.
                learnedVolatileBitrate = null;
            }
            // Escape the 1080p @ 4-12 FPS slideshow trap: if sustained congestion pins cadence <= 12 FPS
            // for >= 3s while encoding above 720p, step smoothly down to locked 720p@30 in the midpoint bitrate band.
            if (!key.Readability && key.Width > HostVideoBenchmark.Profile720p.Width && rate.Fps <= 12)
            {
                if (lowCadenceSince == 0) lowCadenceSince = received;
                else if (Stopwatch.GetElapsedTime(lowCadenceSince, received).TotalSeconds >= 3.0)
                {
                    volatile720Until = Math.Max(volatile720Until, received + 180 * Stopwatch.Frequency);
                    int midpointCap = Math.Clamp(rate.LearnedBitrateCeiling ?? 2_200_000, 1_400_000, 3_000_000);
                    learnedVolatileBitrate = learnedVolatileBitrate is { } prev ? Math.Min(prev, midpointCap) : midpointCap;
                    lowCadenceSince = 0;
                }
            }
            else
            {
                lowCadenceSince = 0;
            }
            int bitrate = EncoderBitrateFor(CurrentBitrate(), captureCadence > 0 ? captureCadence : key.FrameRate);
            if (encoder is not null && bitrate != encoderBitrate)
                UpdateEncoderBitrate(bitrate);
        }

        private int CurrentBitrate() => screenshotPriority
            ? Math.Min(rate.Bitrate, ScreenshotVideoPriority.VideoBitrate)
            : Math.Max(key.BitrateFloor, clarity.Bitrate(rate.Bitrate));

        private int EncoderBitrateFor(int wireBitrate, int scheduledFps)
        {
            if (!key.NativeSize || key.FrameRate < 30 || scheduledFps < 24 || scheduledFps >= key.FrameRate)
                return wireBitrate;
            // Media Foundation stamps fixed 1/key.FrameRate durations, so compensate CBR per-frame budget
            // when gracefully pacing below key.FrameRate (e.g., 45 FPS on a 60 FPS encoder) to preserve quality.
            long scaled = Math.Min((long)wireBitrate * 3 / 2, (long)wireBitrate * key.FrameRate / scheduledFps);
            return (int)Math.Min(VideoRate.MaximumSoloBitrate, scaled);
        }

        private void UpdateScreenshotPriority()
        {
            bool active = host.screenshotVideoPriority.Active;
            if (active == screenshotPriority) return;
            screenshotPriority = active;
            profileSince = Stopwatch.GetTimestamp(); // Ignore receipts from the temporary profile after restoring it.
            if (active) clarity.Cancel();
            else { restart = true; captureDue = 0; } // Replace low-rate references with a fresh normal-quality picture.
            // Apply immediately, even when the desktop is static.
            if (encoder is not null)
                UpdateEncoderBitrate(CurrentBitrate());
        }

        private bool Refresh() => host.OnDesktop(() =>
        {
            lock (host.inputGate)
            {
                long now = Stopwatch.GetTimestamp();
                if (!host.synthetic)
                    highResTimer.Acquire();
                RemoteMonitor[] monitors;
                if (host.synthetic) monitors = DisplayLayout.TestPattern;
                else if (cachedMonitors is not null && capture is not null && !host.focus.Enabled && host.pictureZoom.Region is null &&
                    Stopwatch.GetElapsedTime(lastMonitorRefresh, now) < TimeSpan.FromMilliseconds(1000))
                    monitors = cachedMonitors;
                else
                {
                    monitors = DisplayLayout.Read();
                    cachedMonitors = monitors;
                    lastMonitorRefresh = now;
                }
                host.focus.ValidateTyping(DisplayLayout.AllBounds(monitors));
                host.pictureZoom.Validate(monitors);
                var zoom = host.pictureZoom.Region;
                long zoomRevision = host.pictureZoom.Revision;
                bool profileChanged = UpdateProfile(monitors);
                bool focused = host.focus.Enabled;
                bool enabled = focused || zoom is not null;
                // No foreground window is a desktop fallback, not a change to the toggle.
                string? monitor = enabled ? DisplayLayout.All : key.Monitor;
                // Freeze coordinates while a remote drag holds the mouse down.
                string? typingFocusId = host.focus.TypingFocusId;
                var region = focused && (!host.synthetic || typingFocusId is not null) ?
                    (typingFocusId is null && host.dragOwner is not null && format is { Focused: true }
                    ? format.SourceBounds : host.focus.Read(monitors)) : null;
                typingFocusId = host.focus.TypingFocusId;
                if (region is { } window)
                    region = typingFocusId is null ? FocusVideo.AlignCapture(window, DisplayLayout.AllBounds(monitors), key.Width, key.Height) :
                        FocusVideo.AlignTypingCapture(window, DisplayLayout.AllBounds(monitors), key.Width, key.Height);
                region = zoom ?? region;
                bool newFocus = clarity.Update(focused, host.focus.HasTarget, host.focus.TargetRevision, rate.Bitrate);
                if (screenshotPriority) clarity.Cancel();
                if (newFocus)
                {
                    restart = true;
                    screenshotKeyframe = focused && host.focus.HasTarget;
                }
                if (!focused) screenshotKeyframe = false;
                var bounds = region ?? new DisplayLayout(monitors, monitor).Bounds;
                bounds = HardwareVideoProfiles.PadCapture(bounds, region is null ? bounds : DisplayLayout.AllBounds(monitors),
                    host.encoders.HardwareMinimum);
                if (region is not null) region = bounds;
                bool sameCaptureGeometry = capture is not null && format is not null &&
                    format.Monitors!.SequenceEqual(monitors) &&
                    format.SourceBounds == bounds && format.Focused == enabled &&
                    captureMaxWidth == key.Width && captureMaxHeight == key.Height &&
                    captureMonitor == monitor && captureFast == !enabled &&
                    captureNative == (key.NativeSize && !enabled);
                if (sameCaptureGeometry)
                {
                    if (!profileChanged && format!.TypingFocusId == typingFocusId && format.PictureZoomRevision == zoomRevision)
                        return false;
                    // Keep the active zero-copy DXGI capture intact across FPS/bitrate-only profile changes.
                    format = format! with
                    {
                        TypingPreview = typingFocusId is not null,
                        TypingFocusId = typingFocusId,
                        PictureZoomRevision = zoomRevision,
                        FrameRate = key.FrameRate,
                        Timed = key.Timed,
                        ExtendedBandwidth = key.Extended || enabled,
                        Encoder = encoder?.Backend
                    };
                    return true;
                }
                if (capture is not null && !profileChanged && format is not null && format.Monitors!.SequenceEqual(monitors) &&
                    zoom is { } panned && format.PictureZoomRevision != 0 && capture.MoveRegion(panned))
                {
                    format = format with { OriginX = panned.X, OriginY = panned.Y, PictureZoomRevision = zoomRevision };
                    return true;
                }
                // Release the previous DXGI duplication handle before opening the replacement so Windows
                // does not reject DuplicateOutput on the same monitor with E_INVALIDARG (0x80070057).
                capture?.ReleaseFastCapture();
                var replacement = new VideoCapture(host.synthetic, key.Width, monitor, maxHeight: key.Height,
                    fastCapture: !enabled, region: region, encodedSize: key.NativeSize && !enabled ? bounds.Size : null,
                    minimumSize: host.encoders.HardwareMinimum);
                capture?.Dispose();
                capture = replacement;
                captureMaxWidth = key.Width;
                captureMaxHeight = key.Height;
                captureMonitor = monitor;
                captureFast = !enabled;
                captureNative = key.NativeSize && !enabled;
                zeroCopyUpgradePending = false;
                nextZeroCopyProbe = 0;
                lastDxgiStallCheckAction = 0;
                if (encoder is null || format!.SourceBounds != bounds || format.Width != capture.Format.Width || format.Height != capture.Format.Height)
                    restart = true;
                format = capture.Format with { FocusVideo = true, Focused = enabled, Epoch = epoch, FrameId = frameId,
                    Codec = "h264",
                    TypingPreview = typingFocusId is not null, TypingFocusId = typingFocusId, PictureZoomRevision = zoomRevision,
                    // FWZ's six-megabit burst exceeds the ordinary three-megabit
                    // packet ceiling. Advertise the existing extended envelope
                    // on every focused frame, including a viewer joining mid-burst.
                    FrameRate = key.FrameRate, Timed = key.Timed, ExtendedBandwidth = key.Extended || enabled, Encoder = encoder?.Backend };
                return true;
            }
        }, desktop);

        private bool TryOpenEncoderAndFallback(ref bool useZeroCopyGpu, ref bool pendingGpuReadback, ref byte[]? pixels,
            int targetEncoderBitrate, bool invokeTestHook)
        {
            encoder?.Dispose();
            encoder = null;
            encoderD3D11Device = 0;
            if (invokeTestHook) host.sharedEncoderFailureTest?.Invoke("Open");
            nint gpuDev = useZeroCopyGpu ? capture!.GpuDevice : 0;
            encoder = host.encoders.Open(format.Width, format.Height, encode: true, hevc: false, key.FrameRate, targetEncoderBitrate,
                allowSoftwareEncoding: host.synthetic && !host.encoders.HardwareNames.Contains("h264"),
                d3d11Device: gpuDev);
            encoderD3D11Device = encoder.AcceptsGpuSurface ? gpuDev : 0;
            if (useZeroCopyGpu && !encoder.AcceptsGpuSurface)
            {
                // Hardware MFT does not support D3D11 surface input; fall back cleanly to CPU staging.
                // Reset havePrevious first because GrabGpuSurface populated GPU memory, not capture.pixels.
                zeroCopyFailed = true;
                host.zeroCopyDisabled = true;
                useZeroCopyGpu = false;
                capture!.ResetPrevious();
                bool pending = false;
                pixels = host.OnDesktop(() => capture!.GrabSubmit(frameId + 1, true, false, out pending), key.Desktop);
                pendingGpuReadback = pending;
                if (pending)
                    pixels = capture!.FinishGpuReadback(true, false);
                if (pixels is null) return false;
            }
            if (key.NativeSize && !encoder.Backend.Hardware) host.nativeTrialHardwareFailed = true;
            encoderBitrate = targetEncoderBitrate;
            encoderSequence = 0;
            randomAccess.Reset();
            catchupUnsupported = false;
            joinKeyframePending = false;
            format = format with { Epoch = ++epoch, Codec = "h264", Encoder = encoder.Backend };
            return true;
        }

        public void Dispose()
        {
            var currentEncoder = encoder; encoder = null;
            var currentCapture = capture; capture = null;
            try
            {
                try { currentEncoder?.Dispose(); }
                catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex)) { }
            }
            finally
            {
                try { currentCapture?.Dispose(); }
                finally
                {
                    highResTimer.Dispose();
                }
            }
        }
    }
}
