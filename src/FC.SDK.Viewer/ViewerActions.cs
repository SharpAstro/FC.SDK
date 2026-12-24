using FC.SDK.Canon;
using FC.SDK.Raw;
using FC.SDK.Transport;
using Microsoft.Extensions.Logging;
using SharpAstro.Jpeg;

namespace FC.SDK.Viewer;

/// <summary>
/// Every camera operation the UI can trigger. All PTP traffic is funnelled through one gate so the
/// half-duplex protocol is never asked to do two things at once, and every step is logged — the log
/// file is the deliverable when a body misbehaves.
/// </summary>
public sealed partial class ViewerActions(
    ViewerState state, ILoggerFactory loggerFactory, TimeProvider? timeProvider = null) : IAsyncDisposable
{
    // One clock for the viewer: handed to every camera it connects, and used for its own waits,
    // deadlines, timings and file names. The system clock unless a test passes another.
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private static readonly TimeSpan LiveViewFrameInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Consecutive empty frames before live view stops itself. At ~100 ms a frame this is about
    /// 10 seconds — long enough for a body that is genuinely still waking up, short enough that a
    /// body which will never deliver does not sit there occupying the camera.
    /// </summary>
    private const int MaxLiveViewFailures = 100;

    /// <summary>
    /// Consecutive <see cref="EdsError.WaitTimeoutError"/> frames before giving up — far lower than
    /// <see cref="MaxLiveViewFailures"/> because the two failures mean different things. ObjectNotReady
    /// comes back instantly and is normal between frames; a timeout means the transport itself is
    /// wedged and already cost a full command deadline, so retrying it a hundred times would spin for
    /// tens of minutes rather than ten seconds.
    /// </summary>
    private const int MaxLiveViewTimeouts = 2;

    /// <summary>
    /// Whole-sweep budget for reading every mapped property. Each cache miss costs a request plus an
    /// event drain, and against a wedged transport each can cost a full command deadline — a 68-entry
    /// sweep then runs for minutes with the action gate held, which is what made Disconnect look dead.
    /// </summary>
    private static readonly TimeSpan PropertySweepBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Consecutive timeouts before abandoning the sweep. Once the transport stops answering, the
    /// remaining properties will not answer either; continuing just burns the budget.
    /// </summary>
    private const int MaxSweepTimeouts = 2;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// Cancels whatever operation currently holds <see cref="_gate"/>. Teardown uses it so a stuck
    /// command cannot make Disconnect look like a dead button: a property sweep against a wedged
    /// transport can run for minutes, and everything clicked meanwhile just queues behind it.
    /// </summary>
    private CancellationTokenSource? _running;
    private readonly ILogger _logger = loggerFactory.CreateLogger("Viewer");
    private Task? _liveViewLoop;
    private Task? _usbWatch;

    // Single-flight guard for DisconnectCoreAsync — see its doc comment.
    private readonly Lock _teardownLock = new();
    private Task? _teardown;

    /// <summary>Download an image to <see cref="ViewerState.OutputDirectory"/> as soon as it appears.</summary>
    public bool AutoDownload { get; set; } = true;

    /// <summary>
    /// Start live view on <c>TFT | PC</c> instead of the SDK's default. Off by default, as the SDK is:
    /// a DSLR then gets PC alone, its rear screen dark, which suits a body on a telescope. On, the
    /// body keeps its screen and, measured on a 6D and an R6, its own shutter button and wired
    /// remote, which do nothing on PC alone.
    /// </summary>
    public bool LiveViewKeepsCameraScreen { get; set; }

    /// <summary>
    /// Runs <paramref name="body"/> on the thread pool, serialized against every other camera
    /// operation. Failures are logged rather than thrown — a debug tool must survive a camera that
    /// disconnects mid-command.
    /// </summary>
    public void Enqueue(string name, Func<CancellationToken, Task> body)
    {
        _ = Task.Run(async () =>
        {
            // Count the wait, so the UI can say "accepted, waiting for the camera" rather than showing
            // nothing at all. PTP is half-duplex and every action shares one gate, so during a
            // multi-second operation a click legitimately queues; without this it looked dropped.
            Interlocked.Increment(ref state.QueuedOperations);
            state.Invalidate();
            try
            {
                await _gate.WaitAsync(_shutdown.Token);
            }
            finally
            {
                Interlocked.Decrement(ref state.QueuedOperations);
                state.Invalidate();
            }

            // Published so teardown can cancel this operation instead of queueing behind it.
            using var running = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            _running = running;

            state.BusyOperation = name;
            state.Invalidate();
            try
            {
                _logger.LogDebug("▶ {Operation}", name);
                await body(running.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("{Operation} cancelled", name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Operation} threw", name);
                state.StatusMessage = $"{name}: {ex.GetType().Name} — {ex.Message}";
            }
            finally
            {
                _running = null;
                state.BusyOperation = null;
                state.Invalidate();
                // DisposeAsync can dispose the gate while a cancelled operation is still unwinding
                // on the pool; its release must be a no-op then, not an unobserved crash.
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }
        });
    }

    /// <summary>
    /// Cancels the running operation so a teardown can proceed. Without this, Disconnect sat behind
    /// whatever was stuck — a property sweep across a wedged transport takes minutes — and read as a
    /// button that does nothing.
    /// </summary>
    private void CancelRunning(string reason)
    {
        if (_running is not { } running || running.IsCancellationRequested) return;

        _logger.LogInformation("Cancelling '{Operation}' — {Reason}", state.BusyOperation ?? "?", reason);
        try { running.Cancel(); } catch (ObjectDisposedException) { /* already finished */ }
    }

    // --- Discovery and connection ---

    /// <summary>
    /// Keeps the list of cameras on USB for as long as the viewer runs. A camera that is plugged in is added once it can be
    /// connected to. One that is unplugged is dropped, and a connection to it is closed: over WPD COM nothing else says that
    /// it is dead.
    /// </summary>
    public void WatchUsb()
    {
        if (!CanonCamera.CanWatchUsbCameras)
        {
            _logger.LogInformation("USB cameras are not watched on this system; a scan looks for them");
            return;
        }

        state.UpdateCameras(cameras => cameras.WatchingUsb());
        _usbWatch = Task.Run(async () =>
        {
            var factory = new CanonCameraFactory(loggerFactory.CreateLogger<CanonCamera>(), _time);
            try
            {
                await foreach (var change in factory.WatchUsbCamerasAsync(_shutdown.Token))
                    OnUsbChange(change);
            }
            catch (OperationCanceledException)
            {
                // The viewer is closing.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The watch for cameras on USB ended");
                state.StatusMessage = $"Cameras on USB are no longer noticed by themselves ({ex.Message}). Scan to look for them.";
                state.UpdateCameras(cameras => cameras with { OnUsb = null });
            }
        });
    }

    private void OnUsbChange(CanonUsbChange change)
    {
        var camera = change.Camera.WpdDeviceId is { } wpdDeviceId
            ? new DiscoveredCamera(TransportKind.Wpd, wpdDeviceId, change.Camera.Name)
            : ByLibUsb(new UsbDeviceInfo(CanonVendorId, change.Camera.ProductId, "Canon", change.Camera.Name,
                change.Camera.SerialNumber ?? "", change.Camera.InstanceId));
        _logger.LogInformation("USB camera {Change} at {At:HH:mm:ss.fff}: {Camera} ({Identifier})",
            change.Kind, change.At.ToLocalTime(), camera, camera.Identifier);

        if (change.Kind is not CanonUsbChangeKind.Left)
        {
            if (change.Kind is CanonUsbChangeKind.Arrived) state.StatusMessage = $"{camera.Label} was plugged in or switched on.";
            state.UpdateCameras(cameras => cameras.PluggedIn(camera));
            return;
        }

        state.UpdateCameras(cameras => cameras.Unplugged(camera));
        if (!camera.IsSameAs(state.ConnectedTo))
        {
            state.StatusMessage = $"{camera.Label} was unplugged or switched off.";
            state.Invalidate();
            return;
        }

        CancelRunning($"{camera.Label} left USB");
        Enqueue("Close the connection to the camera that left USB", async _ =>
        {
            // Asked again: a connection made while this waited its turn may be to another camera.
            if (!camera.IsSameAs(state.ConnectedTo)) return;
            await DisconnectCoreAsync();
            state.StatusMessage = $"{camera.Label} was unplugged or switched off: connection closed. Connect again when it is back.";
        });
    }

    private const ushort CanonVendorId = 0x04A9;

    private static DiscoveredCamera ByLibUsb(UsbDeviceInfo usb)
    {
        var serial = usb.SerialNumber is { Length: > 0 } number ? $" ({number})" : "";
        return new DiscoveredCamera(TransportKind.Usb, usb.DevicePath,
            $"{usb.Product}{serial} VID_{usb.VendorId:X4}&PID_{usb.ProductId:X4}", usb);
    }

    public void Scan() => Enqueue("Scan for cameras", async ct =>
    {
        // Beside the watch too, which lists a camera only once: here a person finds one that the watch has given up on.
        var onUsb = new List<DiscoveredCamera>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var (deviceId, friendlyName) in CanonCamera.EnumerateWpdCameras())
            {
                onUsb.Add(new DiscoveredCamera(TransportKind.Wpd, deviceId, friendlyName));
                _logger.LogInformation("WPD: {Name} ({DeviceId})", friendlyName, deviceId);
            }
        }

        // On Windows libusb lists only a body whose driver was replaced for it, which WPD does not. On Linux it lists the
        // cameras of the watch, under other names, so each would be there twice.
        if (OperatingSystem.IsWindows() || state.Cameras.OnUsb is null)
        {
            try
            {
                foreach (var usb in CanonCamera.EnumerateUsbCameras())
                {
                    var camera = ByLibUsb(usb);
                    onUsb.Add(camera);
                    _logger.LogInformation("USB: {Label}", camera.Label);
                }
            }
            catch (Exception ex)
            {
                // No WinUSB driver bound is the normal case on Windows: WPD covers it.
                _logger.LogDebug("USB enumeration unavailable: {Message}", ex.Message);
            }
        }

        // Now, not with the Wi-Fi ones: those take seconds, and a camera can be unplugged meanwhile.
        state.UpdateCameras(cameras => cameras with { Found = [.. onUsb, .. cameras.Found.Where(IsOnWifi)] });

        // A body on a home network has whatever address DHCP gave it: look for it over SSDP, then offer
        // the last host that worked. The camera's own AP always answers on 192.168.0.1.
        var wifiHosts = new List<(string Host, string Label)>();
        try
        {
            foreach (var (host, description) in await WifiDiscovery.FindCanonAsync(TimeSpan.FromSeconds(3), _logger, _time, ct))
                wifiHosts.Add((host, $"{host} ({description})"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("SSDP discovery failed: {Message}", ex.Message);
        }
        if (LastWifiHost() is { } lastHost)
            wifiHosts.Add((lastHost, $"{lastHost} (last connected)"));
        wifiHosts.Add(("192.168.0.1", "192.168.0.1 (camera AP)"));

        var onWifi = wifiHosts.DistinctBy(h => h.Host).Select(h => new DiscoveredCamera(TransportKind.WiFi, h.Host, h.Label)).ToArray();
        state.UpdateCameras(cameras => cameras with { Found = [.. cameras.Found.Where(camera => !IsOnWifi(camera)), .. onWifi] });

        var count = state.Cameras.All.Count();
        state.StatusMessage = $"Found {count} candidate connection(s).";
        _logger.LogInformation("Scan complete: {Count} candidates", count);

        static bool IsOnWifi(DiscoveredCamera camera) => camera.Transport is TransportKind.WiFi;
    });

    private static string LastWifiHostPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FC.SDK", "viewer-wifi-host.txt");

    private static string? LastWifiHost() =>
        File.Exists(LastWifiHostPath) && File.ReadAllText(LastWifiHostPath).Trim() is { Length: > 0 } host ? host : null;

    public void Connect() => Enqueue("Connect", async ct =>
    {
        if (state.SelectedCamera is not { } device)
        {
            state.StatusMessage = "There is no camera to connect to. Plug one in, or scan for one on Wi-Fi.";
            return;
        }

        // Connecting to the camera that was offered first is a choice too: one plugged in later must not take its place.
        state.PickedCamera = device;
        await DisconnectCoreAsync();

        var factory = new CanonCameraFactory(loggerFactory.CreateLogger<CanonCamera>(), _time);

        var camera = device switch
        {
            { Transport: TransportKind.Wpd } when OperatingSystem.IsWindows() => factory.ConnectWpd(device.Identifier),
            { Transport: TransportKind.Usb, Usb: { } usb } => factory.ConnectUsb(usb),
            { Transport: TransportKind.WiFi } => factory.ConnectWifi(device.Identifier, "FC.SDK Viewer", PairedClientGuid()),
            _ => throw new PlatformNotSupportedException($"{device.Transport} is not available on this OS"),
        };

        camera.ObjectAdded += OnObjectAdded;
        camera.PropertyChanged += OnPropertyChanged;
        camera.StateChanged += OnStateChanged;

        state.Camera = camera;
        state.ConnectedTo = device;

        // Said before the wait, which over Wi-Fi is often a long one: this button closes a session
        // that is open, and a Canon body then leaves the network for 10 to 20 s.
        state.StatusMessage = device.Transport is TransportKind.WiFi
            ? $"Connecting to {device.Label}. After a session a camera is off the network for 10 to 20 s."
            : $"Connecting to {device.Label}.";
        state.Invalidate();

        await camera.ConnectTransportAsync(ct);

        state.StatusMessage = $"Connected transport to {device.Label}. Open a session next.";
        _logger.LogInformation("Transport connected: {Device}", device);

        if (device.Transport is TransportKind.WiFi)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LastWifiHostPath)!);
            File.WriteAllText(LastWifiHostPath, device.Identifier);
        }
    });

    /// <summary>
    /// The PTP/IP identity this viewer pairs under, kept across runs: a Canon body refuses any client
    /// GUID other than the one it was paired with, so a fresh one per run means a re-pair per run.
    /// </summary>
    private Guid PairedClientGuid()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FC.SDK", "viewer-ptpip-client.guid");
        if (File.Exists(path) && Guid.TryParse(File.ReadAllText(path).Trim(), out var stored))
            return stored;

        var guid = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, guid.ToString());
        _logger.LogInformation("New PTP/IP client GUID {Guid} saved to {Path}; the camera will ask to pair once", guid, path);
        return guid;
    }

    public void Disconnect()
    {
        // Cancel first, then queue: the gate frees as soon as the running op observes cancellation,
        // so the teardown starts in about a round trip rather than after a stuck sweep finishes.
        CancelRunning("disconnect requested");
        Enqueue("Disconnect", async _ => await DisconnectCoreAsync());
    }

    /// <summary>
    /// Single-flight teardown. The Disconnect button runs inside the action gate, but Connect's
    /// pre-clean and window-close (<see cref="DisposeAsync"/>) run outside it, so two teardowns
    /// could race over the same camera — the loser's CloseSession then landed on a COM device the
    /// winner had already shut down, which is where the WPD 0x802A0002 ("Shutdown was already
    /// called") warnings at exit came from. A racer now awaits the teardown already in flight.
    /// </summary>
    private Task DisconnectCoreAsync()
    {
        lock (_teardownLock)
        {
            if (_teardown is not { IsCompleted: false })
            {
                _teardown = TearDownAsync();
            }
            return _teardown;
        }
    }

    private async Task TearDownAsync()
    {
        // Read before the loop is stopped, which clears it.
        var wasLive = state.LiveViewActive;
        await StopLiveViewLoopAsync();

        // Whatever the camera was doing, we are no longer in a position to hear about it finishing.
        EndExposure();

        if (state.Camera is not { } camera) return;

        camera.ObjectAdded -= OnObjectAdded;
        camera.PropertyChanged -= OnPropertyChanged;
        camera.StateChanged -= OnStateChanged;

        try
        {
            // Hand the display back before the session goes. Closing the window during live view
            // used to stop only the loop: a 6D was left on Evf_OutputDevice = PC, where its own
            // shutter button does nothing, and the next session then took that for its value at
            // rest. Bounded, because a teardown must finish even against a body that has stopped
            // answering.
            if (wasLive && state.SessionOpen)
            {
                using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
                var err = await camera.StopLiveViewAsync(bounded.Token);
                _logger.LogInformation("StopLiveView at teardown = {Error}", err);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            _logger.LogWarning("Could not stop live view at teardown: {Message}", ex.Message);
        }

        try
        {
            if (state.SessionOpen) await camera.CloseSessionAsync();
            await camera.StopEventPollingAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Error while closing session: {Message}", ex.Message);
        }
        finally
        {
            await camera.DisposeAsync();
            state.Camera = null;
            state.ConnectedTo = null;
            state.SessionOpen = false;
            state.RemoteMode = false;
            state.LiveViewActive = false;
            state.BatteryPercent = null;
            state.ShutterCount = null;
            state.Model = null;
            state.SerialNumber = null;
            state.Readings.Clear();
            state.RawProperties = [];
            state.CustomFunctions = [];
            state.CfnTrial = null;
            state.StatusMessage = "Disconnected.";
        }
    }

    // --- Session ---

    public void OpenSession(bool remoteMode) => Enqueue(remoteMode ? "Open session" : "Open session (no remote mode)", async ct =>
    {
        if (state.Camera is not { } camera) { state.StatusMessage = "Connect first."; return; }

        var err = remoteMode
            ? await camera.OpenSessionAsync(ct)
            : await camera.OpenSessionNoRemoteModeAsync(ct);

        _logger.LogInformation("OpenSession({RemoteMode}) = {Error}", remoteMode, err);
        if (err is not EdsError.OK)
        {
            state.StatusMessage = $"OpenSession failed: {err}";
            return;
        }

        state.SessionOpen = true;
        state.RemoteMode = remoteMode;
        state.Model = camera.Model;
        state.SerialNumber = camera.SerialNumber;
        // Measured, not the session-open figure: an R6 re-sends a stale one there (issue #57).
        state.BatteryPercent = (await camera.ReadBatteryLevelPercentAsync(ct)).Percent ?? camera.BatteryLevelPercent;
        state.SupportedOperations = camera.SupportedOperations;

        _logger.LogInformation("Model={Model} Serial={Serial} Battery={Battery}%",
            camera.Model, camera.SerialNumber, camera.BatteryLevelPercent);

        // Through the event stream, which only runs in remote mode.
        if (remoteMode)
        {
            var (shotsErr, shots) = await camera.GetShutterCountAsync(ct);
            state.ShutterCount = shots;
            _logger.LogInformation("Shutter count (0xD1AC) = {Count}", shots?.ToString("N0") ?? shotsErr.ToString());
        }
        LogOperationSupport(camera);

        if (remoteMode)
        {
            // The event pump is what keeps property reads answerable and writes accepted.
            camera.StartEventPolling(TimeSpan.FromMilliseconds(200));
            await ReadAllCoreAsync(camera, ct);
        }

        state.StatusMessage = $"Session open on {camera.Model ?? "camera"}.";
    });

    private void LogOperationSupport(CanonCamera camera)
    {
        var ops = camera.SupportedOperations;
        if (ops.Count == 0)
        {
            _logger.LogWarning("Camera reported no operation list — GetDeviceInfo may have failed");
            return;
        }

        // These four explain most "why doesn't X work" reports on their own.
        (ushort Code, string Name)[] interesting =
        [
            (0x1015, "GetDevicePropValue"),
            (0x9110, "SetDevicePropValueEx"),
            (0x9116, "GetEvent"),
            (0x9127, "RequestDevicePropValue"),
            (0x913D, "SetRequestOLCInfoGroup"),
            (0x911A, "PCHDDCapacity"),
            (0x9128, "RemoteReleaseOn"),
            (0x9125, "BulbStart"),
            (0x9153, "GetViewFinderData"),
        ];

        _logger.LogInformation("Camera advertises {Count} PTP operations", ops.Count);
        foreach (var (code, name) in interesting)
        {
            _logger.LogInformation("  0x{Code:X4} {Name}: {Supported}", code, name,
                ops.Contains(code) ? "yes" : "NO");
        }
    }

    public void CloseSession()
    {
        CancelRunning("close session requested");
        CloseSessionQueued();
    }

    private void CloseSessionQueued() => Enqueue("Close session", async ct =>
    {
        if (state.Camera is not { } camera) return;

        await StopLiveViewLoopAsync();
        EndExposure();
        await camera.StopEventPollingAsync();
        var err = await camera.CloseSessionAsync(ct);
        _logger.LogInformation("CloseSession = {Error}", err);
        state.SessionOpen = false;
        state.RemoteMode = false;
        state.CustomFunctions = [];
        state.CfnTrial = null;
        state.StatusMessage = $"Session closed ({err}).";
    });

    public void SetRemoteMode(bool enabled) => Enqueue(enabled ? "Enter remote mode" : "Exit remote mode", async ct =>
    {
        if (state.Camera is not { } camera) return;

        var err = enabled ? await camera.EnterRemoteModeAsync(ct) : await camera.ExitRemoteModeAsync(ct);
        _logger.LogInformation("SetRemoteMode({Enabled}) = {Error}", enabled, err);
        state.RemoteMode = enabled && err is EdsError.OK;
    });

    // --- Properties ---

    public void ReadAll() => Enqueue("Read all properties", async ct =>
    {
        if (state.Camera is not { } camera) return;
        await ReadAllCoreAsync(camera, ct);
    });

    private async Task ReadAllCoreAsync(CanonCamera camera, CancellationToken ct)
    {
        // Bounded as a whole, not just per property: see PropertySweepBudget.
        using var sweep = new CancellationTokenSource(PropertySweepBudget, _time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, sweep.Token);
        ct = budget.Token;

        // One drain up front means the per-property reads mostly hit the cache instead of each
        // paying for a request/drain round trip.
        var drained = await camera.DrainEventsAsync(ct);
        _logger.LogDebug("Drained {Count} pending events before property sweep", drained);

        int ok = 0, failed = 0, timeouts = 0;
        foreach (var control in CameraControls.All)
        {
            if (ct.IsCancellationRequested)
            {
                _logger.LogWarning("Property sweep stopped after {Budget}s ({Ok} read, {Failed} unavailable)",
                    PropertySweepBudget.TotalSeconds, ok, failed);
                break;
            }

            if (timeouts >= MaxSweepTimeouts)
            {
                _logger.LogError("Property sweep abandoned: the transport stopped answering after {Ok} properties", ok);
                state.StatusMessage = "Property sweep abandoned — the camera stopped answering.";
                break;
            }

            var (err, value) = await camera.GetPropertyAsync(control.PropertyId, ct);
            timeouts = err is EdsError.WaitTimeoutError ? timeouts + 1 : 0;
            var allowed = err is EdsError.OK ? await camera.GetAllowedValuesAsync(control.PropertyId, ct) : null;

            state.Readings[control.PropertyId] = new ControlReading(err, value, allowed);

            if (err is EdsError.OK)
            {
                ok++;
                _logger.LogInformation("{Label} ({Property}) = {Formatted} [raw 0x{Raw:X}]{Allowed}",
                    control.Label, control.PropertyId, control.Format(value), value,
                    allowed is null ? "" : $" of {allowed.Length} allowed");
            }
            else
            {
                failed++;
                _logger.LogWarning("{Label} ({Property}) read failed: {Error}", control.Label, control.PropertyId, err);
            }
        }

        await ApplyCustomFunctionFallbacksAsync(camera, ct);

        state.RawProperties = await camera.DumpPropertiesAsync(ct);
        state.BatteryPercent = (await camera.ReadBatteryLevelPercentAsync(ct)).Percent ?? camera.BatteryLevelPercent;
        state.StatusMessage = $"Read {ok} properties, {failed} unavailable; {state.RawProperties.Count} in the event cache.";
        _logger.LogInformation("Property sweep: {Ok} readable, {Failed} unavailable, {Cached} codes in cache",
            ok, failed, state.RawProperties.Count);
        state.Invalidate();
    }

    /// <summary>
    /// Several settings on older bodies are Custom Functions, not properties — the 450D answers
    /// DevicePropNotSupported to 0xD13A/0xD1BF (mirror lockup) and 0xD178 (high-ISO NR). The SDK's
    /// accessors fall back to the C.Fn block where the body's id is known, so when the plain sweep
    /// failed, re-ask through them and overwrite the readings.
    /// </summary>
    private async Task ApplyCustomFunctionFallbacksAsync(CanonCamera camera, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        if (state.Reading(EdsPropertyId.MirrorUpSetting) is { Ok: false })
        {
            var (err, setting) = await camera.GetMirrorUpSettingAsync(ct);
            if (err is EdsError.OK) // otherwise this body has no known C.Fn id — keep the honest error
            {
                state.Readings[EdsPropertyId.MirrorUpSetting] =
                    new ControlReading(EdsError.OK, (uint)setting, [0u, 1u]);

                var (stateErr, mluState) = await camera.GetMirrorLockupStateAsync(ct);
                if (stateErr is EdsError.OK)
                {
                    state.Readings[EdsPropertyId.MirrorLockUpState] =
                        new ControlReading(EdsError.OK, (uint)mluState, null);
                }

                _logger.LogInformation("Mirror lockup via C.Fn block: {Setting} (state {State})", setting, mluState);
            }
        }

        if (state.Reading(EdsPropertyId.NoiseReduction) is { Ok: false } && !ct.IsCancellationRequested)
        {
            var (err, nr) = await camera.GetHighIsoNRAsync(ct);
            if (err is EdsError.OK)
            {
                // The 450D's C.Fn is two-state; the SDK translates Off → Disable, On → Standard.
                state.Readings[EdsPropertyId.NoiseReduction] = new ControlReading(EdsError.OK, (uint)nr,
                    [(uint)EdsHighIsoNR.Standard, (uint)EdsHighIsoNR.Disable]);
                _logger.LogInformation("High ISO NR via C.Fn block: {Value}", nr);
            }
        }
    }

    /// <summary>
    /// Keeps the "MLU state" reading current on bodies where it is derived from the setting rather
    /// than reported by the camera — no event will ever push it there.
    /// </summary>
    private void RefreshInferredMirrorState(CanonCamera camera)
    {
        if (camera.MirrorLockupEnabled is not { } enabled) return;
        if (state.Reading(EdsPropertyId.MirrorLockUpState) is null or { Ok: false }) return;

        var mluState = enabled ? EdsMirrorLockupState.Enable : EdsMirrorLockupState.Disable;
        state.Readings[EdsPropertyId.MirrorLockUpState] = new ControlReading(EdsError.OK, (uint)mluState, null);
        state.Invalidate();
    }

    public void SetControl(CameraControl control, uint value) =>
        Enqueue($"Set {control.Label}", async ct =>
        {
            if (state.Camera is not { } camera) return;

            EdsError err;
            if (control.PropertyId is EdsPropertyId.SaveTo)
            {
                // Goes through the dedicated path so the host-capacity handshake happens too.
                err = await camera.SetCaptureDestinationAsync((CanonCaptureDestination)value, ct);
            }
            else if (control.PropertyId is EdsPropertyId.MirrorUpSetting)
            {
                // C.Fn-aware path: falls back to the block write on bodies without the property.
                err = await camera.SetMirrorLockupAsync((EdsMirrorUpSetting)value, ct);
            }
            else if (control.PropertyId is EdsPropertyId.NoiseReduction)
            {
                // Same C.Fn fallback as mirror lockup.
                err = await camera.SetHighIsoNRAsync((EdsHighIsoNR)value, ct);
            }
            else
            {
                err = await camera.SetPropertyAsync(control.PropertyId, value, ct);
            }

            _logger.LogInformation("Set {Label} = {Formatted} [raw 0x{Raw:X}] → {Error}",
                control.Label, control.Format(value), value, err);

            // Re-read either way: on failure to show what the camera kept, on success to confirm.
            EdsError readErr;
            uint readValue;
            if (control.PropertyId is EdsPropertyId.MirrorUpSetting)
            {
                (readErr, var setting) = await camera.GetMirrorUpSettingAsync(ct);
                readValue = (uint)setting;
                RefreshInferredMirrorState(camera);
            }
            else if (control.PropertyId is EdsPropertyId.NoiseReduction)
            {
                (readErr, var nr) = await camera.GetHighIsoNRAsync(ct);
                readValue = (uint)nr;
            }
            else
            {
                (readErr, readValue) = await camera.GetPropertyAsync(control.PropertyId, ct);
            }
            var allowed = await camera.GetAllowedValuesAsync(control.PropertyId, ct) ?? control.PropertyId switch
            {
                EdsPropertyId.MirrorUpSetting => [0u, 1u],
                EdsPropertyId.NoiseReduction => [(uint)EdsHighIsoNR.Standard, (uint)EdsHighIsoNR.Disable],
                _ => null,
            };
            state.Readings[control.PropertyId] = new ControlReading(readErr, readValue, allowed);

            state.StatusMessage = err switch
            {
                EdsError.OK => $"{control.Label} → {control.Format(readValue)}",
                EdsError.OperationRefused when control.PropertyId is EdsPropertyId.MirrorUpSetting =>
                    "Mirror lockup: this body reverts remote changes — set C.Fn 9 in the camera menu instead.",
                _ => $"{control.Label} failed: {err}",
            };
            state.Invalidate();
        });

    public void DumpProperties() => Enqueue("Dump properties to file", async ct =>
    {
        if (state.Camera is not { } camera) return;

        var snapshot = await camera.DumpPropertiesAsync(ct);
        state.RawProperties = snapshot;

        var path = Path.Combine(state.OutputDirectory, $"properties-{_time.GetLocalNow():yyyyMMdd-HHmmss}.txt");
        Directory.CreateDirectory(state.OutputDirectory);

        await using var writer = new StreamWriter(path);
        await writer.WriteLineAsync($"# FC.SDK property dump — {_time.GetLocalNow():O}");
        await writer.WriteLineAsync($"# Model: {camera.Model}  Serial: {camera.SerialNumber}  Battery: {camera.BatteryLevelPercent}%");
        await writer.WriteLineAsync($"# Supported PTP operations ({camera.SupportedOperations.Count}): " +
            string.Join(" ", camera.SupportedOperations.Order().Select(o => $"0x{o:X4}")));
        await writer.WriteLineAsync();
        foreach (var entry in snapshot)
        {
            await writer.WriteLineAsync(entry.ToString());
        }

        state.StatusMessage = $"Wrote {snapshot.Count} properties to {Path.GetFileName(path)}";
        _logger.LogInformation("Property dump written to {Path} ({Count} entries)", path, snapshot.Count);
    });

    public void DrainEvents() => Enqueue("Drain events", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var count = await camera.DrainEventsAsync(ct);
        state.RawProperties = await camera.DumpPropertiesAsync(ct);
        state.StatusMessage = $"Drained {count} event record(s).";
        _logger.LogInformation("Manual drain returned {Count} records", count);
    });

    // --- Capture ---

    /// <summary>
    /// How long to keep waiting for the image after an ordinary release. Generous on purpose — it
    /// has to cover a 30-second exposure plus readout — because its job is to end a wait that is
    /// never going to finish, not to be a tight bound on a healthy one.
    /// </summary>
    private static readonly TimeSpan ExposureDeadline = TimeSpan.FromSeconds(45);

    /// <summary>Readout window after bulb ends, where the exposure length is no longer unknown.</summary>
    private static readonly TimeSpan ReadoutDeadline = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How often the elapsed counter refreshes. The render loop only redraws when something
    /// invalidates it, and during an exposure nothing else does.
    /// </summary>
    private static readonly TimeSpan ExposureTick = TimeSpan.FromMilliseconds(200);

    private CancellationTokenSource? _exposureWatch;

    public void TakePicture() => Enqueue("Take picture", async ct =>
    {
        if (state.Camera is not { } camera) return;

        // Begun before the release rather than after it. TakePictureAsync does not return until the
        // body has worked through the whole release sequence — measured at 2.1 s on a 450D — and a
        // button that still looks idle and clickable for those two seconds is precisely the gap
        // this indicator exists to close. Every exit below ends it again.
        BeginExposure("Exposing", ExposureDeadline);

        var err = await camera.TakePictureAsync(ct);
        _logger.LogInformation("TakePicture = {Error}", err);

        if (err is not EdsError.OK)
        {
            // The SDK now refuses before sending anything on bodies that keep mirror lockup as a
            // Custom Function, rather than letting the camera ACK a release it will discard. This
                // used to be a post-hoc check here, which could only ever report the lie after it was
            // told.
            EndExposure(err switch
            {
                EdsError.OperationRefused when camera.MirrorLockupEnabled == true =>
                    "Mirror lockup is on and this body ignores remote releases in that mode — turn MLU off (Custom Function menu) to shoot remotely.",
                // An R6 whose autofocus cannot lock hunts for ~1.8 s and then answers DeviceBusy; no
                // event tells the two apart, so name the likely cause without claiming it.
                EdsError.DeviceBusy =>
                    "TakePicture failed: DeviceBusy — often the autofocus could not lock. Check the subject, or set the lens to MF.",
                _ => $"TakePicture failed: {err}",
            });
            return;
        }

        // The image can land while TakePictureAsync is still returning, in which case OnObjectAdded
        // has already ended the wait and announcing one would be stale.
        if (state.Exposure is not null) state.StatusMessage = "Shutter released; waiting for the image…";
    });

    public void InitiateCapture() => Enqueue("InitiateCapture (standard PTP)", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = await camera.InitiateCaptureAsync(ct);
        _logger.LogInformation("InitiateCapture = {Error}", err);
        state.StatusMessage = $"InitiateCapture: {err}";
        if (err is EdsError.OK) BeginExposure("Exposing", ExposureDeadline);
    });

    /// <summary>
    /// Starts the exposure indicator and the tick that keeps its counter moving.
    /// </summary>
    /// <remarks>
    /// The tick exists because <c>CheckNeedsRedraw</c> draws only on invalidation, and an exposure is
    /// the one thing in this app that changes the screen without anything else touching state. It
    /// also owns the deadline: watching for an image that never arrives has to happen somewhere, and
    /// the alternative — checking during render — makes the timeout depend on the user moving the
    /// mouse.
    /// </remarks>
    private void BeginExposure(string label, TimeSpan? deadline)
    {
        state.Exposure = new ExposureProgress(label, _time, _time.GetTimestamp(), deadline);
        state.Invalidate();

        var watch = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        Interlocked.Exchange(ref _exposureWatch, watch)?.Cancel();

        _ = Task.Run(async () =>
        {
            try
            {
                while (state.Exposure is { } exposure)
                {
                    if (exposure.IsOverdue)
                    {
                        _logger.LogWarning(
                            "No image {Seconds:F0}s after the release — the camera acknowledged it and produced nothing",
                            exposure.Elapsed.TotalSeconds);
                        EndExposure(
                            $"No image after {exposure.Elapsed.TotalSeconds:F0}s. The camera accepted the release and "
                            + "never produced a frame — check the battery level and mirror lockup.");
                        return;
                    }

                    state.Invalidate();
                    await Task.Delay(ExposureTick, _time, watch.Token);
                }
            }
            catch (OperationCanceledException) { /* superseded, or shutting down */ }
            finally
            {
                watch.Dispose();
            }
        }, watch.Token);
    }

    private void EndExposure(string? status = null)
    {
        if (state.Exposure is null) return;

        state.Exposure = null;
        Interlocked.Exchange(ref _exposureWatch, null)?.Cancel();
        if (status is not null) state.StatusMessage = status;
        state.Invalidate();
    }

    public void HalfPress(bool press) => Enqueue(press ? "Half-press shutter" : "Release shutter", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = press ? await camera.PressShutterHalfwayAsync(ct) : await camera.ReleaseShutterAsync(ct);
        _logger.LogInformation("{Action} = {Error}", press ? "Half-press" : "Release", err);
        state.StatusMessage = $"{(press ? "Half-press" : "Release")}: {err}";
    });

    public void Bulb(bool start) => Enqueue(start ? "Bulb start" : "Bulb end", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = start ? await camera.BulbStartAsync(ct) : await camera.BulbEndAsync(ct);
        _logger.LogInformation("Bulb{Action} = {Error}", start ? "Start" : "End", err);

        // OperationRefused now arrives from two places, and they need different advice: the SDK
        // refusing up front because mirror lockup is armed on a body that discards bulb (verified on
        // a 450D — an armed body emits no BulbExposureTime ticks at all), or the camera refusing
        // because its mode dial is not on B.
        state.StatusMessage = err switch
        {
            EdsError.OperationRefused when camera.MirrorLockupEnabled == true && !camera.SupportsMirrorLockupCapture =>
                "Mirror lockup is on and this body discards remote bulb in that mode — turn MLU off (Custom Function menu) first.",
            EdsError.OperationRefused => "Bulb refused — the mode dial has to be on B.",
            _ => $"Bulb {(start ? "start" : "end")}: {err}",
        };

        if (err is not EdsError.OK) return;

        // Bulb runs to no schedule but the operator's, so it gets no deadline — the counter is the
        // point of it. Once the shutter closes the length stops being unknown, and the wait becomes
        // an ordinary bounded one for readout.
        if (start) BeginExposure("Bulb", deadline: null);
        else BeginExposure("Reading out", ReadoutDeadline);
    });

    public void CancelAutoFocus() => Enqueue("Cancel AF", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = await camera.CancelAutoFocusAsync(ct);
        _logger.LogInformation("AfCancel = {Error}", err);
        state.StatusMessage = $"AF cancel: {err}";
    });

    public void DriveLens(EdsDriveLensStep step) => Enqueue($"Drive lens {step}", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = await camera.DriveLensAsync(step, ct);
        _logger.LogInformation("DriveLens({Step}) = {Error}", step, err);
        state.StatusMessage = $"Drive lens {step}: {err}";
    });

    public void KeepDeviceOn() => Enqueue("Keep device on", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = await camera.KeepDeviceOnAsync(ct);
        _logger.LogInformation("KeepDeviceOn = {Error}", err);
        state.StatusMessage = $"Keep-alive: {err}";
    });

    public void SetUILock(bool locked) => Enqueue(locked ? "Lock camera UI" : "Unlock camera UI", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = await camera.SetUILockAsync(locked, ct);
        _logger.LogInformation("SetUILock({Locked}) = {Error}", locked, err);
        state.StatusMessage = $"UI {(locked ? "lock" : "unlock")}: {err}";
    });

    public void ReportHostCapacity() => Enqueue("Report host capacity", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = await camera.ReportHostCapacityAsync(ct);
        _logger.LogInformation("PCHDDCapacity = {Error}", err);
        state.StatusMessage = $"Host capacity: {err}";
    });

    public void ResetMirrorLockup() => Enqueue("Reset mirror lockup state", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var err = await camera.ResetMirrorLockupStateAsync(ct);
        _logger.LogInformation("ResetMirrorLockupState = {Error}", err);
        state.StatusMessage = $"Reset MLU: {err}";
    });

    /// <summary>
    /// Writes the one file worth attaching to a bug report.
    /// </summary>
    /// <remarks>
    /// The PTP log answers "what happened"; this answers "what is this camera", which is the part
    /// nobody here can determine for a body they do not own — advertised operations, announced
    /// properties, and the Custom Function block decoded in wire order, which on a 450D lines up with
    /// the numbers on the reporter's own C.Fn menu (on a 6D within the one group it sends; not on an
    /// R6). See <see cref="CanonDeviceReport"/>.
    /// </remarks>
    public void SaveDeviceReport() => Enqueue("Save device report", async ct =>
    {
        if (state.Camera is not { } camera) return;

        Directory.CreateDirectory(state.OutputDirectory);
        var path = Path.Combine(state.OutputDirectory, $"device-report-{_time.GetLocalNow():yyyyMMdd-HHmmss}.md");
        await File.WriteAllTextAsync(path, await camera.CreateDeviceReportAsync(ct), ct);

        _logger.LogInformation("Device report written to {Path}", path);
        state.StatusMessage = $"Device report: {Path.GetFileName(path)}";
    });

    public void ReadCustomFunctions() => Enqueue("Read custom-function block", async ct =>
    {
        if (state.Camera is not { } camera) return;

        var (err, block) = await camera.GetCustomFunctionBlockAsync(ct);
        if (err is not EdsError.OK || block is null)
        {
            _logger.LogWarning("Custom-function block unavailable: {Error}", err);
            state.StatusMessage = $"C.Fn block: {err}";
            return;
        }

        // The raw uint32 words are the primary record. libgphoto2 does not decode this block either
        // (ptp_unpack_EOS_CustomFuncEx just renders it as comma-separated hex), so the structured
        // parse below is a hypothesis, not a spec — dump the words so a reading can be diffed against
        // the same camera with one setting toggled. That diff is how a C.Fn offset gets identified.
        _logger.LogInformation("Custom-function block: {Bytes} bytes ({Words} words)",
            block.RawData.Length, block.RawData.Length / 4);

        for (int offset = 0; offset < block.RawData.Length; offset += 32)
        {
            var words = new List<string>();
            for (int w = offset; w < Math.Min(offset + 32, block.RawData.Length & ~3); w += 4)
            {
                words.Add($"{System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(block.RawData.AsSpan(w)):x8}");
            }
            if (words.Count > 0)
                _logger.LogInformation("  raw[{Index,3}] {Words}", offset / 4, string.Join(" ", words));
        }

        _logger.LogInformation("Structured parse (UNVERIFIED layout — {Count} entries):", block.Functions.Count);
        foreach (var (functionId, value) in block.Functions.OrderBy(f => f.Key))
        {
            _logger.LogInformation("  C.Fn 0x{Id:X4} = {Value}", functionId, value);
        }

        state.StatusMessage = $"C.Fn block: {block.RawData.Length} bytes dumped to the log.";
    });

    // --- Download ---

    public void DownloadLast() => Enqueue("Download last image", async ct =>
    {
        if (state.Camera is not { } camera) return;
        if (state.LastObjectHandle is not { } handle)
        {
            state.StatusMessage = "No image handle yet — take a picture first.";
            return;
        }
        await DownloadCoreAsync(camera, handle, ct);
    });

    private async Task DownloadCoreAsync(CanonCamera camera, uint handle, CancellationToken ct)
    {
        var (_, fileName) = await camera.GetObjectFileNameAsync(handle, ct);
        state.LastFileName = fileName;
        _logger.LogInformation("Object 0x{Handle:X8} filename: {FileName}", handle, fileName ?? "(unknown)");

        // Thumbnail first: it is small, arrives quickly, and confirms the frame really exists.
        var (thumbErr, thumbData) = await camera.GetThumbAsync(handle, ct);
        if (thumbErr is EdsError.OK && thumbData.Length > 0)
        {
            state.CapturePreview = TryDecodeJpeg(thumbData, "thumbnail");
            state.CapturePreviewSource = "embedded thumbnail";
            // The image that just changed is the one to show — but never yank the pane away from a
            // running live view (auto-download fires mid-stream when the camera also saves to card).
            if (!state.LiveViewActive) state.PreviewMode = PreviewPane.Capture;
            _logger.LogInformation("Thumbnail: {Bytes:N0} bytes JPEG", thumbData.Length);
            state.Invalidate();
        }
        else
        {
            _logger.LogWarning("Thumbnail unavailable: {Error}", thumbErr);
        }

        Directory.CreateDirectory(state.OutputDirectory);
        var extension = Path.GetExtension(fileName) is { Length: > 0 } ext ? ext : ".cr2";
        var path = Path.Combine(state.OutputDirectory, $"capture-{_time.GetLocalNow():yyyyMMdd-HHmmss}{extension}");

        EdsError downloadErr;
        await using (var fs = File.Create(path))
        {
            downloadErr = await camera.DownloadAsync(handle, fs, ct);
            state.LastSavedBytes = fs.Length;
            _logger.LogInformation("Download = {Error} ({Bytes:N0} bytes → {Path})", downloadErr, fs.Length, path);
        }

        // Unconditional, and before the failure path returns: a host-destination frame occupies the
        // camera until this arrives, whether or not we managed to read it. Bailing out early on a
        // failed download leaves it held, and a couple of held frames are enough to make the body
        // answer DeviceBusy to every later release — the download failure would then look like the
        // start of a camera that had died.
        var complete = await camera.TransferCompleteAsync(handle, ct);
        _logger.LogInformation("TransferComplete = {Error}", complete);

        if (downloadErr is not EdsError.OK)
        {
            state.StatusMessage = $"Download failed: {downloadErr}";
            return;
        }

        state.LastSavedPath = path;

        QueueFullPreview(path);

        state.StatusMessage = $"Saved {Path.GetFileName(path)} ({state.LastSavedBytes:N0} bytes)";
        state.Invalidate();
    }

    // --- Live view ---

    public void StartLiveView() => Enqueue("Start live view", async ct =>
    {
        if (state.Camera is not { } camera) return;

        var err = LiveViewKeepsCameraScreen
            ? await camera.StartLiveViewAsync(EdsEvfOutputDevice.TFT | EdsEvfOutputDevice.PC, ct)
            : await camera.StartLiveViewAsync(ct);
        _logger.LogInformation("StartLiveView ({Output}) = {Error}",
            LiveViewKeepsCameraScreen ? "TFT | PC" : "default", err);
        if (err is not EdsError.OK)
        {
            state.StatusMessage = $"Live view failed: {err}";
            return;
        }

        state.LiveViewActive = true;
        state.LiveViewFrameCount = 0;
        state.PreviewMode = PreviewPane.LiveView;
        state.StatusMessage = "Live view running.";
        _liveViewLoop = Task.Run(() => LiveViewLoopAsync(camera, _shutdown.Token));
    });

    public void StopLiveView() => StopLiveView(afterGiveUp: false);

    /// <param name="afterGiveUp">
    /// The loop gave up and has already said why (with the R6 "Wi-Fi on" hint over WiFi); keep that on the
    /// status line unless stopping fails too.
    /// </param>
    private void StopLiveView(bool afterGiveUp) => Enqueue("Stop live view", async ct =>
    {
        if (state.Camera is not { } camera) return;

        await StopLiveViewLoopAsync();
        var err = await camera.StopLiveViewAsync(ct);
        _logger.LogInformation("StopLiveView = {Error}", err);
        if (!afterGiveUp)
            state.StatusMessage = $"Live view stopped ({err}).";
        else if (err is not EdsError.OK)
            state.StatusMessage += $" Stopping live view on the camera failed too ({err}).";
    });

    private const int WifiMenuHintAfter = 30;

    /// <summary>
    /// An R6 over WiFi answers every frame request "not ready" while its "Wi-Fi on" screen is showing
    /// (measured 2026-11-07), and nothing on the wire says that is why.
    /// </summary>
    private const string WifiMenuHint =
        "No live-view frames: over WiFi an R6 sends none while its 'Wi-Fi on' screen is showing — leave that screen on the camera.";

    private bool OverWifi => state.ConnectedTo?.Transport is TransportKind.WiFi;

    private static string DescribeEmptyFrame(EdsError err) =>
        err is EdsError.OK ? "empty (camera not ready)" : err.ToString();

    private async Task StopLiveViewLoopAsync()
    {
        state.LiveViewActive = false;
        if (_liveViewLoop is { } loop)
        {
            _liveViewLoop = null;
            try { await loop; } catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// Pulls viewfinder frames on its own cadence, taking the same gate as user actions so a click
    /// mid-stream never interleaves two PTP transactions.
    /// </summary>
    private async Task LiveViewLoopAsync(CanonCamera camera, CancellationToken ct)
    {
        int consecutiveFailures = 0;
        int consecutiveTimeouts = 0;
        int framesSinceKeepAlive = 0;

        // Half the 450D's shortest metering timer (16 s): libgphoto2 sends KeepDeviceOn with every
        // preview frame because a body whose live-view subsystem times out stops answering
        // GetViewFinderData entirely. Every frame is overkill on a half-duplex link; every few
        // seconds keeps the timer fed at 1% of the traffic.
        const int KeepAliveEveryFrames = 80; // ~8 s at the 100 ms cadence

        while (state.LiveViewActive && !ct.IsCancellationRequested)
        {
            try
            {
                await _gate.WaitAsync(ct);
                EdsError err;
                byte[] jpeg;
                try
                {
                    if (++framesSinceKeepAlive >= KeepAliveEveryFrames)
                    {
                        framesSinceKeepAlive = 0;
                        await camera.KeepDeviceOnAsync(ct);
                    }
                    (err, jpeg) = await camera.GetLiveViewFrameAsync(ct);
                }
                finally
                {
                    _gate.Release();
                }

                if (err is EdsError.OK && jpeg.Length > 0)
                {
                    consecutiveFailures = 0;
                    consecutiveTimeouts = 0;
                    if (TryDecodeJpeg(jpeg, "live view") is { } raster)
                    {
                        state.LiveViewFrame = raster;
                        state.LiveViewFrameBytes = jpeg.Length;
                        state.LiveViewFrameCount++;
                        state.Invalidate();
                    }
                }
                else
                {
                    consecutiveFailures++;
                    if (err is EdsError.WaitTimeoutError) consecutiveTimeouts++;

                    // Objects-not-ready is normal between frames; only shout when it persists. It comes
                    // back as OK with no bytes, which this log used to print as "frame OK".
                    if (consecutiveFailures is 1 or 10 or 50)
                        _logger.LogWarning("Live view frame {Result} ({Count} consecutive)", DescribeEmptyFrame(err), consecutiveFailures);

                    // ~3 s of nothing over WiFi: say what an R6 needs while there is still time to act on it.
                    if (consecutiveFailures == WifiMenuHintAfter && err is EdsError.OK && OverWifi)
                    {
                        state.StatusMessage = WifiMenuHint;
                        state.Invalidate();
                    }
                }

                // Give up rather than hold the camera hostage. A body that advertises
                // GetViewFinderData but never delivers (450D with Live View disabled in its menu, for
                // one) would otherwise keep this loop taking the gate forever, so every button in the
                // UI goes inert while the window still looks perfectly healthy — the worst kind of
                // failure to diagnose from a screenshot.
                //
                // Timeouts get a much lower bound than empty frames: each one already cost a full
                // command deadline, so retrying a hundred of them would spin for tens of minutes
                // instead of the ten seconds MaxLiveViewFailures is scaled for.
                var timedOut = consecutiveTimeouts >= MaxLiveViewTimeouts;
                if (timedOut || consecutiveFailures >= MaxLiveViewFailures)
                {
                    _logger.LogError(
                        "Live view produced no frame in {Count} attempts ({Timeouts} timed out, last: {Result}). " +
                        "Stopping. If the body is a 450D-era Rebel, check " +
                        "Set-up 2 > Live View function settings > LV func. setting > Enable. Over WiFi, leave the " +
                        "camera's 'Wi-Fi on' screen first.",
                        consecutiveFailures, consecutiveTimeouts, DescribeEmptyFrame(err));

                    state.LiveViewActive = false;
                    // Not "the camera stopped answering": on a 450D it answers every frame, in full.
                    // What never answers is the WPD driver's end-of-transfer phase for 0x9153, and
                    // each unanswered one costs a thread — so streaming stops at a fixed frame count
                    // rather than on anything the camera did. Say so, or the next person re-debugs it.
                    state.StatusMessage = timedOut
                        ? $"Live view stopped after {state.LiveViewFrameCount} frames — this body's WPD driver never "
                          + $"completes a frame's end-of-transfer phase ({err})."
                        : err is EdsError.OK && OverWifi
                            ? $"Live view gave up after {consecutiveFailures} empty frames. {WifiMenuHint}"
                            : $"Live view gave up after {consecutiveFailures} empty frames ({DescribeEmptyFrame(err)}).";
                    state.Invalidate();

                    // Hand the display back. Without this the body stays on Evf_OutputDevice=PC: an R6
                    // kept its screen black, ignored every button and needed a power cycle.
                    StopLiveView(afterGiveUp: true);
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Live view loop error");
                break;
            }

            await Task.Delay(LiveViewFrameInterval, _time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void SaveLiveViewFrame() => Enqueue("Save live view frame", async ct =>
    {
        if (state.Camera is not { } camera) return;

        var (err, jpeg) = await camera.GetLiveViewFrameAsync(ct);
        if (err is not EdsError.OK || jpeg.Length == 0)
        {
            state.StatusMessage = $"No live view frame: {err}";
            return;
        }

        Directory.CreateDirectory(state.OutputDirectory);
        var path = Path.Combine(state.OutputDirectory, $"liveview-{_time.GetLocalNow():yyyyMMdd-HHmmss}.jpg");
        await File.WriteAllBytesAsync(path, jpeg, ct);
        _logger.LogInformation("Live view frame saved: {Path} ({Bytes:N0} bytes)", path, jpeg.Length);
        state.StatusMessage = $"Saved {Path.GetFileName(path)}";
    });

    /// <summary>
    /// Longest edge of a decoded capture preview, in pixels. A 450D frame is 4272×2848, which is
    /// 48 MiB of RGBA before it reaches the GPU — far more than a letterboxed pane can show.
    /// </summary>
    private const int MaxPreviewDimension = 1600;

    /// <summary>
    /// Bilinear rather than the AHD default. AHD's advantage is the absence of colour fringing on
    /// hard edges, which is invisible once the image is subsampled to fit a preview pane, and it
    /// costs roughly five times as long to get there.
    /// </summary>
    private static readonly CanonRenderOptions RawPreviewOptions =
        new() { Algorithm = CanonDemosaicAlgorithm.Bilinear };

    /// <summary>
    /// Replaces the embedded thumbnail with the real image, decoded from the file just downloaded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The thumbnail a camera embeds is a few hundred pixels wide and exists to prove the frame
    /// happened, not to be looked at. What was actually captured is in the CR2, and this repo
    /// already carries a decoder for it, so the preview may as well show the photograph.
    /// </para>
    /// <para>
    /// Deliberately not <see cref="Enqueue"/>: that serializes against every camera command, and
    /// demosaicing a 12 MP frame would stall live view and event draining behind work that needs
    /// nothing from the camera. The file is on disk; the camera is free to carry on.
    /// </para>
    /// </remarks>
    private void QueueFullPreview(string path)
    {
        _ = Task.Run(() =>
        {
            var started = _time.GetTimestamp();
            try
            {
                // One stage per format today; the loop allows a format to yield a quick preview and then a
                // better one, each shown as soon as it is ready.
                foreach (var (raster, source) in DecodeCapture(path))
                {
                    // A later capture may have finished while this was rendering; the newest image wins
                    // rather than whichever decode happened to land last. Checked between stages too, so a
                    // superseded capture does not go on to decode a later stage.
                    if (!string.Equals(state.LastSavedPath, path, StringComparison.Ordinal))
                    {
                        _logger.LogDebug("Discarding stale preview for {Path}", Path.GetFileName(path));
                        return;
                    }

                    state.CapturePreview = raster;
                    state.CapturePreviewSource = source;
                    if (!state.LiveViewActive) state.PreviewMode = PreviewPane.Capture;
                    state.Invalidate();

                    _logger.LogInformation("Decoded {Source} for preview: {W}×{H} in {Ms:F0} ms",
                        source, raster.Width, raster.Height,
                        _time.GetElapsedTime(started).TotalMilliseconds);
                }
            }
            catch (Exception ex)
            {
                // The embedded thumbnail stays on screen — a decoder that cannot read this file is a
                // reason to keep the lesser preview, not to lose the capture.
                _logger.LogWarning("Could not decode {File} for preview: {Message}",
                    Path.GetFileName(path), ex.Message);
            }
        });
    }

    /// <summary>
    /// The previews of a capture, best last. Lazy: each stage is decoded only when the caller asks for
    /// it, so the caller can show one before the next is started, and stop early.
    /// </summary>
    private IEnumerable<(PreviewImage Raster, string Source)> DecodeCapture(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        switch (extension)
        {
            case ".cr2" or ".cr3":
                yield return (ToRaster(CanonDemosaic.Render(CanonRaw.Open(path), RawPreviewOptions)),
                    extension.TrimStart('.').ToUpperInvariant() + " (bilinear)");
                break;
            // Full-resolution JPEG beats the thumbnail for the same reason, and costs a decode we
            // already know how to do.
            case ".jpg" or ".jpeg":
                if (TryDecodeJpeg(File.ReadAllBytes(path), "capture") is { } jpeg) yield return (jpeg, "full-size JPEG");
                break;
            // HEIF (a Canon .HIF, HDR PQ) stays float all the way to the GPU. Only the file's own 1620x1080
            // preview item is decoded: the pane has no zoom, and the full image (about 517 MB of floats on an
            // R7) would only take it to 1740x1160. The full decode is the fallback for a HEIF with no
            // thumbnail item this decoder can read.
            case var heif when HeifPreview.Handles(heif):
                var bytes = File.ReadAllBytes(path);
                if (HeifPreview.DecodeLargestThumbnail(bytes, MaxPreviewDimension) is { } preview)
                    yield return (preview, "HEIF preview (HDR)");
                else if (HeifPreview.DecodeFull(bytes, MaxPreviewDimension) is { } full)
                    yield return (full, "full HEIF (HDR)");
                else
                    _logger.LogWarning("The HEIF decoder refused {File}; keeping the lesser preview", Path.GetFileName(path));
                break;
        }
    }

    /// <summary>
    /// Shows a file from disk as the last capture, with no camera involved: <c>--open &lt;file&gt;</c> on
    /// the command line. For looking at a capture someone sent, and for checking the preview paths.
    /// </summary>
    public void OpenFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            state.StatusMessage = $"Cannot open {path}: no such file";
            _logger.LogWarning("--open: {Path} does not exist", path);
            return;
        }

        state.LastFileName = info.Name;
        state.LastSavedPath = info.FullName;
        state.LastSavedBytes = info.Length;
        state.PreviewMode = PreviewPane.Capture;
        state.StatusMessage = $"Opened {info.Name} ({info.Length:N0} bytes)";
        _logger.LogInformation("Opened {Path} ({Bytes:N0} bytes)", info.FullName, info.Length);
        QueueFullPreview(info.FullName);
        state.Invalidate();
    }

    /// <summary>
    /// Converts a 16-bit render to 8-bit RGBA, subsampling to <see cref="MaxPreviewDimension"/> on
    /// the way through.
    /// </summary>
    /// <remarks>
    /// Nearest-neighbour by an integer stride, not an area average. It aliases slightly on fine
    /// detail, but it is one pass with no intermediate buffer, and the alternative would spend real
    /// time improving an image whose whole purpose is to be glanced at.
    /// </remarks>
    private static Raster ToRaster(CanonRgbImage image)
    {
        int step = Math.Max(1, (Math.Max(image.Width, image.Height) + MaxPreviewDimension - 1) / MaxPreviewDimension);
        int width = (image.Width + step - 1) / step;
        int height = (image.Height + step - 1) / step;

        var rgba = new byte[width * height * 4];
        var source = image.InterleavedRgb;

        for (int y = 0; y < height; y++)
        {
            int sourceRow = y * step * image.Width * 3;
            int destination = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int sample = sourceRow + x * step * 3;
                rgba[destination++] = (byte)(source[sample] >> 8);
                rgba[destination++] = (byte)(source[sample + 1] >> 8);
                rgba[destination++] = (byte)(source[sample + 2] >> 8);
                rgba[destination++] = 0xff;
            }
        }

        return new Raster(width, height, rgba);
    }

    private Raster? TryDecodeJpeg(byte[] jpeg, string what)
    {
        try
        {
            var image = JpegDecoder.Decode(jpeg);
            return new Raster(image.Width, image.Height, image.Pixels);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not decode {What} JPEG ({Bytes} bytes): {Message}", what, jpeg.Length, ex.Message);
            return null;
        }
    }

    // --- Camera events ---

    private void OnObjectAdded(object? sender, CanonObjectAddedEventArgs e)
    {
        _logger.LogInformation("ObjectAdded: handle=0x{Handle:X8}", e.ObjectHandle);
        state.LastObjectHandle = e.ObjectHandle;
        // A running script's wait-object is listening for exactly this.
        _scriptObjects?.Enqueue(e.ObjectHandle);

        // The image the exposure indicator was waiting for. Ends the wait whether or not this
        // viewer asked for the shot — a release from the camera's own shutter button lands here too.
        EndExposure();
        // The exposure completed, so the SDK just cleared its inferred mirror-up flag.
        if (state.Camera is { } eventCamera) RefreshInferredMirrorState(eventCamera);
        state.Invalidate();

        if (AutoDownload && state.Camera is { } camera)
        {
            Enqueue("Auto-download", ct => DownloadCoreAsync(camera, e.ObjectHandle, ct));
        }
    }

    private void OnPropertyChanged(object? sender, CanonPropertyChangedEventArgs e)
    {
        // Far too chatty for the info level — the camera re-announces dozens of properties per second
        // while live view runs — but invaluable at debug level in the log file.
        _logger.LogDebug("PropertyChanged: {PropertyId} = 0x{Value:X}", e.PropertyId, e.Value);

        // The camera announces 0xD1A0 whenever its menu shows another C.Fn group or the operator
        // changes an item, so the panel follows the camera's own screen. Read from the cache the
        // event just filled: re-requesting here would make the camera announce it again.
        if (e.PtpCode == 0xD1A0 && sender is CanonCamera camera)
        {
            _ = Task.Run(async () =>
            {
                var (err, block) = await camera.GetCustomFunctionBlockAsync();
                if (err is EdsError.OK && block is not null)
                {
                    state.CustomFunctions = block.Entries;
                    state.Invalidate();
                }
            });
        }
    }

    // --- Custom Functions, checked against the camera's own menu ---

    /// <summary>Reads the C.Fn block afresh into <see cref="ViewerState.CustomFunctions"/>.</summary>
    public void RefreshCustomFunctions() => Enqueue("Read C.Fn", async ct =>
    {
        if (state.Camera is not { } camera) return;
        var (err, block) = await camera.GetCustomFunctionBlockAsync(refresh: true, ct);
        if (err is EdsError.OK && block is not null) state.CustomFunctions = block.Entries;
        else state.StatusMessage = $"C.Fn block: {err}";
    });

    /// <summary>
    /// Writes one C.Fn value so the operator can check the camera's menu shows what
    /// <paramref name="shown"/> says. The previous value is kept and written back by
    /// <see cref="AnswerCustomFunction"/>.
    /// </summary>
    public void TryCustomFunction(CanonCustomFunctionInfo info, uint value, string shown)
    {
        // Refused before it is queued, so a press that cannot write does not take the action gate. No button reaches
        // this today (an unwritable row has no steps and is not a mask), so it is a guard. The reason is the note
        // under the row, which is some 400 characters: the one-line status bar points at it and does not repeat it.
        if (!info.Writable)
        {
            state.StatusMessage = $"{info.MenuLabel} is not written from here, see the note under it.";
            return;
        }

        Enqueue($"C.Fn {info.MenuLabel} = {value}", async ct =>
        {
            if (state.Camera is not { } camera || state.CfnTrial is not null) return;
            var (err, block) = await camera.GetCustomFunctionBlockAsync(refresh: true, ct);
            if (err is not EdsError.OK || block?.Entries.FirstOrDefault(e => e.FunctionId == info.FunctionId) is not { MenuNumber: > 0 } entry)
            {
                state.StatusMessage = $"{info.MenuLabel} is not in the block the camera sent: open its group on the camera.";
                return;
            }

            var previous = entry.Values[info.Word];
            var (kept, readBack) = await WriteCustomFunctionAsync(camera, block, info, value, ct);
            state.CfnTrial = new CustomFunctionTrial(info.FunctionId, info.Word, previous, value, kept, shown);
            _logger.LogInformation("C.Fn {Label} 0x{Id:X4}: wrote {Value} ({Shown}), read back {ReadBack}{Kept}",
                info.MenuLabel, info.FunctionId, value, shown, readBack?.ToString() ?? "nothing",
                kept ? "" : ": the camera KEPT its old value");
            state.StatusMessage = kept
                ? $"{info.MenuLabel}: reopen it on the camera. Does it show \"{shown}\"?"
                : $"{info.MenuLabel}: the camera kept its old value. This body may not take this write.";
        });
    }

    /// <summary>Records whether the camera's menu showed the trial value, then writes the previous one back.</summary>
    public void AnswerCustomFunction(bool matches) => Enqueue("C.Fn answer", async ct =>
    {
        if (state.Camera is not { } camera || state.CfnTrial is not { } trial) return;
        var info = CanonCustomFunctionCatalog.Describe(camera.Model, trial.FunctionId);
        var label = info?.MenuLabel ?? $"0x{trial.FunctionId:X4}";
        _logger.LogInformation("C.Fn {Label} 0x{Id:X4} = {Value} (\"{Shown}\"): operator says the camera {Verdict}",
            label, trial.FunctionId, trial.Written, trial.Shown,
            !trial.Kept ? "was not asked (the write did not take)" : matches ? "SHOWS it" : "does NOT show it");

        var (err, block) = await camera.GetCustomFunctionBlockAsync(refresh: true, ct);
        var restored = err is EdsError.OK && block is not null && info is not null
            && (await WriteCustomFunctionAsync(camera, block, info, trial.Previous, ct)).Kept;
        _logger.LogInformation("C.Fn {Label}: restored {Previous}: {Result}", label, trial.Previous, restored ? "kept" : "NOT restored, set it by hand");
        state.StatusMessage = restored
            ? $"{label}: recorded \"{(matches ? "matches" : "does not match")}\" and put back {trial.Previous}."
            : $"{label}: recorded, but putting back {trial.Previous} did not take. Set it on the camera.";
        state.CfnTrial = null;
    });

    private async Task<(bool Kept, uint? ReadBack)> WriteCustomFunctionAsync(
        CanonCamera camera, CanonCustomFunctionBlock block, CanonCustomFunctionInfo info, uint value, CancellationToken ct)
    {
        if (!block.SetValue(info.FunctionId, info.Word, value)) return (false, null);
        var err = await camera.SetCustomFunctionBlockAsync(block, ct);
        if (err is not EdsError.OK) { _logger.LogWarning("C.Fn write answered {Error}", err); return (false, null); }

        // A body echoes a written value before deciding whether to keep it, so wait out that window
        // and read afresh; the response code proves nothing on these bodies.
        await Task.Delay(TimeSpan.FromMilliseconds(2500), _time, ct);
        var (readErr, after) = await camera.GetCustomFunctionBlockAsync(refresh: true, ct);
        if (readErr is not EdsError.OK || after is null) return (false, null);
        state.CustomFunctions = after.Entries;
        var entry = after.Entries.FirstOrDefault(e => e.FunctionId == info.FunctionId);
        var back = entry.MenuNumber > 0 ? entry.Values[info.Word] : (uint?)null;
        return (back == value, back);
    }

    private void OnStateChanged(object? sender, CanonStateChangedEventArgs e)
    {
        _logger.LogDebug("Event {EventType} param=0x{Param:X}", e.EventType, e.Param);
    }

    public async ValueTask DisposeAsync()
    {
        AbortScript();
        await _shutdown.CancelAsync();
        if (_usbWatch is { } usbWatch) await usbWatch;
        await StopLiveViewLoopAsync();
        await DisconnectCoreAsync();
        _shutdown.Dispose();
        _gate.Dispose();
    }
}
