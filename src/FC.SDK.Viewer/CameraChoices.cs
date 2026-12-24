using System.Collections.Immutable;
using FC.SDK.Transport;

namespace FC.SDK.Viewer;

/// <summary>How the viewer reaches the camera.</summary>
public enum TransportKind { Wpd, Usb, WiFi }

/// <summary>A connectable camera the viewer found (or was told about).</summary>
/// <param name="Identifier">WPD device ID, WiFi host, or the USB device path.</param>
/// <param name="Usb">Populated for <see cref="TransportKind.Usb"/> so the exact device can be reopened.</param>
public sealed record DiscoveredCamera(TransportKind Transport, string Identifier, string Label, UsbDeviceInfo? Usb = null)
{
    /// <summary>Whether both are one way to one camera. The label is not asked: it can change between two looks.</summary>
    public bool IsSameAs(DiscoveredCamera? other) =>
        other is not null && Transport == other.Transport
        && string.Equals(Identifier, other.Identifier, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"[{Transport}] {Label}";
}

/// <summary>
/// The cameras the left panel offers. Immutable, because the USB watch and a scan each change it from a thread of their
/// own while the render thread draws it.
/// </summary>
/// <param name="OnUsb">
/// The cameras on USB now, which come and go by themselves. Each has a place, and there is always one: a camera that leaves
/// empties its place and the next one to arrive takes it, so unplugging a camera and plugging one in again moves no other
/// row. A camera that finds every place taken gets a new one, which moves what is below. Null where nothing watches USB
/// (macOS, or after the watch failed): a scan looks for them there.
/// </param>
/// <param name="Found">What the last scan found, on USB and on Wi-Fi.</param>
public sealed record CameraChoices(ImmutableArray<DiscoveredCamera?>? OnUsb, ImmutableArray<DiscoveredCamera> Found)
{
    /// <summary>
    /// What the scan found that is not among <see cref="OnUsb"/>: cameras on Wi-Fi, and on USB one the watch does not list
    /// because its driver was replaced for libusb or took longer to start than the watch waits.
    /// </summary>
    public IEnumerable<DiscoveredCamera> Others => Found.Where(found => OnUsb?.Any(found.IsSameAs) is not true);

    /// <summary>USB first, so a camera that is plugged in is the one Connect takes until a person picks another.</summary>
    public IEnumerable<DiscoveredCamera> All => (OnUsb ?? []).OfType<DiscoveredCamera>().Concat(Others);

    /// <summary>With USB watched and no camera on it yet.</summary>
    public CameraChoices WatchingUsb() => this with { OnUsb = [null] };

    public CameraChoices PluggedIn(DiscoveredCamera camera)
    {
        ImmutableArray<DiscoveredCamera?> places = OnUsb ?? [];
        var free = places.IndexOf(null);
        return this with { OnUsb = free < 0 ? places.Add(camera) : places.SetItem(free, camera) };
    }

    /// <summary>Without the camera, which goes from what the scan found too: it would turn up there again.</summary>
    public CameraChoices Unplugged(DiscoveredCamera camera) => new(
        [.. (OnUsb ?? []).Select(place => camera.IsSameAs(place) ? null : place)], Found.RemoveAll(camera.IsSameAs));

    /// <summary>
    /// The camera Connect takes: the picked one while it is on offer, else the first. So the picked one stays selected
    /// however the list changes, and is selected again when it was unplugged and is plugged in again.
    /// </summary>
    public DiscoveredCamera? Selected(DiscoveredCamera? picked) =>
        All.FirstOrDefault(camera => camera.IsSameAs(picked)) ?? All.FirstOrDefault();
}
