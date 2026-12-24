using System.Threading.Channels;
using FC.SDK.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SharpAstro.Usb;
using Shouldly;
using Xunit;

namespace FC.SDK.Tests;

/// <summary>
/// Which cameras are reported, and when, for a scripted USB bus and a computer that lists a camera only once its driver
/// runs. What Windows and Linux themselves answer needs a camera and is not covered here.
/// </summary>
public class UsbCameraWatchTests
{
    private const string Eos6D = @"USB\VID_04A9&PID_3250\6&2B1C3D4E&0&2";
    private const string Eos450D = @"USB\VID_04A9&PID_3145\6&FD1EA69&1&3";
    private const string Printer = @"USB\VID_04A9&PID_1909\30AB12";

    [Fact]
    public async Task A_camera_that_is_plugged_in_already_is_reported_at_once()
    {
        await using var bench = new Bench();
        bench.ReadyToUse(Eos6D);

        bench.Bus(UsbChangeKind.Present, Eos6D);

        var change = bench.Seen.ShouldHaveSingleItem();
        change.Kind.ShouldBe(CanonUsbChangeKind.Present);
        change.Camera.ShouldBe(new CanonUsbCamera(Eos6D, 0x3250, "Canon EOS") { WpdDeviceId = "wpd:" + Eos6D });
    }

    [Fact]
    public async Task A_camera_that_arrives_is_reported_when_it_can_be_connected_to_with_the_time_it_was_plugged_in()
    {
        await using var bench = new Bench();

        bench.Bus(UsbChangeKind.Arrived, Eos6D);
        var pluggedIn = bench.Time.GetUtcNow();
        bench.Time.Advance(UsbCameraWatch.LookAgainEvery);
        bench.Seen.ShouldBeEmpty("Windows is still starting its driver");

        bench.ReadyToUse(Eos6D);
        bench.Time.Advance(UsbCameraWatch.LookAgainEvery);

        var change = bench.Seen.ShouldHaveSingleItem();
        change.Kind.ShouldBe(CanonUsbChangeKind.Arrived);
        change.At.ShouldBe(pluggedIn);
        change.Camera.WpdDeviceId.ShouldBe("wpd:" + Eos6D);
    }

    [Fact]
    public async Task A_camera_that_leaves_is_reported_as_it_was_when_it_came()
    {
        await using var bench = new Bench();
        bench.ReadyToUse(Eos6D);
        bench.Bus(UsbChangeKind.Arrived, Eos6D);

        // Windows compares instance ids without case, and does not promise to write one the same way twice.
        bench.Bus(UsbChangeKind.Left, Eos6D.ToLowerInvariant());

        bench.Kinds.ShouldBe([CanonUsbChangeKind.Arrived, CanonUsbChangeKind.Left]);
        bench.Seen[1].Camera.ShouldBeSameAs(bench.Seen[0].Camera);
    }

    [Fact]
    public async Task A_camera_that_leaves_before_it_was_ready_is_not_reported_at_all()
    {
        await using var bench = new Bench();
        bench.Bus(UsbChangeKind.Arrived, Eos6D);
        bench.Bus(UsbChangeKind.Left, Eos6D);

        // Whatever Windows still lists by then, it is not on the bus.
        bench.ReadyToUse(Eos6D);
        bench.Time.Advance(UsbCameraWatch.LookAgainEvery);

        bench.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_camera_that_drops_off_the_bus_and_comes_back_is_reported_twice()
    {
        await using var bench = new Bench();
        bench.ReadyToUse(Eos6D);
        bench.Bus(UsbChangeKind.Present, Eos6D);

        bench.Bus(UsbChangeKind.Left, Eos6D);
        bench.Bus(UsbChangeKind.Arrived, Eos6D);

        bench.Kinds.ShouldBe([CanonUsbChangeKind.Present, CanonUsbChangeKind.Left, CanonUsbChangeKind.Arrived]);
    }

    [Fact]
    public async Task One_camera_does_not_wait_for_another()
    {
        await using var bench = new Bench();
        bench.Bus(UsbChangeKind.Arrived, Eos6D);

        bench.ReadyToUse(Eos450D);
        bench.Bus(UsbChangeKind.Arrived, Eos450D);

        bench.Seen.ShouldHaveSingleItem().Camera.InstanceId.ShouldBe(Eos450D);

        bench.ReadyToUse(Eos6D);
        bench.Time.Advance(UsbCameraWatch.LookAgainEvery);
        bench.Seen.Select(c => c.Camera.InstanceId).ShouldBe([Eos450D, Eos6D]);
    }

    [Fact]
    public async Task A_printer_is_not_reported_and_is_not_looked_at_for_ever()
    {
        await using var bench = new Bench();
        bench.Bus(UsbChangeKind.Arrived, Printer);
        Advance(bench, UsbCameraWatch.StartsWithin + UsbCameraWatch.LookAgainEvery * 2);
        var looks = bench.Looks;

        Advance(bench, TimeSpan.FromMinutes(1));

        bench.Looks.ShouldBe(looks);
        bench.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task What_was_plugged_in_long_before_the_watch_is_looked_at_once()
    {
        await using var bench = new Bench();

        bench.Bus(UsbChangeKind.Present, Printer, at: bench.Time.GetUtcNow() - TimeSpan.FromDays(1));
        Advance(bench, TimeSpan.FromSeconds(5));

        bench.Looks.ShouldBe(1);
    }

    [Fact]
    public async Task Another_makers_device_is_not_looked_at()
    {
        await using var bench = new Bench();
        bench.Bus(UsbChangeKind.Present, @"USB\VID_1A86&PID_7523\6&1", vendorId: 0x1A86);
        bench.Bus(UsbChangeKind.Present, @"USB\ROOT_HUB30\5&1", vendorId: null);

        bench.Looks.ShouldBe(0);
        bench.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task Leaving_the_loop_ends_the_watch_of_the_bus()
    {
        var bench = new Bench(reads: 1);
        bench.ReadyToUse(Eos6D);

        // The caller's loop ends with the first camera, while the wait for the next change is under way.
        bench.Bus(UsbChangeKind.Present, Eos6D);

        await bench.EndedAsync();
        bench.BusEnded.ShouldBeTrue();
    }

    [Fact]
    public async Task Cancelling_ends_it_while_a_camera_is_waited_for()
    {
        var bench = new Bench();
        bench.Bus(UsbChangeKind.Arrived, Eos6D);

        bench.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(bench.EndedAsync());
        bench.BusEnded.ShouldBeTrue();
    }

    [Fact]
    public async Task A_bus_that_can_no_longer_be_watched_ends_it_with_the_reason()
    {
        var bench = new Bench();
        bench.Bus(UsbChangeKind.Arrived, Eos6D);

        bench.Fail(new UsbException("the system stopped reporting"));

        (await Should.ThrowAsync<IOException>(bench.EndedAsync())).Message.ShouldBe("the system stopped reporting");
    }

    /// <summary>The first id is a 450D's, as Windows wrote it (docs/canon-windows-transports.md).</summary>
    [Theory]
    [InlineData(@"\\?\usb#vid_04a9&pid_3145#6&fd1ea69&1&3#{6ac27878-a6fa-4155-ba85-f98f491d4f33}", true)]
    [InlineData(@"\\?\usb#vid_04a9&pid_3145#6&fd1ea69&1&31#{6ac27878-a6fa-4155-ba85-f98f491d4f33}", false)]
    [InlineData(@"\\?\usb#vid_04a9&pid_3250#6&fd1ea69&1&3#{6ac27878-a6fa-4155-ba85-f98f491d4f33}", false)]
    [InlineData(@"\\?\swd#wpdbusenum#{0b5c3b4e}#0000000000100000#{6ac27878-a6fa-4155-ba85-f98f491d4f33}", false)]
    public void Windows_portable_device_is_matched_by_the_instance_id_in_its_path(string listed, bool isIt)
        => UsbCameraWatch.WpdDeviceIdOf(Eos450D, [listed]).ShouldBe(isIt ? listed : null);

    /// <summary>As sysfs writes them: two hex digits and a line end.</summary>
    [Theory]
    [InlineData("06", true)]
    [InlineData("ff 06", true)]
    [InlineData("07", false)]
    [InlineData("ff", false)]
    [InlineData("08 07", false)]
    [InlineData("", false)]
    public void On_Linux_a_camera_is_told_by_its_still_image_interface(string classes, bool isCamera)
        => UsbCameraWatch.IsPtpCamera(classes.Split(' ').Select(static c => c + "\n")).ShouldBe(isCamera);

    /// <summary>In steps, since one long step of the fake clock is only one look.</summary>
    private static void Advance(Bench bench, TimeSpan duration)
    {
        for (var passed = TimeSpan.Zero; passed < duration; passed += UsbCameraWatch.LookAgainEvery)
            bench.Time.Advance(UsbCameraWatch.LookAgainEvery);
    }

    /// <summary>
    /// A watch being read, over a bus the test writes. What a change or a step of the clock brings runs inside that call, on
    /// the test's own thread, so it has been seen when the call returns.
    /// </summary>
    private sealed class Bench : IAsyncDisposable
    {
        private readonly Channel<UsbCameraWatch.BusChange> _bus = Channel.CreateUnbounded<UsbCameraWatch.BusChange>(
            new UnboundedChannelOptions { AllowSynchronousContinuations = true });
        private readonly HashSet<string> _ready = [];
        private readonly CancellationTokenSource _cancel = new();
        private readonly Task _reading;

        public Bench(int reads = int.MaxValue)
        {
            var watch = new UsbCameraWatch(AsCamera, NullLogger.Instance, Time);
            _reading = ReadAsync(watch.RunAsync(ReadBusAsync(), _cancel.Token), reads);
        }

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 24, 20, 0, 0, TimeSpan.Zero));

        /// <summary>
        /// How the watch ended, once the test has done what ends it. It has by then, or does in a moment (a cancelled delay
        /// goes through the thread pool). The deadline is for a watch that goes on: it fails its test and does not hang it.
        /// </summary>
        public Task EndedAsync() => _reading.WaitAsync(TimeSpan.FromSeconds(10));

        public List<CanonUsbChange> Seen { get; } = [];

        public IEnumerable<CanonUsbChangeKind> Kinds => Seen.Select(static c => c.Kind);

        public int Looks { get; private set; }

        public bool BusEnded { get; private set; }

        /// <summary>From now on the system lists it as a camera.</summary>
        public void ReadyToUse(string instanceId) => _ready.Add(instanceId);

        public void Bus(UsbChangeKind kind, string instanceId, ushort? vendorId = UsbPtpTransport.CanonVendorId, DateTimeOffset? at = null)
        {
            var device = new UsbDevice(instanceId)
            {
                VendorId = vendorId,
                ProductId = instanceId == Eos6D ? (ushort)0x3250 : (ushort)0x3145,
            };
            _bus.Writer.TryWrite(new UsbCameraWatch.BusChange(kind, device, at ?? Time.GetUtcNow())).ShouldBeTrue();
        }

        public void Fail(Exception reason) => _bus.Writer.Complete(reason);

        public void Cancel() => _cancel.Cancel();

        public async ValueTask DisposeAsync()
        {
            // A bus that ends without a reason ends the watch without one.
            _bus.Writer.TryComplete();
            await EndedAsync();
            _cancel.Dispose();
        }

        private CanonUsbCamera? AsCamera(UsbDevice device)
        {
            Looks++;
            return _ready.Contains(device.InstanceId)
                ? new CanonUsbCamera(device.InstanceId, device.ProductId ?? 0, "Canon EOS") { WpdDeviceId = "wpd:" + device.InstanceId }
                : null;
        }

        private async IAsyncEnumerable<UsbCameraWatch.BusChange> ReadBusAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                await foreach (var change in _bus.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    yield return change;
            }
            finally
            {
                BusEnded = true;
            }
        }

        private async Task ReadAsync(IAsyncEnumerable<CanonUsbChange> cameras, int reads)
        {
            await foreach (var change in cameras.ConfigureAwait(false))
            {
                Seen.Add(change);
                if (Seen.Count == reads) break;
            }
        }
    }
}
