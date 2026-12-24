using FC.SDK.Viewer;
using Shouldly;
using Xunit;

namespace FC.SDK.Tests;

/// <summary>The viewer's list of cameras: which rows there are, that none moves, and which one Connect takes.</summary>
public class CameraChoicesTests
{
    private static readonly DiscoveredCamera Eos6D = new(TransportKind.Wpd, @"\\?\usb#vid_04a9&pid_3250#6&2b1c3d4e&0&2#{6ac2}", "Canon EOS 6D");
    private static readonly DiscoveredCamera EosR6 = new(TransportKind.Wpd, @"\\?\usb#vid_04a9&pid_32f5#6&2b1c3d4e&0&3#{6ac2}", "Canon EOS R6");
    private static readonly DiscoveredCamera Eos450D = new(TransportKind.Wpd, @"\\?\usb#vid_04a9&pid_3145#6&2b1c3d4e&0&4#{6ac2}", "Canon EOS 450D");
    private static readonly DiscoveredCamera OnWifi = new(TransportKind.WiFi, "192.168.0.1", "192.168.0.1 (camera AP)");

    private static readonly CameraChoices Watched = new CameraChoices(OnUsb: null, Found: [OnWifi]).WatchingUsb();

    [Fact]
    public void The_first_camera_takes_the_row_that_said_there_was_none()
    {
        Watched.OnUsb.ShouldBe([null]);
        Watched.PluggedIn(Eos6D).OnUsb.ShouldBe([Eos6D]);
        Watched.PluggedIn(Eos6D).Unplugged(Eos6D).OnUsb.ShouldBe([null]);
    }

    [Fact]
    public void A_camera_that_leaves_moves_no_other_and_the_next_one_takes_its_place()
    {
        var left = Watched.PluggedIn(Eos6D).PluggedIn(EosR6).Unplugged(Eos6D);

        left.OnUsb.ShouldBe([null, EosR6]);
        left.All.ShouldBe([EosR6, OnWifi]);
        left.PluggedIn(Eos450D).OnUsb.ShouldBe([Eos450D, EosR6]);
    }

    [Fact]
    public void A_camera_the_scan_found_too_is_listed_once()
    {
        var scannedToo = Eos6D with { Identifier = Eos6D.Identifier.ToUpperInvariant(), Label = "EOS 6D" };
        var both = Watched.PluggedIn(Eos6D) with { Found = [scannedToo, OnWifi] };

        both.All.ShouldBe([Eos6D, OnWifi]);
        both.Others.ShouldBe([OnWifi]);
        both.Unplugged(Eos6D).All.ShouldBe([OnWifi], "it was unplugged, so the scan's find is out of date");
    }

    [Fact]
    public void A_camera_only_the_scan_found_is_on_offer_beside_the_watched_ones()
    {
        var byLibUsb = new DiscoveredCamera(TransportKind.Usb, Eos450D.Identifier, "Canon Digital Camera");

        (Watched.PluggedIn(Eos450D) with { Found = [byLibUsb, OnWifi] }).All.ShouldBe([Eos450D, byLibUsb, OnWifi]);
    }

    [Fact]
    public void Where_USB_is_not_watched_all_of_them_come_from_the_scan()
    {
        var scanned = new CameraChoices(OnUsb: null, Found: [Eos6D, OnWifi]);

        scanned.All.ShouldBe([Eos6D, OnWifi]);
        scanned.Others.ShouldBe([Eos6D, OnWifi]);
    }

    [Fact]
    public void Connect_takes_a_camera_that_is_plugged_in_until_a_person_picks_another()
    {
        Watched.Selected(picked: null).ShouldBe(OnWifi);
        Watched.PluggedIn(Eos6D).Selected(picked: null).ShouldBe(Eos6D);
        Watched.PluggedIn(Eos6D).Selected(picked: OnWifi).ShouldBe(OnWifi);
        new CameraChoices(OnUsb: [null], Found: []).Selected(picked: Eos6D).ShouldBeNull();
    }

    [Fact]
    public void The_picked_camera_is_selected_again_when_it_is_back()
    {
        var gone = Watched.PluggedIn(Eos6D).PluggedIn(EosR6).Unplugged(EosR6);

        gone.Selected(picked: EosR6).ShouldBe(Eos6D);
        gone.PluggedIn(EosR6).Selected(picked: EosR6).ShouldBe(EosR6);
    }
}
