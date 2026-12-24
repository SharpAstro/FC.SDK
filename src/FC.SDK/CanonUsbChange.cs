namespace FC.SDK;

/// <summary>What happened to a camera on USB.</summary>
public enum CanonUsbChangeKind
{
    /// <summary>It was plugged in already when the watch began.</summary>
    Present,

    /// <summary>It was plugged in or switched on, or came back after its hub or its port was reset, and can be connected to.</summary>
    Arrived,

    /// <summary>
    /// It was unplugged or switched off, or dropped off the bus: USB does not tell which. A connection to it is dead, even if
    /// it comes straight back.
    /// </summary>
    Left,
}

/// <summary>A Canon camera on USB that came or went, from <see cref="CanonCamera.WatchUsbCamerasAsync"/>.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Camera">The camera. For <see cref="CanonUsbChangeKind.Left"/>, as it was reported when it came.</param>
/// <param name="At">
/// When it was plugged in or out, by the system's own record where it keeps one. An arrival is reported once the camera can
/// be connected to, which is a moment later than this.
/// </param>
public sealed record CanonUsbChange(CanonUsbChangeKind Kind, CanonUsbCamera Camera, DateTimeOffset At);

/// <summary>A Canon camera plugged into USB.</summary>
/// <param name="InstanceId">
/// The system's name for it while it is plugged in there: the device instance id on Windows, the sysfs name on Linux
/// (<c>1-2.3</c>), compared without case. <c>SharpAstro.Usb</c> calls it the same, so the hub and the port it is in can be
/// looked up there. It is no identity to save: a body that reports no USB serial (an EOS 6D) has another one in every
/// socket. <see cref="CanonCamera.ReadWpdIdentityAsync"/> reads which body it is.
/// </param>
/// <param name="ProductId">USB product id, <c>0x3250</c> for an EOS 6D. The vendor id is always Canon's, <c>0x04A9</c>.</param>
/// <param name="Name">
/// The model where the system knows it ("Canon EOS 6D" on Windows), else what the camera calls itself over USB, which on
/// Linux is the same words for most bodies ("Canon Digital Camera").
/// </param>
public sealed record CanonUsbCamera(string InstanceId, ushort ProductId, string Name)
{
    /// <summary>The serial number in its USB descriptor, or null for a body that reports none there (an EOS 6D).</summary>
    public string? SerialNumber { get; init; }

    /// <summary>
    /// What <see cref="CanonCamera.ConnectWpdAutoAsync"/> takes. Always there on Windows, always null on Linux, where
    /// <see cref="CanonCamera.ConnectUsb(ushort, ushort)"/> takes the <see cref="ProductId"/>.
    /// </summary>
    public string? WpdDeviceId { get; init; }
}
