using FC.SDK.Canon;
using FC.SDK.Protocol;
using FC.SDK.Transport;
using PtpOperationCode = FC.SDK.Protocol.PtpOperationCode;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.Versioning;
using SharpAstro.Usb;

namespace FC.SDK;

/// <param name="logger">Where the cameras this factory makes log.</param>
/// <param name="timeProvider">
/// The clock every wait and deadline of those cameras runs on: retries, settle waits, the event
/// pump's interval, transport timeouts. Null is the system clock. A test passes a fake one and moves
/// it, so nothing waits on the wall clock.
/// </param>
public sealed class CanonCameraFactory(ILogger<CanonCamera> logger, TimeProvider? timeProvider)
{
    /// <summary>A factory whose cameras run on the system clock.</summary>
    public CanonCameraFactory(ILogger<CanonCamera> logger) : this(logger, null)
    {
    }

    public CanonCamera ConnectUsb(UsbDeviceInfo device) =>
        new(new UsbPtpTransport(device), logger, timeProvider);

    public CanonCamera ConnectUsb(ushort vendorId, ushort productId) =>
        new(new UsbPtpTransport(vendorId, productId), logger, timeProvider);

    /// <remarks>
    /// <para>
    /// Connecting (<see cref="CanonCamera.OpenSessionAsync"/> or <see cref="CanonCamera.ConnectTransportAsync"/>) is bounded,
    /// and every way it fails is an <see cref="IOException"/> that says which step it was.
    /// </para>
    /// <para>
    /// <b>The TCP connect is retried for 30 s.</b> A Canon body leaves the network for 10 s (EOS 6D)
    /// to 20 s (EOS R6) about a second after every session closes, and again about once a minute while
    /// it waits, so a connect made then finds nobody. The retry waits that out. The cost is that a
    /// host with nothing listening fails after 30 s; the caller's token ends it sooner.
    /// </para>
    /// <para>
    /// The body's answer to the connection request gets 120 s, because on a first connection it shows
    /// a pairing prompt and answers only once the operator presses OK (64 s measured, with OK pressed
    /// late on purpose). The prompt stays on the camera after that runs out: pressing OK then pairs
    /// it, but its connection has to be started again before the next connect.
    /// </para>
    /// </remarks>
    /// <param name="clientGuid">
    /// The identity a Canon body pairs with. It refuses every other GUID afterwards, so persist one and
    /// pass it on every connection; null draws a fresh one and forces a re-pair.
    /// </param>
    public CanonCamera ConnectWifi(string host, string? clientName = null, Guid? clientGuid = null) =>
        new(new PtpIpTransport(host, clientName: clientName, clientGuid: clientGuid, timeProvider: timeProvider), logger, timeProvider);

    /// <inheritdoc cref="CanonCamera.WatchUsbCamerasAsync(CancellationToken)"/>
    public IAsyncEnumerable<CanonUsbChange> WatchUsbCamerasAsync(CancellationToken ct = default) =>
        UsbCameraWatch.OnThisComputerAsync(logger, timeProvider ?? TimeProvider.System, ct);

    [SupportedOSPlatform("windows")]
    public CanonCamera ConnectWpd(string wpdDeviceId) =>
        new(new WpdPtpTransport(wpdDeviceId, timeProvider), logger, timeProvider);

    /// <inheritdoc cref="CanonCamera.ConnectWpdIoctl(string)"/>
    [SupportedOSPlatform("windows")]
    public CanonCamera ConnectWpdIoctl(string wpdDeviceId) =>
        new(new WpdIoctlPtpTransport(wpdDeviceId, timeProvider), logger, timeProvider);

    /// <inheritdoc cref="CanonCamera.ConnectWpdAutoAsync(string, CancellationToken)"/>
    [SupportedOSPlatform("windows")]
    public Task<CanonCamera> ConnectWpdAutoAsync(string wpdDeviceId, CancellationToken ct = default) =>
        CanonCamera.ConnectWpdAutoCoreAsync(wpdDeviceId, logger, timeProvider, ct);
}

public sealed class CanonCamera : IAsyncDisposable
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(200);

    private readonly IPtpTransport _transport;
    private readonly PtpSession _ptp;
    private readonly CanonPtpSession _canon;
    private readonly ILogger<CanonCamera> _logger;
    private readonly TimeProvider _time;
    private EventPoller? _poller;
    private int _disposed;

    public event EventHandler<CanonPropertyChangedEventArgs>? PropertyChanged;
    public event EventHandler<CanonObjectAddedEventArgs>? ObjectAdded;
    public event EventHandler<CanonStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// The background event pump (<see cref="StartEventPolling"/>) hit a transport failure and stopped — the body has
    /// gone. Raised at most once per pump, from the pump's thread. Without it the only sign of a pulled cable is the
    /// next command failing, because property reads keep answering out of the cache.
    /// </summary>
    /// <remarks>
    /// Raised only by transports that report a failed link as an <see cref="IOException"/>: WPD raw ioctl
    /// (<c>ConnectWpdIoctl</c>, and <c>ConnectWpdAutoAsync</c> when it does not fall back to COM), PTP/IP and USB.
    /// <b>Not by WPD COM</b> (<c>ConnectWpd</c>): there <c>PtpSession</c> turns the <c>COMException</c> into
    /// <c>GeneralError</c>, the pump keeps polling, and this never fires. A transport exception that says what kind of
    /// failure it is, which would fix that, is tracked in SharpAstro/FC.SDK#20.
    /// </remarks>
    public event EventHandler<CanonConnectionLostEventArgs>? ConnectionLost;

    /// <summary>
    /// A stable device identifier. USB: serial number or device path. WiFi: responder GUID from PTP/IP handshake.
    /// Available after <see cref="OpenSessionAsync"/>.
    /// </summary>
    public string DeviceId => _transport.DeviceId;

    /// <summary>
    /// Battery level (0–100%) as last known, with no I/O: the remaining capacity Canon's <c>BatteryInfoEx</c> (0xD21C)
    /// last announced on the event stream, otherwise the standard PTP property 0x5001 as last read (on session open, or
    /// by <see cref="ReadBatteryLevelPercentAsync"/>). Null when neither is available.
    /// </summary>
    /// <remarks>
    /// <b>It can be well behind the battery.</b> An EOS R6 announces 0xD21C only when it measures, which it does not do
    /// by itself in a session: 99 % stood for 65 minutes of live view while the battery went to 67 (issue #57). A 6D's
    /// 0x5001 is read once on session open and stood at 100 while the body said 75. Call
    /// <see cref="ReadBatteryLevelPercentAsync"/> for a current figure; it refreshes this one too. The two bodies are
    /// not equally precise either: an R6 refuses 0x5001 and its measured 0xD21C matches its menu (8, 94 and 96 %), while
    /// a 6D has no 0xD21C and answers 0x5001 with a coarse level (100 while its menu showed 88 %). See
    /// <see cref="CanonBattery"/>.
    /// </remarks>
    public byte? BatteryLevelPercent => _canon.BatteryCapacityPercent ?? _canon.BatteryLevelPercent;

    /// <summary>
    /// Makes the body measure its battery now and returns the percentage, refreshing <see cref="BatteryLevelPercent"/>.
    /// </summary>
    /// <remarks>
    /// On a body with <c>BatteryInfo</c> (0xD1A6, an EOS R6) this reads it, and that read is what makes the body
    /// measure and re-send 0xD21C: it has a side effect, which is why it is a call and not a property. On a body without
    /// it (an EOS 6D) it asks for the standard 0x5001 again, which a 6D answers fresh mid-session. Reading every 30 s
    /// for 30 minutes of live view kept an R6 within a point of its own menu and did not disturb live view (issue #57).
    /// <see cref="EdsError.DeviceBusy"/> with a null percentage when the body was busy; try again later.
    /// </remarks>
    public Task<(EdsError Error, byte? Percent)> ReadBatteryLevelPercentAsync(CancellationToken ct = default) =>
        _canon.MeasureBatteryPercentAsync(ct);

    /// <summary>Camera serial number from PTP GetDeviceInfo. Available after session open.</summary>
    public string? SerialNumber => _canon.SerialNumber;

    /// <summary>Camera model name from PTP GetDeviceInfo. Available after session open.</summary>
    public string? Model => _canon.Model;

    /// <summary>
    /// Which transport this camera is connected through, for diagnostics and bug reports. Behaviour
    /// can differ between them, so a report that does not say is a report that has to be re-asked for.
    /// </summary>
    public string TransportName => _transport switch
    {
        WpdPtpTransport => "WPD (COM)",
        WpdIoctlPtpTransport => "WPD (raw ioctl)",
        UsbPtpTransport => "USB (WinUSB/libusb)",
        PtpIpTransport => "PTP/IP (WiFi)",
        var other => other.GetType().Name,
    };

    /// <summary>
    /// Why <see cref="ConnectWpdAutoAsync"/> fell back to the COM transport, or null if it did not
    /// have to — including on every connection made through any other factory.
    /// </summary>
    /// <remarks>
    /// Carried so a device report can say it out loud. "This body is on COM" invites the question
    /// "why", and the answer is only knowable at the moment the probe was rejected.
    /// </remarks>
    public string? TransportFallbackReason { get; private init; }

    /// <summary>
    /// Builds a Markdown description of this body — advertised operations, announced properties and
    /// the decoded Custom Function block. See <see cref="CanonDeviceReport"/> for why it exists and
    /// what a bug reporter should do with it.
    /// </summary>
    public Task<string> CreateDeviceReportAsync(CancellationToken ct = default) =>
        CanonDeviceReport.CreateAsync(this, ct);

    /// <summary>
    /// PTP operation codes the camera advertises. Empty until the session is open. Handy when
    /// diagnosing "not supported" errors: EOS bodies omit GetDevicePropValue (0x1015) entirely.
    /// </summary>
    public IReadOnlySet<ushort> SupportedOperations => _canon.SupportedOperations;

    /// <summary>
    /// The clock this camera's waits and deadlines run on: the system clock unless its
    /// <see cref="CanonCameraFactory"/> was given another. Code that waits on this camera (a script
    /// runner, a host's own settle loop) should wait on the same clock, so a test that moves a fake
    /// one moves all of it.
    /// </summary>
    public TimeProvider TimeProvider => _time;

    internal CanonCamera(IPtpTransport transport, ILogger<CanonCamera> logger, TimeProvider? timeProvider = null)
    {
        _transport = transport;
        _time = timeProvider ?? TimeProvider.System;
        _ptp = new PtpSession(transport);
        _canon = new CanonPtpSession(_ptp, _time);
        _logger = logger;

        // Subscribed for the whole lifetime, not just while the poller runs: the initial session
        // drain and property reads also pull events, and dropping those on the floor would hide
        // ObjectAdded notifications that arrive outside a polling window.
        _canon.EventReceived += OnCanonEvent;
    }

    public static CanonCamera ConnectUsb(UsbDeviceInfo device) =>
        new(new UsbPtpTransport(device), NullLogger<CanonCamera>.Instance);

    public static CanonCamera ConnectUsb(ushort vendorId, ushort productId) =>
        new(new UsbPtpTransport(vendorId, productId), NullLogger<CanonCamera>.Instance);

    /// <remarks>
    /// <para>
    /// Connecting (<see cref="OpenSessionAsync"/> or <see cref="ConnectTransportAsync"/>) is bounded,
    /// and every way it fails is an <see cref="IOException"/> that says which step it was.
    /// </para>
    /// <para>
    /// <b>The TCP connect is retried for 30 s.</b> A Canon body leaves the network for 10 s (EOS 6D)
    /// to 20 s (EOS R6) about a second after every session closes, and again about once a minute while
    /// it waits, so a connect made then finds nobody. The retry waits that out. The cost is that a
    /// host with nothing listening fails after 30 s; the caller's token ends it sooner.
    /// </para>
    /// <para>
    /// The body's answer to the connection request gets 120 s, because on a first connection it shows
    /// a pairing prompt and answers only once the operator presses OK (64 s measured, with OK pressed
    /// late on purpose). The prompt stays on the camera after that runs out: pressing OK then pairs
    /// it, but its connection has to be started again before the next connect.
    /// </para>
    /// </remarks>
    public static CanonCamera ConnectWifi(string host, string? clientName = null) =>
        new(new PtpIpTransport(host, clientName: clientName), NullLogger<CanonCamera>.Instance);

    public static IEnumerable<UsbDeviceInfo> EnumerateUsbCameras() =>
        UsbPtpTransport.Enumerate();

    /// <summary>Whether <see cref="WatchUsbCamerasAsync"/> works here: on Windows and Linux, not on macOS.</summary>
    public static bool CanWatchUsbCameras => UsbDevices.IsSupported;

    /// <summary>
    /// Reports every Canon camera on USB: first those already plugged in (<see cref="CanonUsbChangeKind.Present"/>), then each
    /// one that is plugged in or out, until <paramref name="ct"/> is cancelled. Needs no scan beside it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A camera is reported once it can be connected to</b>, which on Windows is a moment after it was plugged in, when its
    /// driver runs. Canon's printers and scanners are not reported.
    /// </para>
    /// <para>
    /// The cameras are not opened, so one that another program is using is not disturbed. Only what is on USB is seen, by
    /// WPD on Windows and by its PTP interface on Linux. A body on Wi-Fi is not, nor one on Windows whose driver was replaced
    /// for libusb (<see cref="EnumerateUsbCameras"/> lists that one).
    /// </para>
    /// <para>
    /// <see cref="CanonUsbChangeKind.Left"/> is also the way to learn that a connected camera was unplugged: the WPD COM
    /// transport raises no <see cref="ConnectionLost"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="PlatformNotSupportedException"><see cref="CanWatchUsbCameras"/> is false.</exception>
    /// <exception cref="IOException">The system stopped reporting its USB devices. The watch never just goes quiet.</exception>
    public static IAsyncEnumerable<CanonUsbChange> WatchUsbCamerasAsync(CancellationToken ct = default) =>
        UsbCameraWatch.OnThisComputerAsync(NullLogger.Instance, TimeProvider.System, ct);

    /// <summary>
    /// Creates a WPD (Windows Portable Devices) connection to a Canon camera.
    /// Uses the stock MTP driver — no WinUSB/Zadig required.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static CanonCamera ConnectWpd(string wpdDeviceId) =>
        new(new WpdPtpTransport(wpdDeviceId), NullLogger<CanonCamera>.Instance);

    /// <summary>
    /// Creates a connection to the same MTP driver as <see cref="ConnectWpd"/>, but through
    /// <c>DeviceIoControl</c> on one long-lived handle rather than the WPD COM API — the road EDSDK
    /// itself takes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Worth choosing for live view, though not for the reason you might expect. Frame rate is the
    /// same — a 450D streams 20 fps either way, because the body is the limiter. What differs is
    /// cost: the COM path opens and discards an entire device object per frame (an unfinished
    /// viewfinder transfer poisons the one it used, and its end phase never returns), and that showed
    /// up as 73–119 MiB of private working set against 38–47 MiB here over the same 300 frames.
    /// </para>
    /// <para>
    /// Not a superset. The WPD Content API surface — <see cref="EnumerateWpdObjects"/>,
    /// <see cref="DownloadWpdObjectAsync"/>, <see cref="RegisterWpdObjectAddedCallback"/> — is COM
    /// only; see <see cref="SupportsWpdContentApi"/> for what to use instead. Everything reached over
    /// PTP itself, capture and downloads included, works on both. Verified on an EOS 450D; other
    /// bodies are untried.
    /// </para>
    /// </remarks>
    [SupportedOSPlatform("windows")]
    public static CanonCamera ConnectWpdIoctl(string wpdDeviceId) =>
        new(new WpdIoctlPtpTransport(wpdDeviceId), NullLogger<CanonCamera>.Instance);

    /// <summary>
    /// Connects through <see cref="ConnectWpdIoctl"/> when this driver accepts it, and through
    /// <see cref="ConnectWpd"/> when it does not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The choice is made once, before any PTP session exists, and never revisited. That is not
    /// timidity — it is the only point where the two are interchangeable. Once
    /// <see cref="OpenSessionAsync"/> has run, state is spread across the transaction counter, the
    /// camera's own session and remote-mode flags, and any open transfer context, which belongs to
    /// the handle and dies with it. Failing over at that point would reconnect into a body that
    /// still believes it is mid-transfer with a client that has gone; recovering from that is a
    /// deliberate reconnect, not something a transport should do behind the caller's back.
    /// </para>
    /// <para>
    /// The probe is a real <c>GetDeviceInfo</c> read rather than a bare connect, because a bare
    /// connect proves almost nothing this fallback exists to guard against — see
    /// <c>WpdIoctlPtpTransport.TryConnectAsync</c>.
    /// </para>
    /// <para>
    /// A fallback is logged at warning level and left on <see cref="TransportFallbackReason"/>, and
    /// <see cref="TransportName"/> always says which road was taken. Silence here would produce bug
    /// reports about live-view memory from people with no way to know they were on COM.
    /// </para>
    /// </remarks>
    [SupportedOSPlatform("windows")]
    public static Task<CanonCamera> ConnectWpdAutoAsync(string wpdDeviceId, CancellationToken ct = default) =>
        ConnectWpdAutoCoreAsync(wpdDeviceId, NullLogger<CanonCamera>.Instance, null, ct);

    [SupportedOSPlatform("windows")]
    internal static async Task<CanonCamera> ConnectWpdAutoCoreAsync(
        string wpdDeviceId, ILogger<CanonCamera> logger, TimeProvider? timeProvider, CancellationToken ct)
    {
        var (ioctl, failure) = await WpdIoctlPtpTransport.TryConnectAsync(wpdDeviceId, timeProvider, ct);
        if (ioctl is not null)
        {
            logger.LogDebug("WPD raw ioctl accepted for {DeviceId}", wpdDeviceId);
            return new CanonCamera(ioctl, logger, timeProvider);
        }

        logger.LogWarning(
            "WPD raw ioctl rejected for {DeviceId} ({Failure}); falling back to the COM transport, "
            + "which costs roughly twice the working set during live view.", wpdDeviceId, failure);

        return new CanonCamera(new WpdPtpTransport(wpdDeviceId, timeProvider), logger, timeProvider) { TransportFallbackReason = failure };
    }

    /// <summary>
    /// Enumerates Canon cameras visible via WPD (Windows Portable Devices).
    /// Returns PnP device IDs that can be passed to <see cref="ConnectWpd"/>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static IEnumerable<(string DeviceId, string FriendlyName)> EnumerateWpdCameras()
    {
        foreach (var deviceId in WpdPtpTransport.EnumerateDeviceIds())
        {
            // Filter for Canon USB cameras — exclude printers/scanners (SWD\) by requiring USB prefix
            if (deviceId.Contains("USB", StringComparison.OrdinalIgnoreCase)
                && deviceId.Contains("VID_04A9", StringComparison.OrdinalIgnoreCase))
            {
                var friendlyName = WpdPtpTransport.GetDeviceFriendlyName(deviceId) ?? "Canon Camera";
                yield return (deviceId, friendlyName);
            }
        }
    }

    /// <summary>
    /// Reads which body is at <paramref name="wpdDeviceId"/> WITHOUT opening a PTP session: one <c>GetDeviceInfo</c>
    /// (0x1001), which PTP allows with no session open. Nothing on the camera changes (no <c>OpenSession</c>, no
    /// remote mode, no event mode).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is what makes a body recognisable when it is plugged into another USB port. The WPD id that
    /// <see cref="EnumerateWpdCameras"/> returns is the Windows device instance, and on a body that reports no USB serial
    /// (an EOS 6D) Windows builds it from the hub and the hub port, so the same camera has a different id on every port.
    /// The serial this returns is the body's own.
    /// </para>
    /// <para>
    /// Measured on an EOS 6D: about 7 ms to open the device and 21 ms to read. It is not free of interference, though:
    /// while another program streamed live view from the same body, 2 of 12 such reads coincided with one live view frame
    /// failing (<c>InternalError</c>, the next frame fine). PTP runs one command at a time, so a read that lands on
    /// another client's command can make that command fail. Read once per device, remember the answer, and do not read a
    /// camera you are already driving (its session already reports <see cref="SerialNumber"/>). The call is bounded by
    /// the transport's 15 s command deadline.
    /// </para>
    /// </remarks>
    /// <returns>
    /// The body's model and serial, or null when the camera answered but reported no serial, or did not answer
    /// <c>GetDeviceInfo</c> successfully. An id WPD cannot open throws, as <see cref="ConnectWpd"/> does.
    /// </returns>
    [SupportedOSPlatform("windows")]
    public static async Task<CanonBodyIdentity?> ReadWpdIdentityAsync(string wpdDeviceId, CancellationToken ct = default)
    {
        await using var transport = new WpdPtpTransport(wpdDeviceId);
        await transport.ConnectAsync(ct).ConfigureAwait(false);

        var ptp = new PtpSession(transport);
        var (response, data) = await ptp.SendCommandReceiveDataAsync(PtpOperationCode.GetDeviceInfo, ct).ConfigureAwait(false);

        return response.IsSuccess && PtpDeviceInfo.TryParse(data, out var info) && info.SerialNumber.Length > 0
            ? new CanonBodyIdentity(info.Model, info.SerialNumber)
            : null;
    }

    public async Task<EdsError> OpenSessionAsync(CancellationToken ct = default)
    {
        _logger.LogDebug("Opening PTP session via {Transport}", _transport.GetType().Name);
        await _transport.ConnectAsync(ct);
        var result = await _canon.OpenAsync(ct);
        if (result is EdsError.OK)
        {
            _logger.LogInformation("PTP session opened, DeviceId={DeviceId}", DeviceId);
        }
        else
        {
            _logger.LogError("Failed to open PTP session: {Error}", result);
        }
        return result;
    }

    /// <summary>
    /// Opens a PTP session without enabling Canon remote mode.
    /// Use with <see cref="InitiateCaptureAsync"/> for WPD-friendly capture
    /// where the image is saved to card and WPD events fire normally.
    /// </summary>
    public async Task<EdsError> OpenSessionNoRemoteModeAsync(CancellationToken ct = default)
    {
        _logger.LogDebug("Opening PTP session (no remote mode) via {Transport}", _transport.GetType().Name);
        await _transport.ConnectAsync(ct);
        var result = await _canon.OpenNoRemoteModeAsync(ct);
        if (result is EdsError.OK)
        {
            _logger.LogInformation("PTP session opened (no remote mode), DeviceId={DeviceId}", DeviceId);
        }
        else
        {
            _logger.LogError("Failed to open PTP session: {Error}", result);
        }
        return result;
    }

    /// <summary>
    /// Standard PTP InitiateCapture — camera takes picture using its current settings
    /// and saves to card. Works without Canon remote mode.
    /// </summary>
    public async Task<EdsError> InitiateCaptureAsync(CancellationToken ct = default)
    {
        _logger.LogDebug("InitiateCapture (standard PTP)");
        return await _canon.InitiateCaptureAsync(ct);
    }

    /// <summary>Exits Canon remote mode. WPD can then see new objects on the card.</summary>
    public async Task<EdsError> ExitRemoteModeAsync(CancellationToken ct = default)
    {
        var resp = await _canon.SetRemoteModeAsync(0, ct);
        _logger.LogDebug("ExitRemoteMode: {Result}", resp);
        return resp;
    }

    /// <summary>Re-enters Canon remote mode (needed for shutter/bulb/property control).</summary>
    public async Task<EdsError> EnterRemoteModeAsync(CancellationToken ct = default)
    {
        var resp = await _canon.SetRemoteModeAsync(1, ct);
        _logger.LogDebug("EnterRemoteMode: {Result}", resp);
        return resp;
    }

    public async Task<EdsError> CloseSessionAsync(CancellationToken ct = default)
    {
        _logger.LogDebug("Closing PTP session");
        // Before the session goes, not after: a handle only means anything inside it.
        try
        {
            await ReleasePendingTransfersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Go on to the close: a session left open on the body is the worse outcome.
            _logger.LogWarning(ex, "Releasing pending transfers failed; closing the session anyway");
        }

        return await _canon.CloseAsync(ct);
    }

    public async Task<(EdsError Error, uint Value)> GetPropertyAsync(EdsPropertyId id, CancellationToken ct = default)
    {
        var ptpCode = CanonPropertyMap.GetPtpCodeOrThrow(id);

        // Refuse rather than answer with the first four bytes of a string read as an integer, which
        // is what this returned before the map carried a type. It was not a visible failure: the
        // call answered OK with a plausible-looking number.
        if (CanonPropertyMap.TypeOf(id) is var type && type is not CanonPropertyType.UInt32)
        {
            _logger.LogWarning(
                "GetProperty {PropertyId} is a {Type} property — use {Alternative} instead", id, type,
                type is CanonPropertyType.String ? nameof(GetPropertyStringAsync) : nameof(GetPropertyBytesAsync));
            return (EdsError.PropertiesMismatch, 0);
        }

        var (err, value) = await _canon.GetPropertyUInt32Async(ptpCode, ct);
        if (err is not EdsError.OK)
        {
            _logger.LogDebug("GetProperty {PropertyId} failed: {Error}", id, err);
        }
        return (err, value);
    }

    /// <summary>
    /// The full value bytes of a property. Needed for anything the uint32 accessor cannot express —
    /// strings and packed structures, where the first word is meaningless.
    /// </summary>
    /// <param name="refresh">
    /// Bypass the mirror and ask the camera to re-emit the value first. Needed to verify a write:
    /// the camera echoes a written value before deciding whether to keep it.
    /// </param>
    public Task<(EdsError Error, byte[] Value)> GetPropertyBytesAsync(
        EdsPropertyId id, bool refresh = false, CancellationToken ct = default) =>
        _canon.GetPropertyBytesAsync(CanonPropertyMap.GetPtpCodeOrThrow(id), refresh, ct);

    /// <summary>Writes a property whose value is not a scalar — a string, or a packed structure.</summary>
    public Task<EdsError> SetPropertyBytesAsync(
        EdsPropertyId id, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
        _canon.SetPropertyBytesAsync(CanonPropertyMap.GetPtpCodeOrThrow(id), value, ct);

    /// <summary>
    /// Reads a string property — owner, artist, copyright, lens name, body serial.
    /// </summary>
    /// <remarks>
    /// EOS bodies store these as plain null-terminated ASCII, <b>not</b> the PTP length-prefixed
    /// UTF-16 form; see <see cref="CanonPropertyType.String"/> for the corroboration. Trailing bytes
    /// after the terminator are padding and are discarded.
    /// </remarks>
    public async Task<(EdsError Error, string? Value)> GetPropertyStringAsync(
        EdsPropertyId id, bool refresh = false, CancellationToken ct = default)
    {
        var (err, bytes) = await GetPropertyBytesAsync(id, refresh, ct);
        if (err is not EdsError.OK) return (err, null);

        return (EdsError.OK, DecodeAsciiZ(bytes));
    }

    /// <summary>Writes a string property, null-terminated, ASCII.</summary>
    public Task<EdsError> SetPropertyStringAsync(EdsPropertyId id, string value, CancellationToken ct = default)
    {
        // The terminator is part of the value: a body handed an unterminated buffer keeps reading
        // into whatever follows.
        var bytes = new byte[System.Text.Encoding.ASCII.GetByteCount(value) + 1];
        System.Text.Encoding.ASCII.GetBytes(value, bytes);
        return SetPropertyBytesAsync(id, bytes, ct);
    }

    private static string DecodeAsciiZ(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return System.Text.Encoding.ASCII.GetString(end < 0 ? bytes : bytes[..end]);
    }

    public async Task<EdsError> SetPropertyAsync(EdsPropertyId id, uint value, CancellationToken ct = default)
    {
        var ptpCode = CanonPropertyMap.GetPtpCodeOrThrow(id);
        var result = await _canon.SetPropertyUInt32Async(ptpCode, value, ct);
        if (result is not EdsError.OK)
        {
            _logger.LogWarning("SetProperty {PropertyId}={Value} failed: {Error}", id, value, result);
        }
        return result;
    }

    // --- Typed property setters ---

    public Task<EdsError> SetISOAsync(EdsISOSpeed iso, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.ISOSpeed, (uint)iso, ct);

    public Task<EdsError> SetShutterSpeedAsync(EdsTv tv, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.Tv, (uint)tv, ct);

    public Task<EdsError> SetApertureAsync(EdsAv av, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.Av, (uint)av, ct);

    /// <summary>
    /// Sets where captured images go, translating the EDSDK <see cref="EdsSaveTo"/> value to the
    /// Canon PTP CaptureDestination numbering the camera actually expects.
    /// </summary>
    /// <remarks>
    /// Selecting <see cref="EdsSaveTo.Host"/> also reports host free space via PCHDDCapacity
    /// (0x911A). Without that the camera keeps AvailableShots at zero and refuses to release.
    /// </remarks>
    public async Task<EdsError> SetSaveToAsync(EdsSaveTo target, CancellationToken ct = default)
    {
        var (resolveErr, destination) = await ResolveCaptureDestinationAsync(target, ct);
        if (resolveErr is not EdsError.OK) return resolveErr;

        return await SetCaptureDestinationAsync(destination, ct);
    }

    /// <summary>
    /// Sets the Canon PTP CaptureDestination property (0xD11C) directly, using wire values rather
    /// than EDSDK's numbering.
    /// </summary>
    public async Task<EdsError> SetCaptureDestinationAsync(CanonCaptureDestination destination, CancellationToken ct = default)
    {
        var err = await SetPropertyAsync(EdsPropertyId.SaveTo, (uint)destination, ct);
        if (err is not EdsError.OK) return err;

        if (destination is CanonCaptureDestination.Host or CanonCaptureDestination.Both)
        {
            var capacityErr = await _canon.PcHddCapacityAsync(ct: ct);
            if (capacityErr is not EdsError.OK)
                _logger.LogWarning("PCHDDCapacity failed: {Error} — camera may report zero available shots", capacityErr);
        }

        return EdsError.OK;
    }

    /// <summary>
    /// Maps an EDSDK save target onto a wire value, preferring what the camera says it accepts
    /// over a hard-coded number. Only "host" is fixed by the protocol.
    /// </summary>
    private async Task<(EdsError Error, CanonCaptureDestination Destination)> ResolveCaptureDestinationAsync(
        EdsSaveTo target, CancellationToken ct)
    {
        if (target is EdsSaveTo.Host)
            return (EdsError.OK, CanonCaptureDestination.Host);

        var allowed = await GetAllowedValuesAsync(EdsPropertyId.SaveTo, ct);

        if (target is EdsSaveTo.Camera)
        {
            // Anything the body offers that is not "host" is the card slot.
            var cardValue = allowed?.FirstOrDefault(v => v != (uint)CanonCaptureDestination.Host, 0u) ?? 0u;
            return (EdsError.OK, cardValue is 0
                ? CanonCaptureDestination.Card
                : (CanonCaptureDestination)cardValue);
        }

        // Both: no body has been confirmed to accept it, so only use it if this one lists it.
        if (allowed is not null && !allowed.Contains((uint)CanonCaptureDestination.Both))
        {
            _logger.LogWarning(
                "SaveTo=Both is not in the camera's allowed values [{Allowed}] — refusing to guess",
                string.Join(", ", allowed));
            return (EdsError.InvalidParameter, default);
        }
        return (EdsError.OK, CanonCaptureDestination.Both);
    }

    /// <summary>
    /// The values the camera currently accepts for a property, as reported by its
    /// AllowedValuesChanged events. Null when the camera has not described the property — for a
    /// read-only property (AvailableShots, TempStatus) that is normal.
    /// </summary>
    public async Task<uint[]?> GetAllowedValuesAsync(EdsPropertyId id, CancellationToken ct = default)
    {
        if (!CanonPropertyMap.TryGetPtpCode(id, out ushort ptpCode, out _))
            return null;

        var allowed = _canon.Properties.GetAllowedValues(ptpCode);
        if (allowed is not null) return allowed;

        // The description arrives on the event stream like everything else.
        await _canon.DrainEventsAsync(ct);
        return _canon.Properties.GetAllowedValues(ptpCode);
    }

    public Task<EdsError> SetWhiteBalanceAsync(EdsWhiteBalance wb, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.WhiteBalance, (uint)wb, ct);

    public Task<EdsError> SetDriveModeAsync(EdsDriveMode mode, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.DriveMode, (uint)mode, ct);

    /// <summary>
    /// Settings <see cref="TakePictureWithMirrorLockupAsync"/> changed and could not put back yet,
    /// or null when nothing is outstanding.
    /// </summary>
    /// <remarks>
    /// Not a failure. The body refuses property writes while a just-taken frame is still awaiting
    /// <c>TransferComplete</c>, and only the caller can clear that by fetching the image, so the
    /// restore has to happen after they do. Apply it with
    /// <see cref="ApplyPendingMirrorLockupRestoreAsync"/>.
    /// </remarks>
    public CanonPendingRestore? PendingMirrorLockupRestore { get; private set; }

    /// <summary>
    /// Applies whatever <see cref="PendingMirrorLockupRestore"/> is holding. Safe to call when there is
    /// nothing outstanding, and safe to call more than once: anything that lands is cleared.
    /// </summary>
    /// <remarks>
    /// Call this after fetching the frame from a mirror-lockup capture. Leaving it uncalled leaves the
    /// body on a self-timer drive, which delays every later exposure by a few seconds and looks like a
    /// camera fault rather than a leftover setting.
    /// </remarks>
    public async Task<EdsError> ApplyPendingMirrorLockupRestoreAsync(CancellationToken ct = default)
    {
        if (PendingMirrorLockupRestore is not { } pending) return EdsError.OK;

        await _canon.DrainEventsAsync(ct);
        var result = EdsError.OK;
        var (drive, lockup) = (pending.DriveMode, pending.MirrorLockup);

        if (drive is { } wantDrive)
        {
            var err = await SetDriveModeAsync(wantDrive, ct);
            var (_, now) = await GetDriveModeAsync(ct);
            if (now == wantDrive) drive = null;
            else result = err is EdsError.OK ? EdsError.OperationRefused : err;
        }

        if (lockup is { } wantLockup)
        {
            var err = await SetMirrorLockupAsync(
                wantLockup ? EdsMirrorUpSetting.On : EdsMirrorUpSetting.Off, ct);
            if (MirrorLockupEnabled == wantLockup) lockup = null;
            else result = err is EdsError.OK ? EdsError.OperationRefused : err;
        }

        PendingMirrorLockupRestore = drive is null && lockup is null
            ? null
            : new CanonPendingRestore(drive, lockup);

        if (PendingMirrorLockupRestore is not null)
            _logger.LogWarning("Still could not restore {Pending}", PendingMirrorLockupRestore);

        return result;
    }

    /// <summary>
    /// The current drive mode.
    /// </summary>
    public async Task<(EdsError Error, EdsDriveMode Value)> GetDriveModeAsync(CancellationToken ct = default)
    {
        var (err, value) = await GetPropertyAsync(EdsPropertyId.DriveMode, ct);
        return (err, (EdsDriveMode)value);
    }

    /// <summary>
    /// Takes one photograph with the mirror raised and allowed to settle before the shutter opens, for
    /// vibration-sensitive work.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Mirror lockup alone is not enough, and that is the whole reason this method exists.</b> On a
    /// 6D in a single-shot drive mode, an armed release only RAISES the mirror: no picture comes, the
    /// body waits for a second press, and it drops the mirror again 30 s later. Measured 2026-09-30
    /// through TianWen, on a power-cycled body armed at connect with its drive read back as single
    /// shot: no object in 30 s, twice, where this method delivered 14 frames of 14. An earlier note
    /// here said the opposite (a frame in 0.4 s, two presses two frames); the likeliest reading is
    /// that its arm had not taken, since a body can acknowledge a write and keep its setting. Lockup
    /// exposes in a self-timer drive, where the body's own firmware owns raise, settle and expose.
    /// </para>
    /// <para>
    /// So the settle is the body's timer, not a parameter, and cannot be chosen. 0x9128's second
    /// parameter was the standing hope for an arbitrary delay and turned out to select AF versus MF
    /// (and on a 6D to do nothing at all), so there is no known way to ask an EOS for a settle of
    /// one's choosing over PTP. This is the mechanism behind NINA's "mirror lockup delay", except
    /// NINA's is user-configurable and this one is whatever the body offers.
    /// </para>
    /// <para>
    /// The drive value is taken from the body's own allowed list rather than from
    /// <see cref="EdsDriveMode"/>, because that enum is EDSDK's numbering and not necessarily any
    /// given body's: a 450D offers 0x11, which the enum does not name. Measured settles on a 6D are
    /// ~2.9 s for <see cref="EdsDriveMode.Timer_2sec"/> and ~10.3 s for
    /// <see cref="EdsDriveMode.Timer_10sec"/>, so the shorter one is preferred when offered.
    /// </para>
    /// <para>
    /// Returns <see cref="EdsError.OperationRefused"/> without touching the wire when
    /// <see cref="SupportsMirrorLockupCapture"/> is false, or when the body offers no self-timer drive
    /// to supply the settle. The drive mode and the lockup setting are both restored afterwards, so a
    /// caller is not left with a self-timer armed on their camera.
    /// </para>
    /// </remarks>
    /// <param name="preferredTimer">
    /// Which self-timer to use when the body offers more than one. Ignored if the body does not
    /// announce it; the shortest available timer is used instead.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public async Task<EdsError> TakePictureWithMirrorLockupAsync(
        EdsDriveMode preferredTimer = EdsDriveMode.Timer_2sec, CancellationToken ct = default)
    {
        if (!SupportsMirrorLockupCapture)
        {
            _logger.LogError(
                "{Model} keeps mirror lockup as a Custom Function, and such bodies discard every remote "
                + "release while it is armed: no mirror, no event, no image. Measured across nine "
                + "sequences on a 450D. Capture with lockup is not possible over PTP here.",
                Model ?? "This camera");
            return EdsError.OperationRefused;
        }

        // The settle has to come from the body's own timer, so a body without one cannot do this at
        // all. Take the value from what it announces: EdsDriveMode is EDSDK's numbering.
        var allowed = await GetAllowedValuesAsync(EdsPropertyId.DriveMode, ct);
        var timers = (allowed ?? [])
            .Where(v => v is (uint)EdsDriveMode.Timer_2sec or (uint)EdsDriveMode.Timer_10sec
                             or (uint)EdsDriveMode.Timer_10sec_RemoteControl)
            .ToList();

        if (timers.Count is 0)
        {
            _logger.LogError(
                "{Model} announces no self-timer drive mode ({Allowed}), and mirror lockup only engages "
                + "in one — in a single-shot drive the body ignores the raised mirror and simply shoots. "
                + "Refusing rather than delivering a frame that was not taken with lockup.",
                Model ?? "This camera",
                allowed is null ? "none announced" : string.Join(", ", allowed.Select(v => $"0x{v:X}")));
            return EdsError.OperationRefused;
        }

        // Prefer what the caller asked for, then the shortest real settle. Timer_2sec (0x11) measured
        // ~2.9 s against ~10.3 s for Timer_10sec, and 0x07 fired a six-shot burst on a 450D, so it is
        // the last resort rather than a peer.
        var chosen = timers.Contains((uint)preferredTimer) ? (uint)preferredTimer
            : timers.Contains((uint)EdsDriveMode.Timer_2sec) ? (uint)EdsDriveMode.Timer_2sec
            : timers.Contains((uint)EdsDriveMode.Timer_10sec) ? (uint)EdsDriveMode.Timer_10sec
            : timers[0];

        var (driveErr, entryDrive) = await GetDriveModeAsync(ct);

        // Resolve the lockup setting rather than reading a cache that may never have been populated.
        // MirrorLockupEnabled is null until something asks, and a null entry state cannot be compared
        // against afterwards, so "did we put it back" was unanswerable.
        if (MirrorLockupEnabled is null) await GetMirrorUpSettingAsync(ct);
        var lockupWasArmed = MirrorLockupEnabled;

        var armErr = await SetMirrorLockupAsync(EdsMirrorUpSetting.On, ct);
        if (armErr is not EdsError.OK)
        {
            _logger.LogWarning("Could not arm mirror lockup: {Error}", armErr);
            return armErr;
        }

        var setDriveErr = await SetDriveModeAsync((EdsDriveMode)chosen, ct);
        if (setDriveErr is not EdsError.OK)
        {
            _logger.LogWarning("Could not select self-timer drive 0x{Drive:X}: {Error}", chosen, setDriveErr);
            await RestoreAsync();
            return setDriveErr;
        }

        _logger.LogInformation(
            "Mirror-lockup capture: lockup armed, drive 0x{Drive:X} ({Name}). The body owns the "
            + "raise-settle-expose sequence from here, so the settle is its timer and not ours.",
            chosen, (EdsDriveMode)chosen);

        var err = await TakePictureAsync(ct);
        await RestoreAsync();
        return err;

        async Task RestoreAsync()
        {
            // Leave the camera as it was found: a self-timer left armed silently delays every later
            // exposure the caller takes, and an armed lockup changes how the body behaves. Both are
            // side effects that get blamed on the camera rather than on this method.
            //
            // But this cannot be relied on here, and hardware is what established that. Restoring
            // immediately failed on a 6D with both settings left changed, while the identical write a
            // few seconds later succeeded first time. The reason is sequencing, not the write:
            // TakePictureAsync returns when the body finishes the release, which is BEFORE the image
            // arrives, and a frame still awaiting TransferComplete keeps the body refusing property
            // writes. Only the caller can clear that, by fetching the image.
            //
            // So this is a best effort, and whatever it cannot put back is recorded on
            // PendingMirrorLockupRestore for the caller to apply once they have the frame.
            await _canon.DrainEventsAsync(ct);

            var driveToRestore = driveErr is EdsError.OK && (uint)entryDrive != chosen ? entryDrive : (EdsDriveMode?)null;
            var lockupToRestore = lockupWasArmed is not true ? false : (bool?)null;

            if (driveToRestore is { } wantDrive)
            {
                await SetDriveModeAsync(wantDrive, ct);
                var (_, nowDrive) = await GetDriveModeAsync(ct);
                if (nowDrive == wantDrive) driveToRestore = null;
            }

            if (lockupToRestore is false)
            {
                await SetMirrorLockupAsync(EdsMirrorUpSetting.Off, ct);
                if (MirrorLockupEnabled is not true) lockupToRestore = null;
            }

            PendingMirrorLockupRestore = driveToRestore is null && lockupToRestore is null
                ? null
                : new CanonPendingRestore(driveToRestore, lockupToRestore);

            if (PendingMirrorLockupRestore is not null)
                _logger.LogInformation(
                    "Mirror-lockup capture could not restore {Pending} yet, which is normal: the body "
                    + "refuses property writes while the new frame awaits TransferComplete. Call "
                    + "ApplyPendingMirrorLockupRestoreAsync after fetching the image.",
                    PendingMirrorLockupRestore);
        }
    }

    /// <summary>
    /// Enables or disables mirror lockup. Uses the 0xD13A property only when the camera has actually
    /// announced it on the event stream — a 450D answers OK to writes of properties it does not
    /// have, so a bare "try the property, fall back on error" never falls back. Bodies without the
    /// property keep MLU in the Custom Function block; when the body's C.Fn id is known
    /// (<see cref="CanonCustomFunctionId.MirrorLockupIdFor"/>), the setting is written there via
    /// read-modify-write of the whole block, then verified with a fresh read-back.
    /// </summary>
    public async Task<EdsError> SetMirrorLockupAsync(EdsMirrorUpSetting setting, CancellationToken ct = default)
    {
        EdsError err;
        if (IsPropertyAnnounced(EdsPropertyId.MirrorUpSetting))
        {
            err = await SetPropertyAsync(EdsPropertyId.MirrorUpSetting, (uint)setting, ct);
            NoteMirrorLockupSource(customFunction: false);
        }
        else if (CanonCustomFunctionId.MirrorLockupIdFor(Model) is { } cfnId)
        {
            err = await SetCustomFunctionValueAsync(cfnId, (uint)setting, ct);
            NoteMirrorLockupSource(customFunction: true);
        }
        else
        {
            return EdsError.DevicePropNotSupported;
        }

        if (err is EdsError.OK)
        {
            MirrorLockupEnabled = setting is EdsMirrorUpSetting.On;
        }
        return err;
    }

    /// <summary>
    /// Records which of the two homes answered, so <see cref="SupportsMirrorLockupCapture"/> can be
    /// inferred from a write as well as a read — a caller that only ever sets the value should not
    /// have to also read it back before capture knows to refuse.
    /// </summary>
    private void NoteMirrorLockupSource(bool customFunction) => MirrorLockupIsCustomFunction = customFunction;

    /// <summary>
    /// Whether the camera itself has announced this property on the event stream. The write path
    /// must branch on this rather than on a write's response code — a 450D ACKs writes of properties
    /// it does not have.
    /// </summary>
    private bool IsPropertyAnnounced(EdsPropertyId id) =>
        _canon.Properties.TryGetValue(CanonPropertyMap.GetPtpCodeOrThrow(id), out _);

    private async Task<(EdsError Error, uint Value)> GetCustomFunctionValueAsync(uint cfnId, CancellationToken ct)
    {
        var (blockErr, block) = await GetCustomFunctionBlockAsync(ct);
        if (blockErr is not EdsError.OK) return (blockErr, 0);
        return block?.GetValue(cfnId) is { } value ? (EdsError.OK, value) : (EdsError.DevicePropNotSupported, 0);
    }

    /// <summary>Read-modify-write of the whole C.Fn block, verified — see <see cref="VerifyCustomFunctionWriteAsync"/>.</summary>
    private async Task<EdsError> SetCustomFunctionValueAsync(uint cfnId, uint value, CancellationToken ct)
    {
        var (blockErr, block) = await GetCustomFunctionBlockAsync(ct);
        if (blockErr is not EdsError.OK || block is null || !block.SetValue(cfnId, value))
            return blockErr is EdsError.OK ? EdsError.DevicePropNotSupported : blockErr;

        var err = await SetCustomFunctionBlockAsync(block, ct);
        _logger.LogDebug("C.Fn 0x{Id:X4} = {Value}: {Error}", cfnId, value, err);

        if (err is EdsError.OK)
        {
            err = await VerifyCustomFunctionWriteAsync(cfnId, value, ct);
        }
        return err;
    }

    /// <summary>
    /// A C.Fn block write cannot be trusted from its response code alone — the same body answers OK
    /// even to property writes it ignores outright, and gphoto2 has no C.Fn write path to compare
    /// against. So give the camera a moment to apply (or discard) the change and read the block back
    /// fresh, bypassing the cache; a value the camera kept is a real success, anything else is
    /// <see cref="EdsError.OperationRefused"/> (change it in the camera menu instead).
    /// </summary>
    private async Task<EdsError> VerifyCustomFunctionWriteAsync(uint cfnId, uint expected, CancellationToken ct)
    {
        await Task.Delay(CfnRevertWindow, _time, ct);

        var (verifyErr, block) = await _canon.GetCustomFunctionBlockAsync(refresh: true, ct);
        if (verifyErr is not EdsError.OK || block?.GetValue(cfnId) is not { } applied)
            return verifyErr is EdsError.OK ? EdsError.OperationRefused : verifyErr;

        if (applied == expected) return EdsError.OK;

        _logger.LogWarning(
            "C.Fn 0x{Id:X4} write did not stick — the camera reverted to {Value}. This body only changes it via the menu.",
            cfnId, applied);
        return EdsError.OperationRefused;
    }

    /// <summary>How long the camera gets to revert an unaccepted C.Fn write; ~2 s observed on a 450D.</summary>
    private static readonly TimeSpan CfnRevertWindow = TimeSpan.FromSeconds(2.5);

    public Task<EdsError> SetAFModeAsync(EdsAFMode mode, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.AFMode, (uint)mode, ct);

    /// <summary>
    /// Sets high-ISO noise reduction. Bodies without the 0xD178 property (450D) keep it in the C.Fn
    /// block as a two-state Off/On, so the four-level value is translated by meaning:
    /// <see cref="EdsHighIsoNR.Disable"/> → Off, anything else → On.
    /// </summary>
    public async Task<EdsError> SetHighIsoNRAsync(EdsHighIsoNR nr, CancellationToken ct = default)
    {
        if (IsPropertyAnnounced(EdsPropertyId.NoiseReduction))
            return await SetPropertyAsync(EdsPropertyId.NoiseReduction, (uint)nr, ct);

        if (CanonCustomFunctionId.HighIsoNrIdFor(Model) is { } cfnId)
            return await SetCustomFunctionValueAsync(cfnId, nr is EdsHighIsoNR.Disable ? 0u : 1u, ct);

        return EdsError.DevicePropNotSupported;
    }

    public Task<EdsError> SetColorTemperatureAsync(uint kelvin, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.ColorTemperature, kelvin, ct);

    /// <summary>Sets the auto power-off timeout. Set to 0 to disable (keep camera awake for long sessions).</summary>
    /// <remarks>
    /// <para>
    /// <b>An EOS 6D refuses this outright.</b> It reports 0xD114 fine, announces <i>no</i> allowed
    /// values for it, and answers <see cref="EdsError.DeviceBusy"/> to every write — measured with
    /// the event queue drained, under UILock, and in live view, writing a value that differed from
    /// the one held. So on that body auto power-off is a camera-menu setting and this method cannot
    /// change it.
    /// </para>
    /// <para>
    /// Note the failure is indistinguishable from a transient one by response code alone, which is
    /// how it went unnoticed: a harness logged "AutoPowerOff=off = DeviceBusy" on every run and it
    /// read as noise. To keep a body awake use <see cref="KeepDeviceOnAsync"/> (0x911D), which works.
    /// Only the 6D has been probed; a 450D may well behave differently.
    /// </para>
    /// </remarks>
    public Task<EdsError> SetAutoPowerOffAsync(uint seconds, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.AutoPowerOffSetting, seconds, ct);

    public Task<EdsError> SetEvfDepthOfFieldPreviewAsync(EdsEvfDepthOfFieldPreview preview, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.Evf_DepthOfFieldPreview, (uint)preview, ct);

    // --- Typed property getters ---

    public async Task<(EdsError Error, EdsISOSpeed Value)> GetISOAsync(CancellationToken ct = default)
    { var (e, v) = await GetPropertyAsync(EdsPropertyId.ISOSpeed, ct); return (e, (EdsISOSpeed)v); }

    public async Task<(EdsError Error, EdsTv Value)> GetShutterSpeedAsync(CancellationToken ct = default)
    { var (e, v) = await GetPropertyAsync(EdsPropertyId.Tv, ct); return (e, (EdsTv)v); }

    public async Task<(EdsError Error, EdsAv Value)> GetApertureAsync(CancellationToken ct = default)
    { var (e, v) = await GetPropertyAsync(EdsPropertyId.Av, ct); return (e, (EdsAv)v); }

    public async Task<(EdsError Error, EdsAEMode Value)> GetAEModeAsync(CancellationToken ct = default)
    { var (e, v) = await GetPropertyAsync(EdsPropertyId.AEMode, ct); return (e, (EdsAEMode)v); }

    /// <summary>See <see cref="SetHighIsoNRAsync"/> for the C.Fn translation on 450D-class bodies.</summary>
    public async Task<(EdsError Error, EdsHighIsoNR Value)> GetHighIsoNRAsync(CancellationToken ct = default)
    {
        var (e, v) = await GetPropertyAsync(EdsPropertyId.NoiseReduction, ct);
        if (e is EdsError.OK || CanonCustomFunctionId.HighIsoNrIdFor(Model) is not { } cfnId)
            return (e, (EdsHighIsoNR)v);

        var (cfnErr, cfnValue) = await GetCustomFunctionValueAsync(cfnId, ct);
        return cfnErr is EdsError.OK
            ? (EdsError.OK, cfnValue == 0 ? EdsHighIsoNR.Disable : EdsHighIsoNR.Standard)
            : (e, (EdsHighIsoNR)v);
    }

    public async Task<(EdsError Error, uint Kelvin)> GetColorTemperatureAsync(CancellationToken ct = default) =>
        await GetPropertyAsync(EdsPropertyId.ColorTemperature, ct);

    /// <summary>Number of shots remaining at current quality/card capacity. Read-only.</summary>
    public async Task<(EdsError Error, uint Shots)> GetAvailableShotsAsync(CancellationToken ct = default) =>
        await GetPropertyAsync(EdsPropertyId.AvailableShots, ct);

    /// <summary>Current auto power-off timeout in seconds. 0 = disabled.</summary>
    public async Task<(EdsError Error, uint Seconds)> GetAutoPowerOffAsync(CancellationToken ct = default) =>
        await GetPropertyAsync(EdsPropertyId.AutoPowerOffSetting, ct);

    /// <summary>Sensor/body temperature status. Value encoding is camera-specific.</summary>
    public async Task<(EdsError Error, uint Value)> GetTempStatusAsync(CancellationToken ct = default) =>
        await GetPropertyAsync(EdsPropertyId.TempStatus, ct);

    /// <summary>
    /// Whether the camera can autofocus at all right now, and why not if it cannot.
    /// </summary>
    /// <remarks>
    /// Worth asking before <see cref="AutoFocusLiveViewAsync"/>, which does not report the absence of
    /// a focus motor as an error: on a telescope it answers <c>OK</c> and does nothing. Note the
    /// release paths (<see cref="TakePictureAsync"/>, <see cref="PressShutterHalfwayAsync"/>) do not
    /// autofocus at all on the body measured, so this says nothing about whether they will work.
    /// <para>
    /// Verified on an EOS 6D across all three configurations. <see cref="EdsPropertyId.AFMode"/>
    /// (0xD108) tracks the <b>lens's own AF/MF switch</b>, reading <see cref="EdsAFMode.ManualFocus"/>
    /// when it is at MF. Note that value is <i>not</i> in the property's allowed-value list, which
    /// offers only One-Shot / AI Servo / AI Focus — allowed values are what a client may write, not
    /// the values the property can report, and reading the list as the latter is what made this look
    /// undetectable at first.
    /// </para>
    /// <para>
    /// <b>Lens presence comes from <c>LensStatus</c> (0xD1A8)</b>, 1 with a lens and 0 without on an
    /// EOS R6 and an EOS 6D (issue #28, 2026-11-14), and from the name only on a body that does not
    /// report it. The name alone is not enough: an R6 gives a Sigma 35mm F1.4 DG HSM Art an empty
    /// name while it autofocuses with it. Nor is the focus mode: a bare mount read One-Shot on a 6D
    /// on 2026-08-03 and <see cref="EdsAFMode.ManualFocus"/> on a 6D and an R6 on 2026-11-14.
    /// </para>
    /// <para>
    /// Both readings come from the property cache, which follows a lens change only while events are
    /// drained (the event pump, or any other call that reads them).
    /// </para>
    /// </remarks>
    public async Task<(EdsError Error, CanonFocusState State)> GetFocusStateAsync(CancellationToken ct = default)
    {
        var present = await GetLensPresentAsync(ct);
        var (nameErr, nameBytes) = await GetPropertyBytesAsync(EdsPropertyId.LensName, ct: ct);
        var (modeErr, mode) = await GetPropertyAsync(EdsPropertyId.AFMode, ct);

        var err = nameErr is not EdsError.OK ? nameErr : modeErr;
        return (err, new CanonFocusState(
            LensName: nameErr is EdsError.OK ? CanonLens.Name(nameBytes, present) : null,
            FocusMode: (EdsAFMode)mode,
            LensPresent: present));
    }

    /// <summary>
    /// Whether a lens is fitted, from <c>LensStatus</c> (0xD1A8): null when the body does not report
    /// it, or reports something other than 0 or 1. A failed read is null too, never an error: the
    /// callers fall back to the lens name.
    /// </summary>
    private async Task<bool?> GetLensPresentAsync(CancellationToken ct)
    {
        var (err, status) = await _canon.GetPropertyUInt32Async(CanonLens.LensStatusCode, ct);
        return CanonLens.Present(err is EdsError.OK ? status : null);
    }

    /// <summary>
    /// The files one release writes - type, size and compression of each - decoded from <c>ImageFormat</c> (0xD120).
    /// See <see cref="CanonImageFormat"/> for the layout.
    /// </summary>
    /// <remarks>
    /// <see cref="GetPropertyAsync"/> on <see cref="EdsPropertyId.ImageQuality"/> keeps answering the first word, which
    /// is only the number of files. An EOS R6 with a menu open on its screen answers
    /// <see cref="EdsError.DevicePropNotSupported"/> here until the menu is closed: a passing state, not a missing
    /// property. Bytes that do not follow the layout answer <see cref="EdsError.PropertiesMismatch"/>.
    /// </remarks>
    public async Task<(EdsError Error, IReadOnlyList<CanonImageFormatEntry> Images)> GetImageFormatAsync(CancellationToken ct = default)
    {
        var (err, bytes) = await GetPropertyBytesAsync(EdsPropertyId.ImageQuality, ct: ct);
        if (err is not EdsError.OK) return (err, []);
        return CanonImageFormat.TryDecode(bytes, out var images) ? (EdsError.OK, images) : (EdsError.PropertiesMismatch, []);
    }

    /// <summary>libgphoto2 <c>PTP_DPC_CANON_EOS_ShutterCounter</c>; EDSDK has no property for it.</summary>
    private const ushort ShutterCounterCode = 0xD1AC;

    /// <summary>
    /// Shutter actuations, from 0xD1AC. Read-only. A 6D reports it only in its session-open dump: it pushes
    /// no update after a release and a later request brings nothing, so this is the count when the
    /// session opened. A body that never reports it (an EOS R6, even when asked) answers
    /// <see cref="EdsError.DevicePropNotSupported"/>.
    /// </summary>
    public async Task<(EdsError Error, uint? Count)> GetShutterCountAsync(CancellationToken ct = default)
    {
        await _canon.RequestDevicePropValueAsync(ShutterCounterCode, ct);
        await _canon.DrainEventsAsync(ct);
        return _canon.Properties.TryGetValue(ShutterCounterCode, out uint count)
            ? (EdsError.OK, count)
            : (EdsError.DevicePropNotSupported, null);
    }

    /// <summary>
    /// The attached lens, as the body names it: empty when it gives no name. Read-only.
    /// </summary>
    /// <remarks>
    /// An EOS R6 sends the name of a Sigma 35mm F1.4 DG HSM Art behind a 0 byte
    /// (<c>00 "35mm"</c>, where a 6D sends <c>"35mm"</c>). That byte is skipped when
    /// <c>LensStatus</c> (0xD1A8) says a lens is fitted, and only then: on a bare mount a 0 leads
    /// too, and the bytes after it are the previous lens's name on a 6D and non-text bytes on an R6
    /// (issue #28). <see cref="GetPropertyStringAsync"/> on
    /// <see cref="EdsPropertyId.LensName"/> still stops at the first 0.
    /// </remarks>
    public async Task<(EdsError Error, string? Value)> GetLensNameAsync(CancellationToken ct = default)
    {
        var (err, bytes) = await GetPropertyBytesAsync(EdsPropertyId.LensName, ct: ct);
        if (err is not EdsError.OK) return (err, null);

        var present = await GetLensPresentAsync(ct);
        return (EdsError.OK, CanonLens.Name(bytes, present) ?? "");
    }

    /// <summary>
    /// The body serial from property 0xD1AF. <see cref="SerialNumber"/> reports the same thing from
    /// GetDeviceInfo; this is the independent second source.
    /// </summary>
    public Task<(EdsError Error, string? Value)> GetBodyIdAsync(CancellationToken ct = default) =>
        GetPropertyStringAsync(EdsPropertyId.BodyIDEx, ct: ct);


    /// <summary>
    /// Takes a single photograph. Returns when the body has finished the release, which is before the
    /// image arrives: watch <see cref="ObjectAdded"/> for that.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This does not autofocus</b>, on an EOS 6D at least, even though it issues a half press
    /// before the full one. Measured rather than assumed: with a lens at AF, deliberately defocused
    /// first, the delivered frame is exactly as soft as one released with no focus command, while
    /// calling <see cref="AutoFocusLiveViewAsync"/> beforehand recovers focus and scores 1.9x higher
    /// on the same measure. Call that explicitly if focus matters. Neither the response code nor the
    /// release duration distinguishes the two cases.
    /// </para>
    /// <para>
    /// Refuses with <see cref="EdsError.OperationRefused"/>, before anything reaches the wire, when
    /// mirror lockup is armed on a body that discards releases in that state: see
    /// <see cref="SupportsMirrorLockupCapture"/>.
    /// </para>
    /// </remarks>
    public async Task<EdsError> TakePictureAsync(CancellationToken ct = default)
    {
        _logger.LogDebug("Taking picture");

        if (MirrorLockupRefusal() is { } refused) return refused;

        // Clear the event queue first — the camera reports busy and can drop the release if it
        // still has records waiting to be read.
        await _canon.DrainEventsAsync(ct);

        // DIGIC III bodies (450D, 40D, 1000D era) have no RemoteReleaseOn/Off pair — only the
        // single-shot RemoteRelease (0x910F), which fires outright with no half-press stage. Verified
        // on a 450D, whose operation list carries 0x910F and omits 0x9128/0x9129.
        if (!_canon.SupportsRemoteReleasePair)
        {
            _logger.LogDebug("Body has no RemoteReleaseOn (0x9128); using single-shot RemoteRelease (0x910F)");
            if (MirrorLockupEnabled == true)
                _logger.LogWarning("Mirror lockup is enabled — a 450D silently ignores RemoteRelease in this mode; expect no exposure");
            var singleShot = await _canon.RemoteReleaseAsync(ct);
            if (singleShot is not EdsError.OK)
                _logger.LogWarning("RemoteRelease failed: {Error}", singleShot);
            return singleShot;
        }

        if (MirrorLockupEnabled == true)
        {
            var (_, drive) = await GetDriveModeAsync(ct);
            if (drive is not (EdsDriveMode.Timer_2sec or EdsDriveMode.Timer_10sec or EdsDriveMode.Timer_10sec_RemoteControl))
            {
                _logger.LogWarning(
                    "Mirror lockup is armed and the drive is {Drive}: on a 6D such a release only raises the mirror, and "
                    + "no picture comes (the mirror drops again 30 s later). TakePictureWithMirrorLockupAsync is the "
                    + "capture that exposes with lockup.", drive);
            }
        }

        // Half press, full press, let go of both, and let go of whatever was pressed whatever answered after it
        // (ShutterPresses): a press left held had the body answer DeviceBusy to every write.
        //
        // The half press is NOT an autofocus, despite libgphoto2 naming 0x9128's second parameter AF/MF:
        // on a 6D this sequence demonstrably does not focus. Measured with a lens at AF, defocused by
        // a known amount first and judged on the delivered CR2's sharpness, it comes back exactly as
        // soft as a release with no focus command at all, while an explicit 0x9154 recovers focus and
        // scores 1.9x higher. See the 0x9128 section in CLAUDE.md.
        return await ShutterPresses.ReleaseAsync(
            mode => _canon.RemoteReleaseOnAsync(mode, ct),
            mode => _canon.RemoteReleaseOffAsync(mode, ct));
    }

    /// <summary>
    /// Half-presses the shutter button (0x9128 with param 1). Release it with
    /// <see cref="ReleaseShutterAsync"/>.
    /// </summary>
    /// <remarks>
    /// <b>Do not treat this as an autofocus trigger.</b> A physical half press drives the phase-detect
    /// AF sensor, but the PTP equivalent did not focus on the one body measured: an EOS 6D with a lens
    /// at AF, defocused first, delivered a frame no sharper than one released with no focus command.
    /// Use <see cref="AutoFocusLiveViewAsync"/> (0x9154) to actually focus, and
    /// <see cref="GetFocusStateAsync"/> to find out whether focusing is possible at all.
    /// </remarks>
    public Task<EdsError> PressShutterHalfwayAsync(CancellationToken ct = default) =>
        _canon.RemoteReleaseOnAsync(0x01, ct);

    public Task<EdsError> ReleaseShutterAsync(CancellationToken ct = default) =>
        _canon.RemoteReleaseOffAsync(0x01, ct);

    /// <summary>
    /// Starts a bulb exposure. Requires the physical mode dial set to B (Bulb).
    /// Returns <see cref="EdsError.OperationRefused"/> if not in Bulb mode.
    /// Call <see cref="BulbEndAsync"/> to finish the exposure.
    /// </summary>
    public Task<EdsError> BulbStartAsync(CancellationToken ct = default)
    {
        _logger.LogDebug("Bulb start");
        // Bulb is discarded by mirror lockup exactly as an ordinary release is — verified on a 450D,
        // where an armed body emits no BulbExposureTime ticks at all, so the exposure never begins.
        // Refusing here rather than at BulbEnd keeps a caller from timing a counter against nothing.
        if (MirrorLockupRefusal() is { } refused) return Task.FromResult(refused);
        return _canon.BulbStartAsync(ct);
    }

    public Task<EdsError> BulbEndAsync(CancellationToken ct = default)
    {
        _logger.LogDebug("Bulb end");
        return _canon.BulbEndAsync(ct);
    }

    public Task<EdsError> EnableMirrorLockupAsync(CancellationToken ct = default) =>
        SetMirrorLockupAsync(EdsMirrorUpSetting.On, ct);

    public Task<EdsError> DisableMirrorLockupAsync(CancellationToken ct = default) =>
        SetMirrorLockupAsync(EdsMirrorUpSetting.Off, ct);

    /// <summary>
    /// Last known mirror-lockup setting, from whichever source answered — the 0xD13A property or the
    /// C.Fn block. Null until <see cref="GetMirrorUpSettingAsync"/> or a set has run.
    /// </summary>
    /// <remarks>
    /// Also the "can I even shoot remotely?" signal on C.Fn bodies: a 450D silently ignores
    /// RemoteRelease (0x910F) while mirror lockup is enabled — the command answers OK, no mirror
    /// moves, no event is emitted, no exposure happens. Remote MLU capture is not possible there;
    /// disable lockup for tethered shooting.
    /// </remarks>
    public bool? MirrorLockupEnabled { get; private set; }

    /// <summary>
    /// Current mirror-lockup state. Bodies without the 0xD1BF property cannot report the mirror's
    /// actual position; they fall back to
    /// <see cref="EdsMirrorLockupState.Enable"/>/<see cref="EdsMirrorLockupState.Disable"/> derived
    /// from the setting, wherever that setting happens to live. No press-counting inference: on a
    /// 450D remote releases do nothing at all while lockup is on (see
    /// <see cref="MirrorLockupEnabled"/>), so a guessed "mirror up" would be wrong.
    /// </summary>
    /// <remarks>
    /// Whether a body keeps mirror lockup as a property or as a Custom Function is not the caller's
    /// problem, so this resolves the setting itself rather than reporting failure and leaving them to
    /// discover that <see cref="GetMirrorUpSettingAsync"/> had to be called first. It used to only
    /// consult the cache, which is null until something else populates it — so on every C.Fn body
    /// (a 450D, for one) the obvious call answered <see cref="EdsError.DevicePropNotSupported"/> and
    /// looked like the feature was missing.
    /// </remarks>
    public async Task<(EdsError Error, EdsMirrorLockupState State)> GetMirrorLockupStateAsync(CancellationToken ct = default)
    {
        var (err, val) = await GetPropertyAsync(EdsPropertyId.MirrorLockUpState, ct);
        if (err is EdsError.OK) return (err, (EdsMirrorLockupState)val);

        if (MirrorLockupEnabled is null)
        {
            // Populates MirrorLockupEnabled from the property or the C.Fn block, whichever answers.
            var (settingErr, _) = await GetMirrorUpSettingAsync(ct);
            if (settingErr is not EdsError.OK) return (settingErr, (EdsMirrorLockupState)val);
        }

        return MirrorLockupEnabled switch
        {
            true => (EdsError.OK, EdsMirrorLockupState.Enable),
            false => (EdsError.OK, EdsMirrorLockupState.Disable),
            null => (err, (EdsMirrorLockupState)val),
        };
    }

    /// <summary>
    /// Current mirror-lockup setting. Tries the 0xD13A property first, then the C.Fn block on bodies
    /// whose id is known — see <see cref="SetMirrorLockupAsync"/>.
    /// </summary>
    public async Task<(EdsError Error, EdsMirrorUpSetting Setting)> GetMirrorUpSettingAsync(CancellationToken ct = default)
    {
        var (err, val) = await GetPropertyAsync(EdsPropertyId.MirrorUpSetting, ct);
        if (err is EdsError.OK) MirrorLockupIsCustomFunction = false;

        if (err is not EdsError.OK && CanonCustomFunctionId.MirrorLockupIdFor(Model) is { } cfnId)
        {
            var (cfnErr, cfnValue) = await GetCustomFunctionValueAsync(cfnId, ct);
            if (cfnErr is EdsError.OK)
            {
                (err, val) = (EdsError.OK, cfnValue);
                MirrorLockupIsCustomFunction = true;
            }
        }

        if (err is EdsError.OK) MirrorLockupEnabled = val != 0;
        return (err, (EdsMirrorUpSetting)val);
    }

    /// <summary>
    /// Where this body keeps its mirror-lockup setting: <c>true</c> for the Custom Function block,
    /// <c>false</c> for the <see cref="EdsPropertyId.MirrorUpSetting"/> property, null until one of
    /// them has answered.
    /// </summary>
    /// <remarks>
    /// Also the best available predictor of whether remote capture works at all with lockup armed —
    /// see <see cref="SupportsMirrorLockupCapture"/>.
    /// </remarks>
    public bool? MirrorLockupIsCustomFunction { get; private set; }

    /// <summary>
    /// Whether a remote release can be expected to produce an exposure while mirror lockup is armed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is no capability bit for this, so it is inferred from where the setting lives: bodies
    /// that keep mirror lockup as a Custom Function are the older ones, and on those the firmware
    /// discards remote releases entirely while it is armed. Measured on a 450D across nine sequences
    /// — single release, double release, three self-timer drive modes, and four bulb arrangements —
    /// every one silent, against controls that exposed. A 6D, which has the real
    /// <see cref="EdsPropertyId.MirrorUpSetting"/> property, exposes with lockup in a self-timer drive
    /// (<see cref="TakePictureWithMirrorLockupAsync"/>); in a single-shot drive its armed release only
    /// raises the mirror, which <see cref="TakePictureAsync"/> warns of. NINA draws the
    /// same line and refuses with the same advice ("turn MLU off under the camera's Custom Function
    /// menu"), which is independent corroboration from an EDSDK-based client.
    /// </para>
    /// <para>
    /// It is a heuristic over two measured bodies, not a documented rule, so it is overridable: set
    /// it explicitly to force capture through on a body where it is wrong. Erring toward refusal is
    /// deliberate — the alternative is what this SDK used to do, which is answer OK to a release the
    /// camera silently threw away and leave the caller waiting for an image that never comes.
    /// </para>
    /// </remarks>
    public bool SupportsMirrorLockupCapture
    {
        get => _supportsMirrorLockupCapture ?? MirrorLockupIsCustomFunction is not true;
        set => _supportsMirrorLockupCapture = value;
    }

    private bool? _supportsMirrorLockupCapture;

    /// <summary>
    /// The refusal shared by every capture entry point, or null when the release should go ahead.
    /// </summary>
    private EdsError? MirrorLockupRefusal()
    {
        if (MirrorLockupEnabled is not true || SupportsMirrorLockupCapture) return null;

        _logger.LogError(
            "{Model} is configured with mirror lockup on, but it does not support mirror-lockup "
            + "exposures over PTP: the camera answers OK and then does nothing at all — no mirror, no "
            + "event, no image. Turn mirror lockup off (Custom Function menu) for exposures to "
            + "succeed, or set SupportsMirrorLockupCapture if this body is an exception.",
            Model ?? "This camera");
        return EdsError.OperationRefused;
    }

    // --- Custom Function block (older cameras) ---

    /// <summary>
    /// Reads the packed Custom Function data block from the camera.
    /// On older bodies, settings like LENR and mirror lockup live here instead of as direct properties.
    /// Use <see cref="CanonCustomFunctionId"/> for well-known function IDs.
    /// </summary>
    public async Task<(EdsError Error, CanonCustomFunctionBlock? Block)> GetCustomFunctionBlockAsync(CancellationToken ct = default) =>
        await _canon.GetCustomFunctionBlockAsync(refresh: false, ct);

    /// <summary>
    /// Reads the Custom Function block, with <paramref name="refresh"/> asking the camera to emit it
    /// afresh (0x9127, then a drain) instead of answering from the event cache. Needed to see a change
    /// made in the camera's own menu on a body that does not announce one by itself.
    /// </summary>
    public async Task<(EdsError Error, CanonCustomFunctionBlock? Block)> GetCustomFunctionBlockAsync(bool refresh, CancellationToken ct = default) =>
        await _canon.GetCustomFunctionBlockAsync(refresh, ct);

    /// <summary>
    /// Writes a modified Custom Function data block back to the camera.
    /// Read the block first with <see cref="GetCustomFunctionBlockAsync"/>, modify via
    /// <see cref="CanonCustomFunctionBlock.SetValue"/>, then write back.
    /// </summary>
    public Task<EdsError> SetCustomFunctionBlockAsync(CanonCustomFunctionBlock block, CancellationToken ct = default) =>
        _canon.SetCustomFunctionBlockAsync(block, ct);

    /// <summary>
    /// Drives the lens focus motor by the specified step. Requires live view to be active.
    /// </summary>
    public Task<EdsError> DriveLensAsync(EdsDriveLensStep step, CancellationToken ct = default) =>
        _canon.DriveLensAsync(step, ct);

    /// <summary>
    /// Queries the camera for the original filename of a captured object (e.g. "IMG_1234.CR2", "IMG_1234.CR3").
    /// Uses Canon GetObjectInfo (0x9103). Call after receiving an ObjectAdded event.
    /// </summary>
    public async Task<(EdsError Error, string? FileName)> GetObjectFileNameAsync(uint objectHandle, CancellationToken ct = default) =>
        await _canon.GetObjectInfoAsync(objectHandle, ct);

    /// <summary>Downloads the JPEG thumbnail for an object. Much faster than full CR2/CR3 download.</summary>
    public async Task<(EdsError Error, byte[] JpegData)> GetThumbAsync(uint objectHandle, CancellationToken ct = default) =>
        await _canon.GetThumbAsync(objectHandle, ct);

    public Task<EdsError> DownloadAsync(uint objectHandle, Stream destination, CancellationToken ct = default) =>
        _canon.GetObjectAsync(objectHandle, destination, ct);

    public async Task<EdsError> TransferCompleteAsync(uint objectHandle, CancellationToken ct = default)
    {
        lock (_pendingHostTransfers) _pendingHostTransfers.Remove(objectHandle);
        return await _canon.TransferCompleteAsync(objectHandle, ct);
    }

    /// <summary>
    /// Handles announced by <see cref="CanonEventType.RequestObjectTransfer"/> that nobody has
    /// finished with yet — frames the body is holding in its own RAM on our behalf.
    /// </summary>
    /// <remarks>
    /// Only the host-destination families are tracked. A card-destination frame belongs to the card
    /// and costs the body nothing to leave alone; a host-destination one occupies it until
    /// <see cref="TransferCompleteAsync"/> arrives, and enough of them will stop it releasing at all.
    /// </remarks>
    private readonly HashSet<uint> _pendingHostTransfers = [];

    /// <summary>
    /// Hands back every frame the body is still holding for us. Best-effort and never throws: this
    /// runs on the way out, where the useful outcome is a camera left able to shoot.
    /// </summary>
    private async Task ReleasePendingTransfersAsync(CancellationToken ct)
    {
        uint[] pending;
        lock (_pendingHostTransfers)
        {
            if (_pendingHostTransfers.Count is 0) return;
            pending = [.. _pendingHostTransfers];
            _pendingHostTransfers.Clear();
        }

        _logger.LogWarning(
            "Closing with {Count} host-destination frame(s) the camera is still holding; releasing them. "
            + "A caller that takes an ObjectAdded handle must call TransferCompleteAsync when done — "
            + "leaving them makes the body answer DeviceBusy to later releases.", pending.Length);

        foreach (var handle in pending)
        {
            try
            {
                await _canon.TransferCompleteAsync(handle, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "TransferComplete for orphaned handle 0x{Handle:X8} failed", handle);
            }
        }
    }

    /// <summary>Cancels an in-progress transfer. Use when a download is stuck or unwanted.</summary>
    public Task<EdsError> CancelTransferAsync(uint objectHandle, CancellationToken ct = default) =>
        _canon.CancelTransferAsync(objectHandle, ct);

    /// <summary>Resets a failed transfer so it can be retried.</summary>
    public Task<EdsError> ResetTransferAsync(uint objectHandle, CancellationToken ct = default) =>
        _canon.ResetTransferAsync(objectHandle, ct);

    /// <summary>
    /// What <c>Evf_OutputDevice</c> read before live view started, for <see cref="StopLiveViewAsync"/>
    /// to put back. Null when it was never read, or was read with frames already going to the host.
    /// </summary>
    private uint? _evfOutputBeforeLiveView;

    /// <summary>
    /// Starts live view, adding the host to whatever the body's display already shows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Evf_OutputDevice</c> is a bit mask and this writes <c>current | PC</c>. A DSLR at rest
    /// reads 0 and gets <see cref="EdsEvfOutputDevice.PC"/> alone: mirror up, its own screen dark. A
    /// mirrorless body reads <see cref="EdsEvfOutputDevice.TFT"/> and keeps its display, which
    /// matters: an EOS R6 given PC alone ignores its wired remote and its own dial and buttons
    /// (issue #21). Use the overload that takes the output to choose it yourself.
    /// </para>
    /// <para>
    /// <b>On PC alone a DSLR's own shutter button does nothing either.</b> Measured on an EOS 6D with
    /// a control either side: a press on the body exposed with live view off and at
    /// <c>TFT | PC</c>, and did nothing at PC. The default stays as it is, because a dark rear screen
    /// is what a body on a telescope wants; a caller who needs the body's controls during live view
    /// passes <c>EdsEvfOutputDevice.TFT | EdsEvfOutputDevice.PC</c> to the other overload.
    /// </para>
    /// <para>
    /// The value read here is what <see cref="StopLiveViewAsync"/> writes back.
    /// </para>
    /// </remarks>
    public Task<EdsError> StartLiveViewAsync(CancellationToken ct = default) =>
        StartLiveViewAsync(output: null, ct);

    /// <summary>
    /// Starts live view with exactly this output, in place of "the host as well as what the body
    /// shows now".
    /// </summary>
    /// <param name="output">
    /// Must include <see cref="EdsEvfOutputDevice.PC"/> or <see cref="EdsEvfOutputDevice.PC_Small"/>,
    /// or no frame would ever reach the host; anything else answers
    /// <see cref="EdsError.InvalidParameter"/>. <see cref="EdsEvfOutputDevice.PC"/> alone darkens a
    /// mirrorless body's display and, on an EOS R6, stops its controls and wired remote responding
    /// until live view stops.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public Task<EdsError> StartLiveViewAsync(EdsEvfOutputDevice output, CancellationToken ct = default) =>
        CanonEvfOutput.SendsToHost((uint)output)
            ? StartLiveViewAsync((uint?)output, ct)
            : Task.FromResult(EdsError.InvalidParameter);

    private async Task<EdsError> StartLiveViewAsync(uint? output, CancellationToken ct)
    {
        // Mirrors libgphoto2's camera_capture_preview order for EOS bodies. Two steps beyond just
        // "output to PC":
        // - EVF mode must be 1 first, set only when it is not already (a redundant set costs a
        //   DeviceBusy round trip).
        // - KeepDeviceOn afterwards — gphoto2: "Otherwise the camera will auto-shutdown". A body
        //   whose live-view subsystem powers down mid-stream does not answer GetViewFinderData with
        //   an error, it stops answering entirely and takes the USB session with it.
        var (modeErr, mode) = await GetPropertyAsync(EdsPropertyId.Evf_Mode, ct);
        if (modeErr is EdsError.OK && mode != 1)
        {
            var setMode = await SetPropertyAsync(EdsPropertyId.Evf_Mode, 1, ct);
            if (setMode is not EdsError.OK and not EdsError.DeviceBusy) return setMode;
        }

        // Read before writing: the value at rest differs by body (0 on a 6D, 1 on an R6), it decides
        // what to write now, and it is the only thing a stop can correctly put back.
        var (readErr, reading) = await GetPropertyAsync(EdsPropertyId.Evf_OutputDevice, ct);
        uint? current = readErr is EdsError.OK ? reading : null;
        _evfOutputBeforeLiveView = CanonEvfOutput.Remember(current, _evfOutputBeforeLiveView);

        var target = output ?? CanonEvfOutput.StartValue(current);
        _logger.LogDebug(
            "StartLiveView: Evf_OutputDevice reads {Current}, writing {Target}",
            current is { } c ? (EdsEvfOutputDevice)c : null, (EdsEvfOutputDevice)target);

        var err = await SetPropertyAsync(EdsPropertyId.Evf_OutputDevice, target, ct);
        if (err is not EdsError.OK) return err;

        await _canon.KeepDeviceOnAsync(ct);

        return await _canon.InitiateViewfinderAsync(ct);
    }

    public async Task<(EdsError Error, byte[] JpegData)> GetLiveViewFrameAsync(CancellationToken ct = default) =>
        await _canon.GetViewfinderDataAsync(ct);

    /// <summary>
    /// Every record in a live-view frame, image and undecoded metadata alike. For identifying what
    /// the body puts alongside the picture; the records already identified are decoded by
    /// <see cref="GetLiveViewFrameAndInfoAsync"/>.
    /// </summary>
    public async Task<(EdsError Error, IReadOnlyList<CanonViewfinderRecord> Records)> GetLiveViewRecordsAsync(
        CancellationToken ct = default)
    {
        var (err, envelope) = await _canon.GetViewfinderEnvelopeAsync(ct);
        return err is EdsError.OK
            ? (EdsError.OK, CanonViewfinderFrame.ParseRecords(envelope))
            : (err, []);
    }

    /// <summary>
    /// One live-view frame with what the body says about it, from a single envelope fetch: the
    /// magnification, the magnifier rect, the image origin and shown size, the sensor size and the
    /// AF state. See <see cref="CanonEvfFrameInfo"/>.
    /// </summary>
    /// <remarks>
    /// Every other metadata read (<see cref="GetEvfZoomRectAsync"/>, <see cref="GetEvfHistogramAsync"/>)
    /// fetches an envelope of its own and drops its JPEG, and the body is the limiter at about 20
    /// frames a second, so each costs the stream a frame. This one does not. <c>Jpeg</c> is a slice of
    /// the envelope, not a copy, and is empty when the poll found no frame (the body answers
    /// <c>ObjectNotReady</c> between frames, roughly every other poll).
    /// </remarks>
    /// <param name="ct">Cancellation.</param>
    public async Task<(EdsError Error, ReadOnlyMemory<byte> Jpeg, CanonEvfFrameInfo Info)> GetLiveViewFrameAndInfoAsync(
        CancellationToken ct = default)
    {
        var requested = _time.GetTimestamp();
        var (err, envelope) = await _canon.GetViewfinderEnvelopeAsync(ct);
        if (err is not EdsError.OK || envelope.Length is 0) return (err, ReadOnlyMemory<byte>.Empty, default);

        var jpeg = CanonViewfinderFrame.Decode(envelope, out var info);
        if (info.MadeAt is { } madeAt) LearnFrameClock(requested, madeAt);
        return (EdsError.OK, jpeg, info);
    }

    // Host time minus body time, in ticks: the smallest (request time - record 10) of any frame read
    // through GetLiveViewFrameAndInfoAsync, a pan's own reads included. GetLiveViewFrameAsync and
    // the other readers do not feed it. A frame made before its request gives at least the true
    // offset, so the freshest such frame sets it. Its error can go either way (issue #30):
    // - Late: a session that has seen only stale frames (an R6 over PTP/IP handed out frames up to
    //   9.6 s old) reads made times late, so a frame made just before a pan can pass as made after
    //   it, which is how every frame was judged before.
    // - Early: a frame the body makes while its own poll is in flight gives up to that poll's
    //   length less, so made times read early. A pan's first frames can then be taken for its
    //   start, and a pan the body clamps runs out the settle timeout.
    // This timestamp and a pan's send time are both taken before PtpSession's half-duplex gate, so
    // a GetEvent in flight widens both errors. It is never reset: a body clock set back mid-session
    // would leave every later frame "made before", and every verified pan to a clamped target would
    // run out its timeout. long.MaxValue until a frame with record 10 arrives.
    private long _frameClockOffsetTicks = long.MaxValue;

    private void LearnFrameClock(long requested, TimeSpan madeAt)
    {
        var offset = (HostTime(requested) - madeAt).Ticks;
        var seen = Interlocked.Read(ref _frameClockOffsetTicks);
        while (offset < seen)
        {
            var was = Interlocked.CompareExchange(ref _frameClockOffsetTicks, offset, seen);
            if (was == seen) break;
            seen = was;
        }
    }

    private TimeSpan HostTime(long timestamp) => _time.GetElapsedTime(0, timestamp);

    /// <summary>
    /// When a frame was made, on the host clock, or null when it carries no record 10 or no offset
    /// has been learnt yet.
    /// </summary>
    private TimeSpan? MadeOnHost(CanonEvfFrameInfo info) =>
        info.MadeAt is { } madeAt && Interlocked.Read(ref _frameClockOffsetTicks) is var offset && offset != long.MaxValue
            ? madeAt + TimeSpan.FromTicks(offset)
            : null;

    // --- Live view magnification ---
    //
    // Zoom is the DSLR planetary/focusing regime: at 5x or 10x the live feed is a near-1:1-pixel
    // crop of a small sensor region rather than a downscaled whole frame. Both of these are
    // *operations* (0x9158 / 0x9159), not property writes — EDSDK models them as the properties
    // Evf_Zoom (0x507) and Evf_ZoomPosition (0x508), and no such PTP property exists.

    /// <summary>True when the body advertises live-view magnification (0x9158).</summary>
    public bool SupportsEvfZoom => _canon.SupportsEvfZoom;

    /// <summary>True when the body advertises panning the magnified crop (0x9159).</summary>
    public bool SupportsEvfZoomPosition => _canon.SupportsEvfZoomPosition;

    /// <summary>True when the body advertises live-view autofocus (0x9154).</summary>
    public bool SupportsLiveViewAutoFocus => _canon.SupportsDoAf;

    /// <summary>
    /// Sets the live-view magnification. Live view must already be running.
    /// </summary>
    public Task<EdsError> SetEvfZoomAsync(
        CanonEvfZoom zoom, bool verify = true, CancellationToken ct = default) =>
        SetEvfZoomAsync((uint)zoom, verify, ct);

    /// <summary>
    /// Sets the live-view magnification to a raw value, for a body that offers a factor
    /// <see cref="CanonEvfZoom"/> does not name.
    /// </summary>
    /// <param name="verify">
    /// Read the zoom rect back and answer <see cref="EdsError.OperationRefused"/> when the camera
    /// took no notice. On by default: this operation is one of the ones that ACKs unconditionally,
    /// and the caller cannot otherwise tell. Costs up to a second of frame polling. Turn it off for
    /// a body already known to honour zoom, or when live view is not streaming.
    /// </param>
    /// <remarks>
    /// A 6D measured with the factor as a <b>threshold</b> rather than an exact value: 1–4 give 1×,
    /// 5–8 give 5×, 10 and above give 10×. Ask for what you want and read
    /// <see cref="GetEvfZoomRectAsync"/> for what you got.
    /// </remarks>
    public async Task<EdsError> SetEvfZoomAsync(uint zoom, bool verify = true, CancellationToken ct = default)
    {
        // Read where the crop is before asking it to move. Needed because IsMagnified alone cannot
        // mark a change between two magnified levels: going 5x -> 10x, the flag is already true, so a
        // stale pre-zoom frame satisfies it instantly and a body that ignored the step still passes.
        var before = verify ? await GetEvfZoomRectAsync(ct) : null;

        var err = await _canon.EvfZoomAsync(zoom, ct);
        if (err is not EdsError.OK)
        {
            _logger.LogWarning("SetEvfZoom({Zoom}) failed: {Error}", zoom, err);
            return err;
        }

        if (!verify) return EdsError.OK;

        // Wait for the rect to REACH the expected state rather than sampling one frame: the body
        // takes about a second to apply a zoom and keeps streaming pre-zoom frames meanwhile, so a
        // single read reliably catches the old rect and calls a working zoom refused.
        var want = zoom > 1;
        var steppingBetweenLevels = want && before is { IsMagnified: true };
        var startWidth = before?.Width ?? 0;
        var rect = await WaitForZoomRectAsync(
            steppingBetweenLevels
                ? r => r.IsMagnified && r.Width != startWidth
                : r => r.IsMagnified == want,
            ZoomSettleTimeout, ct);

        if (rect is null)
        {
            // No frame arrived, so there is no evidence either way. Refusing here would be the
            // mistake this whole method exists to prevent, one level up.
            _logger.LogDebug("SetEvfZoom({Zoom}): no live-view frame to verify against", zoom);
            return EdsError.OK;
        }

        // Both magnified and the crop never moved. Two indistinguishable causes: the body ignored the
        // request, or the factor collapsed onto the step already in force (a 6D gives 5x for anything
        // in 5-8, so asking 6 while at 5 legitimately changes nothing). Neither can be told from the
        // other without a per-body factor table, which CLAUDE.md forbids guessing at, so this reports
        // OK and says why rather than inventing a refusal.
        if (steppingBetweenLevels && rect.Value.Width == startWidth)
            _logger.LogInformation(
                "SetEvfZoom({Zoom}): the crop stayed {Rect}. Either the body ignored the step, or that "
                + "value maps to the factor already in force. Read GetEvfZoomRectAsync for the truth.",
                zoom, rect.Value);

        if (zoom > 1 && !rect.Value.IsMagnified)
        {
            var (_, afMode) = await GetPropertyAsync(EdsPropertyId.Evf_AFMode, ct);
            _logger.LogError(
                "{Model} accepted zoom {Zoom} and stayed at full frame ({Rect}). The known cause is "
                + "the live-view AF method: Evf_AFMode is {AfMode}, and {Blocking} silently disables "
                + "magnification on a body with a lens attached. Try {Alternative}.",
                Model ?? "The camera", zoom, rect.Value, (CanonEvfAfSystem)afMode,
                nameof(CanonEvfAfSystem.LiveFace), nameof(CanonEvfAfSystem.Live));
            return EdsError.OperationRefused;
        }

        return EdsError.OK;
    }

    /// <summary>
    /// The zoom rect as the body reports it (record 18): the origin of the image sent and the size
    /// of the area shown — the trustworthy account of whether a zoom took effect. Null when no frame
    /// arrives, or when the body does not describe its zoom rect.
    /// </summary>
    /// <remarks>
    /// At 10× this is the 5× origin with the 10× size, because the 10× JPEG is still the 5× image
    /// (an EOS 6D and an EOS R6, issue #21); see <see cref="CanonEvfZoomRect"/>. For where the
    /// magnifier sits, and so where a pan landed at any magnification, read
    /// <see cref="CanonEvfFrameInfo.Magnifier"/> from <see cref="GetLiveViewFrameAndInfoAsync"/>,
    /// which also keeps the frame.
    /// </remarks>
    /// <param name="ct">Cancellation.</param>
    public Task<CanonEvfZoomRect?> GetEvfZoomRectAsync(CancellationToken ct = default) =>
        WaitForZoomRectAsync(_ => true, ZoomReadTimeout, ct);

    /// <summary>
    /// The camera's own exposure histogram for the current live-view frame — the only live metering
    /// an EOS offers over PTP. Null when no frame arrives in time, or when the body sends no
    /// histogram record.
    /// </summary>
    /// <remarks>
    /// Requires live view to be running. There is no PTP operation that reports a metered exposure
    /// value, so on a body whose dial is at <see cref="EdsAEMode.Manual"/> — where nothing
    /// compensates for a bad guess — this is how to find out whether a frame is exposed without
    /// spending a shutter actuation to look.
    /// </remarks>
    /// <param name="ct">Cancellation.</param>
    public async Task<CanonEvfHistogram?> GetEvfHistogramAsync(CancellationToken ct = default)
    {
        // Same reason WaitForZoomRectAsync polls: roughly half of all live-view reads answer
        // "no frame yet" on the bodies measured, so one read is not a reading.
        var started = _time.GetTimestamp();
        while (true)
        {
            var (err, records) = await GetLiveViewRecordsAsync(ct);
            if (err is EdsError.OK && records.Count > 0
                && CanonViewfinderFrame.TryGetHistogram([.. records]) is { } histogram)
                return histogram;

            if (_time.GetElapsedTime(started) >= ZoomReadTimeout) return null;
            await Task.Delay(TimeSpan.FromMilliseconds(50), _time, ct);
        }
    }

    /// <summary>How long a zoom change is given to show up in the rect before it counts as ignored.</summary>
    private static readonly TimeSpan ZoomSettleTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Budget for simply reading the current rect — enough to outlast a few empty polls.</summary>
    private static readonly TimeSpan ZoomReadTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Polls live view until the zoom rect satisfies <paramref name="settled"/>, returning the last
    /// rect seen if it never does. Roughly half of all live-view reads answer "no frame yet" on the
    /// bodies measured, so any single read is unreliable on its own.
    /// </summary>
    private async Task<CanonEvfZoomRect?> WaitForZoomRectAsync(
        Func<CanonEvfZoomRect, bool> settled, TimeSpan timeout, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        CanonEvfZoomRect? last = null;

        while (true)
        {
            var (err, records) = await GetLiveViewRecordsAsync(ct);
            if (err is EdsError.OK && records.Count > 0
                && CanonViewfinderFrame.TryGetZoomRect([.. records]) is { } rect)
            {
                last = rect;
                if (settled(rect)) return rect;
            }

            if (_time.GetElapsedTime(started) >= timeout) return last;
            await Task.Delay(TimeSpan.FromMilliseconds(100), _time, ct);
        }
    }

    /// <summary>The live-view AF method. Gates magnification — see <see cref="CanonEvfAfSystem"/>.</summary>
    public async Task<(EdsError Error, CanonEvfAfSystem Value)> GetEvfAfSystemAsync(CancellationToken ct = default)
    {
        var (err, value) = await GetPropertyAsync(EdsPropertyId.Evf_AFMode, ct);
        return (err, (CanonEvfAfSystem)value);
    }

    /// <summary>
    /// Sets the live-view AF method. Set this to <see cref="CanonEvfAfSystem.Live"/> before zooming:
    /// the factory default on at least a 6D is <see cref="CanonEvfAfSystem.LiveFace"/>, which
    /// silently blocks magnification.
    /// </summary>
    public Task<EdsError> SetEvfAfSystemAsync(CanonEvfAfSystem system, CancellationToken ct = default) =>
        SetPropertyAsync(EdsPropertyId.Evf_AFMode, (uint)system, ct);

    /// <summary>
    /// Moves the magnified crop across the sensor.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Coordinates are the body's own sensor-coordinate space, and the units differ across
    /// generations: libgphoto2 measured "approx 64 pixel steps on the EOS 1000D". Treat a value as
    /// calibrated only against the zoom rect the viewfinder envelope reports on the same body; do
    /// not carry a constant between models.
    /// </para>
    /// <para>
    /// <b>A pan at 1× is accepted.</b> This corrects what was written here before, that the range
    /// collapses to <c>[0, 0]</c> at 1× (arithmetic, never sent). Sent on an EOS 6D and an EOS R6
    /// (issue #21), (1000,1000) at 1× moves the magnifier rect (record 13) and, in 1-point AF, the AF
    /// frame (record 8) there, clamped by the body to its AF area, while the zoom rect (record 18)
    /// stays the whole sensor. The position persists across zoom changes.
    /// </para>
    /// <para>
    /// <b>In <see cref="CanonEvfAfSystem.Live"/> this is also the autofocus point</b>, because the
    /// magnification frame and the AF frame are the same rectangle. So a pan left over from earlier
    /// in a session silently redirects every later <see cref="AutoFocusLiveViewAsync"/> call, which
    /// still answers <c>OK</c> while focusing on whatever happens to be under the stale position.
    /// That cost a debugging session: a frame parked in the bottom-right corner had AF hunting on the
    /// corner of the room, and centring it moved the live-view JPEG from 112K to 138K. If focus
    /// matters and the position is not known, set it rather than inherit it.
    /// </para>
    /// <para>
    /// <b>An EOS R6 drops a pan sent just after zooming out to 1×.</b> It answers <c>OK</c> and the
    /// magnifier never moves. Timed from the call of <c>SetEvfZoomAsync(1, verify: false)</c> from 5×
    /// to the pan's answer, no pan answered at 10–54 ms landed (0 of 17, WPD raw ioctl), nor at
    /// 18–64 ms over PTP/IP (0 of 19); every pan answered at 68–125 ms landed (34 of 34), and at
    /// 67–143 ms over PTP/IP (41 of 41); at 55–66 ms over WPD raw ioctl, 3 of 9 did (issue #46). A 6D
    /// lands it 4 times in 4 at 3–4 ms (issue #30, <c>FC.SDK.Diagnostics zoompan</c>). A verified
    /// pan that the body dropped
    /// waits out its 3 s timeout and answers <c>OK</c> with the whole-sensor rect, as every 1× pan
    /// does; only <see cref="CanonEvfFrameInfo.Magnifier"/> read afterwards shows that the magnifier
    /// did not move (from the code: a dropped verified pan was not timed). Zoom with the default
    /// <c>verify</c>, which waits for the 1× frame, before panning: a pan sent right after such a
    /// zoom from 5× landed 20 times in 20 on an R6 over WPD raw ioctl (<c>pan</c>, check C1).
    /// </para>
    /// </remarks>
    /// <param name="verify">
    /// Wait for the move to appear in the magnifier rect (record 13), or in the zoom rect when the
    /// body sends no record 13, and return the zoom rect of that frame. On by default: frames made
    /// before the move keep arriving after it (on an R6 over PTP/IP, up to 2.7 s after they were made
    /// in one run and 9.6 s on a congested link), so an immediate read reports the <i>previous</i>
    /// position — which looks exactly like a pan that did not work. When the body stamps its frames
    /// (record 10, <see cref="CanonEvfFrameInfo.MadeAt"/>), only a frame made after the command can
    /// settle the call; one made before it only updates where the pan started. The two clocks are
    /// matched on frames read through <see cref="GetLiveViewFrameAndInfoAsync"/>, this call's own
    /// reads included. The body still takes its own time to show a pan, inside the 3 s timeout:
    /// 60–120 ms on an R6 over WPD raw ioctl and 150–270 ms over PTP/IP, 140–350 ms on a 6D over WPD
    /// raw ioctl (about 300 ms at 5×, issue #30). <b>A pan sent within that delay after an
    /// unverified one can still settle on the earlier pan's landing</b>, since the body makes that
    /// frame after the command: a 6D's capture in issue #30 has one, made 26 ms after a pan sent
    /// 306 ms after an unverified one. Verify each pan, or wait that delay out, before the next.
    /// Settling on record 13 is what makes a 1× pan return at once: on record 18, which does not
    /// move at 1×, it waited out the whole 3 s timeout (3021–3144 ms on an R6 and a 6D over WPD raw
    /// ioctl before; 151–408 ms after).
    /// At 1× the returned rect is the whole sensor; the magnifier is in
    /// <see cref="CanonEvfFrameInfo.Magnifier"/>.
    /// </param>
    public async Task<(EdsError Error, CanonEvfZoomRect? Landed)> SetEvfZoomPositionAsync(
        uint x, uint y, bool verify = true, CancellationToken ct = default)
    {
        var start = verify
            ? await WaitForFrameInfoAsync(i => i.Magnifier is not null || i.ImageOrigin is not null, ZoomReadTimeout, ct)
            : null;
        var before = start is { } s ? CanonViewfinderFrame.ZoomRectOf(s) : null;

        // Clamp into the range the body will even look at. Measured on a 6D: a coordinate up to
        // (sensor - crop) is accepted and then clamped inwards by the body itself, but anything
        // beyond that is DISCARDED — the axis silently keeps its previous value, which reads exactly
        // like a pan that did not work. Asking for "the far corner" with a large number therefore
        // moves nothing at all, so the far corner is computed here instead.
        if (before is { IsMagnified: true } b)
        {
            var (maxX, maxY) = (b.SensorWidth - b.Width, b.SensorHeight - b.Height);
            if (x > maxX || y > maxY)
            {
                _logger.LogDebug(
                    "SetEvfZoomPosition({X},{Y}) is outside the pannable range; asking for ({CX},{CY})",
                    x, y, Math.Min(x, maxX), Math.Min(y, maxY));
                (x, y) = (Math.Min(x, maxX), Math.Min(y, maxY));
            }
        }

        var sent = HostTime(_time.GetTimestamp());
        var err = await _canon.EvfZoomPositionAsync(x, y, ct);
        if (err is not EdsError.OK)
        {
            _logger.LogWarning("SetEvfZoomPosition({X},{Y}) failed: {Error}", x, y, err);
            return (err, null);
        }

        if (!verify) return (EdsError.OK, null);

        // Settled on the magnifier rect (record 13) when the body sends it: a pan moves it at every
        // magnification, where the zoom rect (record 18) stays the whole sensor at 1x and used to run
        // the whole settle timeout out. See CanonViewfinderFrame.PanSettled.
        //
        // A frame made before the command went out cannot show the pan, wherever it arrives: it
        // only says where the magnifier was, so it becomes the start instead. Over PTP/IP an R6 hands
        // out frames up to 2.7 s after it made them (9.6 s on a congested link), and judged on
        // arrival alone an earlier pan's landing passed for this one's (5 false settles in 40 pans
        // replayed over PTP/IP, issue #30). An earlier pan's landing that the body makes after the
        // command still passes; see the verify remarks. A body without record 10 is judged on
        // arrival, as before.
        var from = start ?? default;
        var settled = await WaitForFrameInfoAsync(i =>
        {
            if (MadeOnHost(i) is { } made && made < sent)
            {
                from = i;
                return false;
            }
            return CanonViewfinderFrame.PanSettled(from, i, x, y);
        }, ZoomSettleTimeout, ct);

        if (settled?.Magnifier is { } m && (m.X != x || m.Y != y))
            _logger.LogDebug("SetEvfZoomPosition({X},{Y}) clamped to ({LX},{LY})", x, y, m.X, m.Y);

        return (EdsError.OK, settled is { } info ? CanonViewfinderFrame.ZoomRectOf(info) : null);
    }

    /// <summary>
    /// Polls live view until a frame's information satisfies <paramref name="settled"/>, returning
    /// the last information seen if none does, or null when no frame arrived at all.
    /// </summary>
    private async Task<CanonEvfFrameInfo?> WaitForFrameInfoAsync(
        Func<CanonEvfFrameInfo, bool> settled, TimeSpan timeout, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        CanonEvfFrameInfo? last = null;

        while (true)
        {
            var (err, _, info) = await GetLiveViewFrameAndInfoAsync(ct);
            if (err is EdsError.OK && (info.Magnifier is not null || info.ImageOrigin is not null))
            {
                last = info;
                if (settled(info)) return info;
            }

            if (_time.GetElapsedTime(started) >= timeout) return last;
            await Task.Delay(TimeSpan.FromMilliseconds(100), _time, ct);
        }
    }

    /// <summary>
    /// Runs contrast-detect autofocus on the live-view image (0x9154).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The only focus command measured to work over PTP.</b> This used to be described as the
    /// live-view counterpart to a mirror-path half press, implying
    /// <see cref="PressShutterHalfwayAsync"/> focused too. It does not, on an EOS 6D: only 0x9154
    /// moves the lens, and it does so by 1.9x on a sharpness measure where the release paths score
    /// the same as no focus command at all.
    /// </para>
    /// <para>
    /// Returns when the camera accepts the command, not when focus is achieved. That distinction
    /// matters: tearing down live view while a hunt is still running left a 6D answering
    /// <see cref="EdsError.DeviceBusy"/> to every release for three minutes. Watch the event stream,
    /// and call <see cref="CancelAutoFocusAsync"/> before stopping live view; on an EOS R6 a cancel
    /// sent later, even in a new session, still ends the refused writes described in its remarks:
    /// the next start answered OK, in 3 runs of 3 (issue #60).
    /// </para>
    /// </remarks>
    public async Task<EdsError> AutoFocusLiveViewAsync(CancellationToken ct = default)
    {
        if (!_canon.SupportsDoAf)
        {
            _logger.LogWarning("{Model} does not advertise live-view autofocus (0x9154)", Model ?? "This camera");
            return EdsError.NotSupported;
        }

        var err = await _canon.DoAfAsync(ct);
        if (err is not EdsError.OK)
            _logger.LogWarning("AutoFocusLiveView failed: {Error}", err);
        return err;
    }

    /// <summary>
    /// Stops live view and puts <c>Evf_OutputDevice</c> back to what it read before
    /// <see cref="StartLiveViewAsync(CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// That value differs by body: a DSLR reads 0 at rest and a mirrorless body
    /// <see cref="EdsEvfOutputDevice.TFT"/>. Writing TFT to both, as this did before 3.3, left an
    /// EOS 6D with live view running on its own screen (issue #21). TFT is still the answer when the
    /// state at rest is unknown and the body is sending frames to the host, since a body left on PC
    /// alone can stop answering its buttons. A body that is not sending to the host, and that this
    /// object never started, is left as it is.
    /// </remarks>
    public async Task<EdsError> StopLiveViewAsync(CancellationToken ct = default)
    {
        var err = await _canon.TerminateViewfinderAsync(ct);

        var (readErr, reading) = await GetPropertyAsync(EdsPropertyId.Evf_OutputDevice, ct);
        var target = CanonEvfOutput.StopValue(
            _evfOutputBeforeLiveView, readErr is EdsError.OK ? reading : null);

        // Not folded into the result, as before: a caller asks "did live view stop", and the
        // write's own failure is already logged by SetPropertyAsync.
        var restored = target is not { } value
            || await SetPropertyAsync(EdsPropertyId.Evf_OutputDevice, value, ct) is EdsError.OK;

        // Forget the value at rest only once it is back. A refused write leaves the body sending to
        // the host, and the next start would otherwise read that, remember nothing, and have its
        // stop fall back to TFT: a 6D ended on 1 that way after a stop that did not take.
        if (restored) _evfOutputBeforeLiveView = null;

        return err;
    }

    /// <summary>
    /// Starts the background GetEvent pump. Strongly recommended for the whole session on EOS
    /// bodies: property values only ever arrive through this stream, and an undrained event queue
    /// makes the camera answer <see cref="EdsError.DeviceBusy"/> to property writes.
    /// </summary>
    public void StartEventPolling(TimeSpan? interval = null)
    {
        if (_poller is not null) return;

        _poller = new EventPoller(_canon, interval ?? DefaultPollInterval, OnPollerLost, time: _time);
        _poller.Start();
    }

    public async Task StopEventPollingAsync()
    {
        if (_poller is null) return;
        await _poller.DisposeAsync();
        _poller = null;
    }

    /// <summary>
    /// Polls GetEvent until the camera has nothing queued, refreshing the property mirror and
    /// firing the corresponding events. Returns the number of records processed. Call this before
    /// a property write if the background poller is not running.
    /// </summary>
    public Task<int> DrainEventsAsync(CancellationToken ct = default) => _canon.DrainEventsAsync(ct);

    /// <summary>
    /// True for every event family that means "an image exists and here is its handle".
    /// </summary>
    /// <remarks>
    /// Which one a body sends is decided by the capture destination, and a caller waiting for a
    /// picture cannot act on the difference: <see cref="CanonEventType.ObjectAddedEx"/> announces a
    /// frame written to the card, <see cref="CanonEventType.RequestObjectTransfer"/> one held in the
    /// body's RAM for the host to fetch. EDSDK raises the same pair
    /// (<c>kEdsObjectEvent_DirItemCreated</c> / <c>kEdsObjectEvent_DirItemRequestTransfer</c>).
    /// <para>
    /// Handling only the card family is what made capture-to-host look like a body that silently
    /// refused to release: on a 450D every exposure really happened and it was the announcement that
    /// got dropped here. Worse than a missed callback — an un-fetched frame occupies the body until
    /// someone calls <see cref="TransferCompleteAsync"/>, so two dropped events were enough to make
    /// it answer <see cref="EdsError.DeviceBusy"/> to every subsequent release and refuse to power
    /// off. A "dead" camera and a whole retracted conclusion about mirror lockup came out of this.
    /// </para>
    /// </remarks>
    internal static bool AnnouncesNewImage(CanonEventType type) => type is
        CanonEventType.ObjectAddedEx or CanonEventType.ObjectAddedEx64
        or CanonEventType.RequestObjectTransfer or CanonEventType.RequestObjectTransfer64;

    private void OnPollerLost(Exception error)
    {
        _logger.LogWarning(error, "Event polling stopped: the transport failed, the camera is gone");
        ConnectionLost?.Invoke(this, new CanonConnectionLostEventArgs(error));
    }

    private void OnCanonEvent(CanonPtpEvent evt)
    {
        if (evt.Type is CanonEventType.PropertyChanged)
            PropertyChanged?.Invoke(this, new CanonPropertyChangedEventArgs((ushort)evt.Param1, evt.Param2));
        else if (AnnouncesNewImage(evt.Type))
        {
            if (evt.Type is CanonEventType.RequestObjectTransfer or CanonEventType.RequestObjectTransfer64)
                lock (_pendingHostTransfers) _pendingHostTransfers.Add(evt.Param1);
            ObjectAdded?.Invoke(this, new CanonObjectAddedEventArgs(evt.Param1));
        }
        else
            StateChanged?.Invoke(this, new CanonStateChangedEventArgs(evt.Type, evt.Param1));
    }

    /// <summary>
    /// Cancels a running autofocus operation (0x9160).
    /// </summary>
    /// <remarks>
    /// Required, not optional, after <see cref="AutoFocusLiveViewAsync"/>: that call returns on
    /// acceptance rather than on focus, and stopping live view with a hunt still in flight left a 6D
    /// answering <see cref="EdsError.DeviceBusy"/> to every release for three minutes. On an EOS R6
    /// the AF locks (the AF frame's <see cref="CanonEvfAfFrame.InFocus"/>) and stays locked until this
    /// call, through a release (record 8 logged in 1 run), and while it does the body refuses
    /// <c>Evf_OutputDevice</c> writes (the stop's restore, and every start), across a new session: for
    /// at least 136 s after a reopen, in 1 run. After this call, sent in the new session, the next
    /// start answered OK, in 3 runs of 3 (issue #60).
    /// </remarks>
    public Task<EdsError> CancelAutoFocusAsync(CancellationToken ct = default) => _canon.AfCancelAsync(ct);

    /// <summary>
    /// Resets a stuck mirror-lockup state (Canon 0x9130), e.g. after an aborted MLU exposure.
    /// </summary>
    public Task<EdsError> ResetMirrorLockupStateAsync(CancellationToken ct = default) =>
        _canon.ResetMirrorLockupStateAsync(ct);

    /// <summary>
    /// Resets the camera's auto-power-off countdown without changing any setting. Cheaper and less
    /// invasive than <see cref="SetAutoPowerOffAsync"/> for keeping a body awake between exposures.
    /// </summary>
    public Task<EdsError> KeepDeviceOnAsync(CancellationToken ct = default) => _canon.KeepDeviceOnAsync(ct);

    /// <summary>
    /// Locks or unlocks the camera's physical controls. Some bodies need the UI locked before they
    /// accept certain property writes.
    /// </summary>
    public Task<EdsError> SetUILockAsync(bool locked, CancellationToken ct = default) =>
        _canon.SetUILockAsync(locked, ct);

    /// <summary>
    /// Reports host free space to the camera (Canon 0x911A). Sent automatically when the capture
    /// destination is set to host; call it again if a long session drives AvailableShots to zero.
    /// </summary>
    public Task<EdsError> ReportHostCapacityAsync(CancellationToken ct = default) => _canon.PcHddCapacityAsync(ct: ct);

    // --- Diagnostics ---

    /// <summary>
    /// Everything the camera has told us about itself through the event stream: PTP property code,
    /// current value, the mapped <see cref="EdsPropertyId"/> when one exists, and the accepted
    /// values when the camera described them.
    /// </summary>
    /// <remarks>
    /// This is the authoritative view of an EOS body's state — richer than
    /// <see cref="EdsPropertyId"/> covers, because the camera reports many codes the SDK has no
    /// name for yet. Drains pending events first so the snapshot is current.
    /// </remarks>
    public async Task<IReadOnlyList<CanonPropertySnapshot>> DumpPropertiesAsync(CancellationToken ct = default)
    {
        await _canon.DrainEventsAsync(ct);

        return [.. _canon.Properties.Snapshot()
            .Select(p => new CanonPropertySnapshot(
                p.PtpCode,
                CanonPropertyMap.TryGetPropertyId(p.PtpCode),
                p.Value,
                p.AllowedValues))];
    }

    /// <summary>
    /// Reads a raw Canon PTP property code, bypassing the <see cref="EdsPropertyId"/> mapping.
    /// For probing codes the SDK does not map yet.
    /// </summary>
    public Task<(EdsError Error, uint Value)> GetRawPropertyAsync(ushort ptpPropertyCode, CancellationToken ct = default) =>
        _canon.GetPropertyUInt32Async(ptpPropertyCode, ct);

    /// <summary>
    /// Writes a raw Canon PTP property code, bypassing the <see cref="EdsPropertyId"/> mapping.
    /// </summary>
    public Task<EdsError> SetRawPropertyAsync(ushort ptpPropertyCode, uint value, CancellationToken ct = default) =>
        _canon.SetPropertyUInt32Async(ptpPropertyCode, value, ct);

    /// <summary>
    /// The values the camera accepts for a raw PTP property code. The raw counterpart to
    /// <see cref="GetAllowedValuesAsync"/> — for a code with no <see cref="EdsPropertyId"/> mapping,
    /// which is where guessing a value space is most tempting and least safe.
    /// </summary>
    public async Task<uint[]?> GetRawAllowedValuesAsync(ushort ptpPropertyCode, CancellationToken ct = default)
    {
        if (_canon.Properties.GetAllowedValues(ptpPropertyCode) is { } known) return known;

        await _canon.RequestDevicePropValueAsync(ptpPropertyCode, ct);
        await _canon.DrainEventsAsync(ct);
        return _canon.Properties.GetAllowedValues(ptpPropertyCode);
    }

    /// <summary>
    /// Reads the full value bytes of a raw Canon PTP property code, bypassing the
    /// <see cref="EdsPropertyId"/> mapping. The byte-level counterpart to
    /// <see cref="GetRawPropertyAsync"/>, for probing a code whose layout is not known yet.
    /// </summary>
    public Task<(EdsError Error, byte[] Value)> GetRawPropertyBytesAsync(
        ushort ptpPropertyCode, bool refresh = false, CancellationToken ct = default) =>
        _canon.GetPropertyBytesAsync(ptpPropertyCode, refresh, ct);

    /// <summary>
    /// Writes arbitrary value bytes to a raw Canon PTP property code, bypassing the
    /// <see cref="EdsPropertyId"/> mapping.
    /// </summary>
    public Task<EdsError> SetRawPropertyBytesAsync(
        ushort ptpPropertyCode, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
        _canon.SetPropertyBytesAsync(ptpPropertyCode, value, ct);

    /// <summary>
    /// Asks the camera to push a property value into the event stream (Canon 0x9127) without
    /// waiting for it. Reads do this on demand; use it directly to pre-warm a batch.
    /// </summary>
    public Task<EdsError> RequestPropertyPushAsync(ushort ptpPropertyCode, CancellationToken ct = default) =>
        _canon.RequestDevicePropValueAsync(ptpPropertyCode, ct);

    /// <summary>Connects the transport without opening a PTP session.</summary>
    public Task ConnectTransportAsync(CancellationToken ct = default) => _transport.ConnectAsync(ct);

    /// <summary>Tests a vendor data-read command. Returns description of result.</summary>
    public async Task<string> TestVendorDataReadAsync(ushort opCode)
    {
        try
        {
            var (resp, data) = await _ptp.SendCommandReceiveDataAsync((PtpOperationCode)opCode, default);
            return $"PTP response=0x{(ushort)resp.Code:X4} dataLen={data.Length}";
        }
        catch (Exception ex)
        {
            return $"Exception: {ex.Message}";
        }
    }

    /// <summary>Tests a standard PTP data-read command with one parameter.</summary>
    public async Task<string> TestStandardDataReadAsync(ushort opCode, uint param)
    {
        try
        {
            var (resp, data) = await _ptp.SendCommandReceiveDataAsync((PtpOperationCode)opCode, default, param);
            if (data.Length > 0)
            {
                var hex = string.Join("", data.Select(b => b.ToString("X2")));
                return $"PTP response=0x{(ushort)resp.Code:X4} dataLen={data.Length} data={hex}";
            }
            return $"PTP response=0x{(ushort)resp.Code:X4} dataLen={data.Length}";
        }
        catch (Exception ex)
        {
            return $"Exception: {ex.Message}";
        }
    }

    /// <summary>Queries WPD MTP EXT supported vendor opcodes or extension description.</summary>
    [SupportedOSPlatform("windows")]
    public string TestWpdMtpExtCommand(uint commandPid)
    {
        if (_transport is not WpdPtpTransport wpd)
            return "Not WPD transport";
        return wpd.TestMtpExtCommand(commandPid);
    }

    /// <summary>Sends a raw PTP no-data command with optional parameters.</summary>
    public async Task<EdsError> SendRawCommandAsync(ushort opCode, params uint[] @params)
    {
        var resp = await _ptp.SendCommandAsync((PtpOperationCode)opCode, default, @params);
        return resp.ToEdsError();
    }

    // --- WPD Content API (hybrid: WPD events + downloads when MTP EXT data-phase fails) ---

    /// <summary>
    /// Whether this camera is connected through Windows Portable Devices — either
    /// <see cref="ConnectWpd"/> or <see cref="ConnectWpdIoctl"/>.
    /// </summary>
    public bool IsWpdTransport => _transport is IMtpExtTransport;

    /// <summary>
    /// Whether the WPD Content API is available — object enumeration, downloads by object ID, and
    /// driver-pushed object-added callbacks.
    /// </summary>
    /// <remarks>
    /// True only for <see cref="ConnectWpd"/>. That API is COM interfaces
    /// (<c>IPortableDeviceContent</c>, <c>IStream</c>) rather than MTP extension commands, so it has
    /// no equivalent below the COM layer and <see cref="ConnectWpdIoctl"/> cannot offer it. Nothing
    /// is lost that matters: the PTP equivalents — <see cref="DownloadAsync"/>,
    /// <see cref="GetObjectFileNameAsync"/>, and <see cref="ObjectAdded"/> off the event pump — work
    /// on every transport.
    /// </remarks>
    public bool SupportsWpdContentApi => _transport is WpdPtpTransport;

    /// <summary>
    /// Registers for WPD object-added events. The callback receives the WPD object ID.
    /// Only works when <see cref="SupportsWpdContentApi"/> is true; use <see cref="ObjectAdded"/>
    /// otherwise.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public void RegisterWpdObjectAddedCallback(Action<string> callback)
    {
        if (_transport is WpdPtpTransport wpd)
        {
            wpd.RegisterObjectAddedCallback(callback);
        }
    }

    /// <summary>Unregisters the WPD object-added callback.</summary>
    [SupportedOSPlatform("windows")]
    public void UnregisterWpdObjectAddedCallback()
    {
        if (_transport is WpdPtpTransport wpd)
        {
            wpd.UnregisterObjectAddedCallback();
        }
    }

    /// <summary>
    /// Downloads a WPD object by its object ID to a stream.
    /// Only works when <see cref="SupportsWpdContentApi"/> is true.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public Task DownloadWpdObjectAsync(string objectId, Stream destination, CancellationToken ct = default)
    {
        if (_transport is not WpdPtpTransport wpd)
            throw new InvalidOperationException(
                "The WPD Content API needs the COM transport (ConnectWpd). Use DownloadAsync, which "
                + "goes through PTP GetObject and works on every transport.");
        return wpd.DownloadObjectAsync(objectId, destination, ct);
    }

    /// <summary>Gets the original filename of a WPD object.</summary>
    [SupportedOSPlatform("windows")]
    public string? GetWpdObjectFileName(string objectId)
    {
        return _transport is WpdPtpTransport wpd ? wpd.GetObjectFileName(objectId) : null;
    }

    /// <summary>
    /// Enumerates all objects (files) on the camera via WPD content API.
    /// Returns list of (objectId, fileName) pairs.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public List<(string ObjectId, string? FileName)> EnumerateWpdObjects(bool forceRefresh = false)
    {
        if (_transport is not WpdPtpTransport wpd)
            return [];
        return wpd.EnumerateObjects(forceRefresh);
    }

    public async ValueTask DisposeAsync()
    {
        // Idempotent: a consumer's own disconnect action and its process-exit cleanup can both get
        // here, and the second pass would stop a poller and close a transport that are already gone.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (_poller is not null) await _poller.DisposeAsync();
        _canon.EventReceived -= OnCanonEvent;
        await _canon.DisposeAsync();
    }
}

/// <summary>
/// One entry from the camera's device-property state, as reported through the event stream.
/// </summary>
/// <param name="PtpCode">Canon PTP property code, e.g. 0xD103 for ISO.</param>
/// <param name="PropertyId">The mapped EDSDK property ID, or null if the SDK has no name for this code.</param>
/// <param name="Value">Current value. Composite properties (strings, structs) report their first word.</param>
/// <param name="AllowedValues">Values the camera accepts, or null if it never described them.</param>
public sealed record CanonPropertySnapshot(
    ushort PtpCode,
    EdsPropertyId? PropertyId,
    uint Value,
    uint[]? AllowedValues)
{
    public override string ToString()
    {
        var name = PropertyId?.ToString() ?? "(unmapped)";
        var allowed = AllowedValues is null
            ? ""
            : $" allowed=[{string.Join(", ", AllowedValues.Select(v => $"0x{v:X}"))}]";
        return $"0x{PtpCode:X4} {name} = 0x{Value:X8} ({Value}){allowed}";
    }
}
