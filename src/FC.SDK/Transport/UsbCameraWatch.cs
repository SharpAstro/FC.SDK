using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpAstro.Usb;

namespace FC.SDK.Transport;

/// <summary>
/// The Canon cameras among the USB devices that come and go. <see cref="UsbDevices.WatchAsync"/> says what is on the bus;
/// this adds when a camera can be connected to and by what name, and leaves out Canon's printers and scanners.
/// </summary>
/// <remarks>
/// A device is on the bus before Windows has started its driver, so one that arrives is looked at again until the system
/// lists it as a camera. It is reported then and not before, and only a camera that was reported is reported as gone. So a
/// caller never has to ask whether a camera it was told of is ready.
/// </remarks>
/// <param name="asCamera">
/// The camera a Canon device is, once it can be connected to. Null before that, and always for what is no camera.
/// </param>
internal sealed class UsbCameraWatch(Func<UsbDevice, CanonUsbCamera?> asCamera, ILogger logger, TimeProvider timeProvider)
{
    /// <summary>How often a device that is not a camera yet is looked at again.</summary>
    internal static readonly TimeSpan LookAgainEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long after its arrival a device may take to become a camera. Windows was done with an EOS 6D within 0.5 s, its
    /// driver to be installed for that socket (USB.Lib's bench, 2026-12-24); the rest is room for a slow computer.
    /// </summary>
    internal static readonly TimeSpan StartsWithin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// What this needs of a <see cref="UsbChange"/>, which carries a tree that only <c>SharpAstro.Usb</c> can build, so a
    /// test could not make one.
    /// </summary>
    internal sealed record BusChange(UsbChangeKind Kind, UsbDevice Device, DateTimeOffset At);

    /// <summary>Canon devices on the bus that are no camera yet.</summary>
    private readonly List<BusChange> _starting = [];

    private readonly Dictionary<string, CanonUsbCamera> _reported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>This computer's cameras, from its own USB bus.</summary>
    /// <exception cref="PlatformNotSupportedException">Neither Windows nor Linux.</exception>
    public static IAsyncEnumerable<CanonUsbChange> OnThisComputerAsync(ILogger logger, TimeProvider timeProvider, CancellationToken ct)
    {
        // No log for the bus: it names every device that comes or goes, often with its serial number, and a phone or a disk
        // has no place in the log a camera's owner is asked to send. This class logs the Canon ones itself.
        var bus = UsbDevices.WatchAsync(NullLogger.Instance, timeProvider)
            .Select(static change => new BusChange(change.Kind, change.Device, change.At));
        var watch = OperatingSystem.IsWindows()
            ? new UsbCameraWatch(OnWindows, logger, timeProvider)
            : new UsbCameraWatch(OnLinux, logger, timeProvider);
        return watch.RunAsync(bus, ct);
    }

    public async IAsyncEnumerable<CanonUsbChange> RunAsync(IAsyncEnumerable<BusChange> bus,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Its own source: the wait for the next change is always under way, and has to end when the caller leaves the loop.
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var changes = bus.GetAsyncEnumerator(ended.Token);
        var next = changes.MoveNextAsync().AsTask();
        Task? lookAgain = null;
        try
        {
            while (true)
            {
                Task either = lookAgain is null ? next : Task.WhenAny(next, lookAgain);
                await either.ConfigureAwait(false);

                if (next.IsCompleted)
                {
                    if (!await next.ConfigureAwait(false)) yield break;

                    var change = changes.Current;
                    next = changes.MoveNextAsync().AsTask();
                    if (Take(change) is { } news) yield return news;
                }
                else if (lookAgain is not null)
                {
                    await lookAgain.ConfigureAwait(false); // completed; throws when it was cancelled
                    lookAgain = null;
                    foreach (var arrival in _starting.ToArray())
                    {
                        if (Look(arrival) is { } news) yield return news;
                    }
                }

                if (lookAgain is null && _starting.Count > 0)
                    lookAgain = Task.Delay(LookAgainEvery, timeProvider, ended.Token);
            }
        }
        finally
        {
            ended.Cancel();
            // An enumerator may not be disposed while it is being asked for its next change.
            await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>What a change on the bus says about the cameras, or null when it says nothing, or nothing yet.</summary>
    private CanonUsbChange? Take(BusChange change)
    {
        if (change.Device.VendorId is not UsbPtpTransport.CanonVendorId) return null;

        if (change.Kind is not UsbChangeKind.Left)
        {
            _starting.Add(change);
            return Look(change);
        }

        var id = change.Device.InstanceId;
        _starting.RemoveAll(arrival => string.Equals(arrival.Device.InstanceId, id, StringComparison.OrdinalIgnoreCase));
        if (!_reported.Remove(id, out var camera)) return null;

        logger.LogInformation("Canon camera left USB: {Name} ({InstanceId})", camera.Name, id);
        return new CanonUsbChange(CanonUsbChangeKind.Left, camera, change.At);
    }

    /// <summary>Whether a device that arrived is a camera by now.</summary>
    private CanonUsbChange? Look(BusChange arrival)
    {
        var device = arrival.Device;
        if (asCamera(device) is { } camera)
        {
            _starting.Remove(arrival);
            _reported[device.InstanceId] = camera;
            logger.LogInformation("Canon camera on USB: {Name} ({InstanceId})", camera.Name, device.InstanceId);
            var kind = arrival.Kind is UsbChangeKind.Present ? CanonUsbChangeKind.Present : CanonUsbChangeKind.Arrived;
            return new CanonUsbChange(kind, camera, arrival.At);
        }

        if (timeProvider.GetUtcNow() - arrival.At > StartsWithin)
        {
            _starting.Remove(arrival);
            logger.LogInformation("{Name} ({VendorId:X4}:{ProductId:X4}) is from Canon but is not a camera that can be connected to: "
                + "a printer or a scanner, or its driver has not started within {Seconds:F0} s",
                device.DisplayName, device.VendorId, device.ProductId, StartsWithin.TotalSeconds);
        }
        return null;
    }

    private static CanonUsbCamera Describe(UsbDevice device, string? model) =>
        new(device.InstanceId, device.ProductId ?? 0, model is { Length: > 0 } ? model : device.DisplayName)
        {
            SerialNumber = device.SerialNumber,
        };

    [SupportedOSPlatform("windows")]
    private static CanonUsbCamera? OnWindows(UsbDevice device) =>
        WpdDeviceIdOf(device.InstanceId, WpdPtpTransport.EnumerateDeviceIds()) is { } wpdDeviceId
            ? Describe(device, WpdPtpTransport.GetDeviceFriendlyName(wpdDeviceId)) with { WpdDeviceId = wpdDeviceId }
            : null;

    /// <summary>
    /// The one of Windows' portable devices that is this USB device, or null while it is not listed, which is until its
    /// driver runs. A portable device is named by the path of its driver's interface: the instance id of the USB device
    /// with <c>#</c> for <c>\</c>, between <c>\\?\</c> and the class of the interface.
    /// </summary>
    internal static string? WpdDeviceIdOf(string instanceId, IEnumerable<string> portableDevices)
    {
        var path = $@"\\?\{instanceId.Replace('\\', '#')}#";
        return portableDevices.FirstOrDefault(id => id.StartsWith(path, StringComparison.OrdinalIgnoreCase));
    }

    private static CanonUsbCamera? OnLinux(UsbDevice device) =>
        IsPtpCamera(InterfaceClassesOf(device)) ? Describe(device, model: null) : null;

    /// <summary>A PTP camera has an interface of the still image class. A printer or a scanner has none.</summary>
    internal static bool IsPtpCamera(IEnumerable<string> interfaceClasses) =>
        interfaceClasses.Any(text => byte.TryParse(text.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            && value is UsbPtpTransport.PtpInterfaceClass);

    /// <summary>
    /// The class of each of the device's interfaces, as sysfs has it: one directory per interface in the device's own, named
    /// like <c>1-2.3:1.0</c>. The kernel has read them by the time the device is reported, so nothing is opened.
    /// </summary>
    private static List<string> InterfaceClassesOf(UsbDevice device)
    {
        var classes = new List<string>();
        if (device.LocationPath is not { } directory) return classes;
        try
        {
            foreach (var usbInterface in Directory.EnumerateDirectories(directory, $"{device.InstanceId}:*"))
                classes.Add(File.ReadAllText(Path.Combine(usbInterface, "bInterfaceClass")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It left while it was read. The bus says so next.
        }
        return classes;
    }
}
