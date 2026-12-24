using System.Collections.Immutable;
using FC.SDK.Canon;
using FC.SDK.Transport;

namespace FC.SDK.Viewer;

/// <summary>The value the viewer last read for one control, and how that read went.</summary>
public sealed record ControlReading(EdsError Error, uint Value, uint[]? AllowedValues)
{
    public bool Ok => Error is EdsError.OK;
}

/// <summary>An image ready to be pushed to the GPU: 8-bit <see cref="Raster"/> or float <see cref="HdrRaster"/>.</summary>
public abstract record PreviewImage(int Width, int Height);

/// <summary>An 8-bit sRGB raster: live view, JPEG, CR2/CR3 and the camera's thumbnail.</summary>
public sealed record Raster(int Width, int Height, byte[] Rgba) : PreviewImage(Width, Height);

/// <summary>
/// A float raster in linear light, 1.0 = 203 cd/m² (BT.2408), four floats a pixel, in <paramref name="Primaries"/>.
/// Drawn with <c>VkRenderer.DrawHdrImage</c>: as scRGB on an HDR display, tone-mapped on an SDR one.
/// </summary>
/// <param name="PeakNits">The brightest channel in the image, in cd/m²: where the SDR tone curve reaches white.</param>
public sealed record HdrRaster(int Width, int Height, float[] Rgba, SdlVulkan.Renderer.HdrPrimaries Primaries, float PeakNits)
    : PreviewImage(Width, Height);

/// <summary>
/// A picture as its decoded Y'CbCr planes, converted to linear light and reduced by <paramref name="Reduce"/> on the GPU
/// (<c>VkTexture.CreateDeferredFromYCbCr</c>), then drawn as an <see cref="HdrRaster"/> is. The GPU also measures the
/// peak the SDR tone curve needs, so it is known only once the conversion has run.
/// </summary>
/// <param name="CpuFallback">The same picture converted on the processor, for a device that cannot run the conversion.</param>
public sealed record HdrPlanes(SdlVulkan.Renderer.YCbCrPlanes Planes, int Reduce, SdlVulkan.Renderer.HdrPrimaries Primaries,
    Func<HdrRaster> CpuFallback)
    : PreviewImage(Planes.Width / Reduce, Planes.Height / Reduce);

/// <summary>
/// Which image the preview pane shows. One at a time on purpose: stacked panes halved both images
/// and made a dark live-view frame indistinguishable from "no frame yet".
/// </summary>
public enum PreviewPane { LiveView, Capture }

/// <summary>A Custom Function value written for the operator to check on the camera's menu.</summary>
/// <param name="FunctionId">The entry written.</param>
/// <param name="Word">Which of its values.</param>
/// <param name="Previous">What it held before, written back once the operator answers.</param>
/// <param name="Written">What was written.</param>
/// <param name="Kept">Whether a fresh read-back showed <paramref name="Written"/>; a body can answer OK and keep its old value.</param>
/// <param name="Shown">What the menu should now show, in the menu's words.</param>
public sealed record CustomFunctionTrial(uint FunctionId, int Word, uint Previous, uint Written, bool Kept, string Shown);

/// <summary>
/// Everything the UI draws. Mutated only from the render thread or from the action queue's
/// completion callbacks, both of which set <see cref="NeedsRedraw"/>.
/// </summary>
public sealed class ViewerState
{
    private CameraChoices _cameras = new(OnUsb: null, Found: []);

    public CameraChoices Cameras => Volatile.Read(ref _cameras);

    /// <summary>Changes the cameras on offer. Safe from any thread: a change made meanwhile is kept.</summary>
    public void UpdateCameras(Func<CameraChoices, CameraChoices> change)
    {
        ImmutableInterlocked.Update(ref _cameras, change);
        Invalidate();
    }

    /// <summary>The camera a person clicked or connected to, or null before they did either.</summary>
    public DiscoveredCamera? PickedCamera { get; set; }

    /// <inheritdoc cref="CameraChoices.Selected"/>
    public DiscoveredCamera? SelectedCamera => Cameras.Selected(PickedCamera);

    public CanonCamera? Camera { get; set; }
    public DiscoveredCamera? ConnectedTo { get; set; }
    public bool SessionOpen { get; set; }
    public bool RemoteMode { get; set; }

    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public byte? BatteryPercent { get; set; }

    /// <summary>Shutter actuations (0xD1AC), or null when the body does not report them.</summary>
    public uint? ShutterCount { get; set; }

    /// <summary>PTP operations the body advertises — the fastest way to explain a NotSupported.</summary>
    public IReadOnlySet<ushort> SupportedOperations { get; set; } = new HashSet<ushort>();

    public Dictionary<EdsPropertyId, ControlReading> Readings { get; } = [];
    public IReadOnlyList<CanonPropertySnapshot> RawProperties { get; set; } = [];

    /// <summary>
    /// The Custom Function entries the camera last sent. A 6D sends only the group its menu last
    /// showed, so this is that group, not every C.Fn the body has.
    /// </summary>
    public IReadOnlyList<CanonCustomFunctionEntry> CustomFunctions { get; set; } = [];

    /// <summary>
    /// A value written to check it against the camera's own menu, waiting for the operator to say
    /// whether the menu shows it. Answering writes <see cref="CustomFunctionTrial.Previous"/> back.
    /// </summary>
    public CustomFunctionTrial? CfnTrial { get; set; }

    public bool LiveViewActive { get; set; }
    public Raster? LiveViewFrame { get; set; }
    public int LiveViewFrameCount { get; set; }

    /// <summary>Size of the last live-view JPEG that decoded, for a script's <c>frames</c> report.</summary>
    public int LiveViewFrameBytes { get; set; }

    /// <summary>The camera script that is running, or null. Its prompt, if any, is on screen.</summary>
    public ScriptSession? Script { get; set; }

    /// <summary>Scripts on offer in the left panel: shipped ones, and any in the output directory.</summary>
    public IReadOnlyList<string> ScriptFiles { get; set; } = [];

    /// <summary>
    /// The pane the preview area shows. The tabs set it directly; actions auto-switch it — starting
    /// live view selects <see cref="PreviewPane.LiveView"/>, a downloaded capture selects
    /// <see cref="PreviewPane.Capture"/> — so the image that just changed is the one on screen.
    /// </summary>
    public PreviewPane PreviewMode { get; set; } = PreviewPane.LiveView;

    public uint? LastObjectHandle { get; set; }
    public string? LastFileName { get; set; }
    public string? LastSavedPath { get; set; }
    public long LastSavedBytes { get; set; }
    /// <summary>
    /// The best preview available for the last capture, upgraded in place as better data arrives:
    /// the camera's embedded thumbnail first because it is small and immediate, then the decoded
    /// file once it is on disk and rendered.
    /// </summary>
    public PreviewImage? CapturePreview { get; set; }

    /// <summary>Where <see cref="CapturePreview"/> came from, so the pane can say which it is.</summary>
    public string? CapturePreviewSource { get; set; }

    /// <summary>
    /// An exposure the camera is in the middle of, or null when none is outstanding.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="BusyOperation"/>, and not derivable from it. A release command
    /// returns as soon as the body accepts it — for a 30-second exposure that is 29.9 seconds before
    /// anything is on the card — so the queued operation is long finished while the camera is still
    /// working. This is the span that actually matters to someone standing at the tripod: shutter
    /// released until <c>ObjectAdded</c>, or until the deadline says it is never coming.
    /// </remarks>
    public ExposureProgress? Exposure { get; set; }

    /// <summary>Name of the operation currently running, or null when idle.</summary>
    public string? BusyOperation { get; set; }

    /// <summary>
    /// Clicks accepted but still waiting for the camera, not counting the one running.
    /// </summary>
    /// <remarks>
    /// Shown because its absence read as a bug. Every action serialises on one semaphore, since PTP is
    /// half-duplex and two commands in flight is not a thing. So a click during a multi-second
    /// operation is accepted and queued, and with only <see cref="BusyOperation"/> on screen there was
    /// nothing to distinguish that from a click the app had dropped. During an exposure, which is
    /// exactly when someone is most likely to prod another button, the wait is long enough to look
    /// broken. Interlocked because Enqueue runs on the thread pool.
    /// </remarks>
    public int QueuedOperations;
    public string StatusMessage { get; set; } = "Not connected. Scan for cameras to begin.";

    /// <summary>Set by anything that changes what is on screen; cleared by the render loop.</summary>
    public volatile bool NeedsRedraw = true;

    public bool IsBusy => BusyOperation is not null;
    public bool IsConnected => Camera is not null;

    /// <summary>The directory captures, live-view stills and property dumps are written to.</summary>
    public string OutputDirectory { get; init; } = Environment.CurrentDirectory;

    public ControlReading? Reading(EdsPropertyId id) =>
        Readings.TryGetValue(id, out var reading) ? reading : null;

    public void Invalidate() => NeedsRedraw = true;
}

/// <summary>
/// An exposure in flight: what to call it, when the shutter opened, and how long to keep believing
/// an image is still coming.
/// </summary>
/// <param name="Label">Shown on the capture button while this is outstanding, e.g. "Exposing".</param>
/// <param name="Clock">The clock the exposure is timed on: the viewer's, which is the camera's.</param>
/// <param name="StartedAt">When the body accepted the release, as a timestamp of <paramref name="Clock"/>.</param>
/// <param name="Deadline">
/// How long to wait for <c>ObjectAdded</c> before giving up, or null to wait indefinitely. Null is
/// for bulb, where the operator decides the length and no deadline we could pick would be right.
/// Everything else needs one: a 450D with a flat battery or mirror lockup engaged answers OK to a
/// release it never performs, and without a deadline the button would sit there forever claiming an
/// exposure that ended before it started.
/// </param>
public sealed record ExposureProgress(string Label, TimeProvider Clock, long StartedAt, TimeSpan? Deadline)
{
    public TimeSpan Elapsed => Clock.GetElapsedTime(StartedAt);

    public bool IsOverdue => Deadline is { } deadline && Elapsed > deadline;
}
