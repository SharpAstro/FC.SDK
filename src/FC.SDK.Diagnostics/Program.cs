// Hardware diagnostics harness: sequences a real Canon body through experiments the unit tests
// cannot reach, and judges them on delivered bytes rather than response codes.
//
//   dotnet run --project src/FC.SDK.Diagnostics -- <command> [options]
//   ...                                          -- --help
//
// Every experiment is a subcommand; `--help` lists them with their options. This used to be
// `args.Contains("--evf")` and friends, which had a nasty property for a harness that drives real
// hardware: an unrecognised argument was not an error, it silently selected the DEFAULT mode. A
// mistyped `--evff` therefore ran the mirror-lockup matrix — minutes long, firing the shutter
// repeatedly — instead of reading some properties. System.CommandLine rejects it instead.
//
// The original question, which the matrix answers: is there ANY remote command sequence that
// produces an exposure while C.Fn mirror lockup is armed? The physical body needs two shutter
// presses in MLU — one to raise the mirror, one to expose — so every sequence there is some way of
// spelling "two presses" over PTP, including a release inside an open bulb window.
//
// Judged on delivered files, never on response codes: these bodies ACK commands they discard. A
// discarded release returns in ~20 ms against ~2.1 s for a real one, so the timings are logged too.
//
// Controls run first AND last with MLU off. A negative result is only worth anything if the same
// harness got a positive one from the same body on the same battery minutes earlier.
using System.Collections.Concurrent;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using FC.SDK.Diagnostics;
using FC.SDK.Hosts;
using FC.SDK;
using FC.SDK.Canon;
using FC.SDK.Scripting;

// Hex throughout, because every drive-mode and property value in this domain is quoted in hex —
// and taken off the body's own allowed-value list, never from EdsDriveMode, whose numbering is
// EDSDK's rather than any particular body's.
static uint ParseHex(System.CommandLine.Parsing.ArgumentResult r) =>
    uint.Parse(r.Tokens[0].Value.TrimStart('0', 'x', 'X') is { Length: > 0 } t ? t : "0",
        NumberStyles.HexNumber, CultureInfo.InvariantCulture);

// The 450D drops a raised mirror by itself after ~30 s. Each MLU test therefore has to start from a
// known-down mirror, or a "first press" is really someone else's second one.
var settleOpt = new Option<int>("--settle") { Description = "Seconds to let a raised mirror drop between tests.", DefaultValueFactory = _ => 35 };
var onlyOpt = new Option<string[]>("--only") { Description = "Run only these matrix rows, e.g. T3 T4.", AllowMultipleArgumentsPerToken = true };
var driveOpt = new Option<uint>("--drive") { Description = "Self-timer drive value (hex).", CustomParser = ParseHex, DefaultValueFactory = _ => 0x10 };
var drive2Opt = new Option<uint>("--drive2") { Description = "Second self-timer drive value (hex).", CustomParser = ParseHex, DefaultValueFactory = _ => 0x07 };
var drive3Opt = new Option<uint>("--drive3") { Description = "Third self-timer drive value (hex).", CustomParser = ParseHex, DefaultValueFactory = _ => 0x11 };
var waitOpt = new Option<int>("--wait") { Description = "Seconds to watch before the release.", DefaultValueFactory = _ => 0 };

// Card by default and deliberately: a host-destination frame sits in the body's RAM until someone
// fetches it, and two un-fetched frames are enough to wedge a 450D into DeviceBusy.
var hostOpt = new Option<bool>("--host") { Description = "Capture into the body's RAM instead of to the card." };
var releaseOpt = new Option<uint[]>("--release") { Description = "Object handles (hex) a crashed run left the camera holding.", AllowMultipleArgumentsPerToken = true, CustomParser = r => [.. r.Tokens.Select(t => uint.Parse(t.Value.TrimStart('0', 'x', 'X'), NumberStyles.HexNumber, CultureInfo.InvariantCulture))] };

// Declaring the cap is on is a claim about the physical world that the harness cannot check, so it
// has to be asserted deliberately rather than defaulted to.
var cappedOpt = new Option<bool>("--capped") { Description = "The lens cap is ON — enables the phase that discriminates AF from MF." };

var tagOpt = new Option<string>("--tag")
{
    Description = "Label for this run's property dump, so two positions of a physical switch can be diffed.",
    DefaultValueFactory = _ => "run",
    HelpName = "name",
};
var shootOpt = new Option<bool>("--shoot")
{
    Description = "Spend one shutter actuation to find out whether a still release is honoured here.",
};
var ptpReleaseOpt = new Option<bool>("--ptp-release")
{
    Description = "Also release over PTP during live view, then watch whether the stop restores. Two actuations.",
};
var avOpt = new Option<EdsAv>("--av") { Description = "Aperture.", DefaultValueFactory = _ => EdsAv.Av_5_6 , HelpName = "aperture" };
var tvOpt = new Option<EdsTv>("--tv") { Description = "Shutter speed.", DefaultValueFactory = _ => EdsTv.Tv_1_125 , HelpName = "shutter" };
var roundsOpt = new Option<int>("--rounds") { Description = "How many times to run each pan.", DefaultValueFactory = _ => 3 };
var secondsOpt = new Option<int>("--seconds")
{
    Description = "Stop after this many seconds. 0, the default, runs until Enter (or Ctrl+C).",
    DefaultValueFactory = _ => 0,
};
var connectOpt = new Option<bool>("--connect")
{
    Description = "Open and close a session with every camera reported, to see whether it can be connected to at once.",
};
var firstRowOpt = new Option<int>("--first") { Description = "First row of the body's C.Fn table (1-based).", DefaultValueFactory = _ => 1 };
var rowsOpt = new Option<int>("--rows") { Description = "How many rows of the C.Fn table; 0, the default, goes to the end.", DefaultValueFactory = _ => 0 };
var cfnValueOpt = new Option<uint?>("--value")
{
    Description = "Write this value (decimal, or hex with 0x) instead of each item's own trial.",
    CustomParser = r => r.Tokens[0].Value is var v && v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? uint.Parse(v[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
        : uint.Parse(v, CultureInfo.InvariantCulture),
};
var cfnUnwritableOpt = new Option<bool>("--include-unwritable")
{
    Description = "Also write the items the catalog marks as not writable (an R6's shared 0x0101), which a write is known to leave inconsistent.",
};
var cfnWordOpt = new Option<int?>("--word")
{
    Description = "With --value: the word of the entry to write (a range limit is word 0 or 1). Default: the catalog's.",
};
var isoOpt = new Option<EdsISOSpeed>("--iso") { Description = "ISO.", DefaultValueFactory = _ => EdsISOSpeed.ISO_400 , HelpName = "iso" };

// zoompan's knobs. The defaults are the run of issue #30; narrowing the R6's zoom-out drop (#46) takes
// delays under 100 ms, the 5x->1x pair beside its 1x->1x control, and a longer watch over PTP/IP.
var delaysOpt = new Option<int[]>("--delays")
{
    Description = "Milliseconds from the zoom's answer to the pan, e.g. 20 40 60 80 100.",
    AllowMultipleArgumentsPerToken = true,
    DefaultValueFactory = _ => [0, 100, 300, 1000],
};
delaysOpt.Validators.Add(result =>
{
    if (result.GetValueOrDefault<int[]>() is { } delays && delays.Any(ms => ms < 0))
        result.AddError("--delays takes milliseconds of 0 or more.");
});
var pairsOpt = new Option<(uint From, uint To)[]>("--pairs")
{
    Description = "Zoom changes to try, as from:to, e.g. 5:1 1:1. The default is 5:1 1:5 1:1 5:5.",
    AllowMultipleArgumentsPerToken = true,
    DefaultValueFactory = _ => [(5, 1), (1, 5), (1, 1), (5, 5)],
    CustomParser = r =>
    {
        var pairs = new List<(uint, uint)>();
        foreach (var token in r.Tokens)
            if (token.Value.Split(':') is [var f, var t]
                && uint.TryParse(f, CultureInfo.InvariantCulture, out var from)
                && uint.TryParse(t, CultureInfo.InvariantCulture, out var to))
                pairs.Add((from, to));
            else
                r.AddError($"--pairs takes from:to, e.g. 5:1, not '{token.Value}'.");
        return [.. pairs];
    },
};
var watchMsOpt = new Option<int>("--watch-ms")
{
    Description = "Milliseconds to watch record 13 after each pan. Over PTP/IP an R6 frame can arrive seconds late (#30): give it more.",
    DefaultValueFactory = _ => 2500,
};
watchMsOpt.Validators.Add(result =>
{
    if (result.GetValueOrDefault<int>() <= 0)
        result.AddError("--watch-ms takes milliseconds above 0.");
});

// Which link to the body. WPD is the default and what every experiment was first measured over;
// `wifi:<host>` runs the same experiment over PTP/IP, so a finding made on one link can be re-asked
// on the other without a scratch probe (issue #29).
var transportOpt = new Option<string>("--transport")
{
    Description = "wpd (the default: the first camera on USB), or wifi:<host> for PTP/IP, e.g. wifi:192.168.1.171.",
    DefaultValueFactory = _ => "wpd",
    HelpName = "wpd|wifi:<host>",
};
transportOpt.Validators.Add(result =>
{
    // A value this does not know is an error, never a quiet fall back to WPD: a run meant for one
    // body must not fire on another that happens to be plugged in.
    var value = result.GetValueOrDefault<string>();
    if (value is not "wpd" && !(value.StartsWith("wifi:", StringComparison.Ordinal) && value.Length > "wifi:".Length))
        result.AddError($"--transport takes wpd or wifi:<host>, not '{value}'.");
});

var root = new RootCommand("Canon hardware diagnostics — judged on delivered bytes, not response codes.");
foreach (var o in new Option[] { hostOpt, releaseOpt, transportOpt }) root.Options.Add(o);

// Subcommands inherit the common options via Recursive, so `--host` works wherever it makes
// sense without being declared five times.
hostOpt.Recursive = releaseOpt.Recursive = transportOpt.Recursive = true;

(string Name, string Description, Option[] Options)[] modes =
[
    ("matrix",   "The mirror-lockup x remote-release matrix. The default experiment.", [settleOpt, onlyOpt, driveOpt, drive2Opt, drive3Opt]),
    ("diag",     "Dump the properties that gate a release, then release / bulb / live view.", []),
    ("mlucheck", "Does a MirrorUpSetting write actually land? Read-back, not the ACK.", []),
    ("mluself",  "Watch 0xD1BF across a self-timer countdown.", [driveOpt, waitOpt]),
    ("clack",    "A/B listening test: self-timer with lockup off, then on.", [driveOpt]),
    ("evf",      "String properties, live-view zoom / pan / autofocus, envelope record dump.", []),
    ("evfout",   "Evf_OutputDevice across live-view start and stop: restored? Body controls alive? (#21)", [shootOpt, ptpReleaseOpt]),
    ("zoom",     "Why a zoom is ignored: sweep factors and LV AF systems against the zoom rect.", []),
    ("zoompan",  "Is a 0x9159 sent just after a 0x9158 zoom change dropped? Zoom pair x delay x target, judged on record 13.", [roundsOpt, pairsOpt, delaysOpt, watchMsOpt]),
    ("pan",      "SetEvfZoomPositionAsync at 1x and 5x: timed, judged on record 13, numbered checks (#21); P5, a verified pan 0.3 s after a raw one, and C1/C5, the centring after a verified zoom (#30).", [roundsOpt]),
    ("rec10",    "Record 10 across every frame, at rest and across raw 0x9159 pans with their send times (#30).", [roundsOpt]),
    ("zoompix",  "Visual proof of magnification and panning — writes JPEGs to compare.", [avOpt, tvOpt, isoOpt]),
    ("lens",     "Dump the lens / focus properties. Run with no lens, lens at AF, lens at MF and diff.", []),
    ("press",    "0x9128's two parameters: press stage x AF/MF, judged on delivered files.", [avOpt, tvOpt, isoOpt, cappedOpt]),
    ("afpress",  "Does 0x9128's p2 drive the focus motor? Judged on frame sharpness, against controls.", [avOpt, tvOpt, isoOpt]),
    ("meter",    "Live-view histogram: is it real metering? Structure, channel order, exposure sweep.", [avOpt, tvOpt, isoOpt]),
    ("power",    "Is AutoPowerOff (0xD114) writable, or was its DeviceBusy just a no-op write?", []),
    ("mlushot",  "TakePictureWithMirrorLockupAsync: does it deliver, and does it restore what it changed?", []),
    ("movie",    "Is the still/movie lever readable? Dump every property + LV record types; run per position.", [tagOpt, shootOpt]),
    ("watch",    "Hold a session open and print every change the body announces, C.Fn entries diffed. Changes nothing.", [secondsOpt]),
    ("usb",      "Print every Canon camera plugged into USB or out, and how soon it was known. Needs no camera; opens none without --connect.", [secondsOpt, connectOpt]),
    ("cfnmenu",  "C.Fn writes on any body the catalog knows: write a value, draw the menu it should give, ask the operator; then restore.", [firstRowOpt, rowsOpt, cfnValueOpt, cfnWordOpt, cfnUnwritableOpt]),
    ("cfnwalk",  "R6 C.Fn: step through every value in menu order, the operator sets it, incoming data filed per step. Changes nothing.", [firstRowOpt, rowsOpt]),
];

string? mode = null;
foreach (var (name, description, options) in modes)
{
    var cmd = new Command(name, description);
    foreach (var o in options) cmd.Options.Add(o);
    cmd.SetAction(_ => { mode = name; return 0; });
    root.Subcommands.Add(cmd);
}
root.SetAction(_ => { mode = "matrix"; return 0; });

// `script <file>` runs a camera script (the language the viewer runs, see FC.SDK.Scripting) from the
// console. Declared apart from the experiments above because it takes a file, and because it changes
// nothing on the body the script did not ask for: no capture destination, no drive mode.
var scriptFileArg = new Argument<FileInfo>("file") { Description = "The .camscript to run." };
var checkOpt = new Option<bool>("--check") { Description = "Parse the script and stop. Needs no camera." };
var scriptCmd = new Command("script", "Run a camera script: checks, operator prompts, a transcript. `--check` parses only.");
scriptCmd.Arguments.Add(scriptFileArg);
scriptCmd.Options.Add(checkOpt);
scriptCmd.SetAction(_ => { mode = "script"; return 0; });
root.Subcommands.Add(scriptCmd);

var parse = root.Parse(args);
int parseExit = parse.Invoke();
// Help, version and parse errors all leave the mode unset — they have already printed, so the only
// thing left to do is carry their exit code out.
if (mode is null) return parseExit;

// Parsed before the camera is opened, and before anything else can happen to it: a script with a typo
// must cost nothing. The old dispatch here ran its default experiment on a mistyped mode name.
CameraScript? cameraScript = null;
if (mode is "script")
{
    var file = parse.GetValue(scriptFileArg)!;
    try
    {
        cameraScript = CameraScript.Parse(File.ReadAllText(file.FullName));
    }
    catch (Exception ex) when (ex is ScriptSyntaxException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"{file.Name}: {ex.Message}");
        return 2;
    }
    if (parse.GetValue(checkOpt))
    {
        Console.WriteLine($"{file.Name}: parses.");
        return 0;
    }
}

int settleSeconds = parse.GetValue(settleOpt);
uint SelfTimerDrive = parse.GetValue(driveOpt);
uint SelfTimerDrive2 = parse.GetValue(drive2Opt);
uint SelfTimerDrive3 = parse.GetValue(drive3Opt);
string[]? only = parse.GetValue(onlyOpt) is { Length: > 0 } selectedRows ? selectedRows : null;

// One clock for the whole run: the camera's waits, the script's sleeps and every pause and timing
// below. The system clock, since an experiment is a measurement of a real body.
var time = TimeProvider.System;
var clock = ClockWatch.StartNew(time);
var objects = new ConcurrentQueue<(TimeSpan At, uint Handle)>();

// Ends after so many seconds, or with 0 at Enter (or Ctrl+C).
CancellationTokenSource StopAfterOrAtEnter(int seconds)
{
    var stop = seconds > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds), time) : new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    if (seconds == 0 && !Console.IsInputRedirected)
        _ = Task.Run(() => { Console.ReadLine(); stop.Cancel(); });
    return stop;
}

// Before a camera is looked for: this one waits for a camera to be plugged in.
if (mode is "usb")
{
    if (!CanonCamera.CanWatchUsbCameras)
    {
        Console.Error.WriteLine("Cameras on USB can be watched on Windows and Linux, not here.");
        return 1;
    }

    var usbSeconds = parse.GetValue(secondsOpt);
    Log(usbSeconds > 0
        ? $"Watching USB for {usbSeconds} s. Plug a camera in or out now, or switch it on or off."
        : "Watching USB. Plug a camera in or out now, or switch it on or off; press Enter here to stop.");
    using var stop = StopAfterOrAtEnter(usbSeconds);
    var factory = new CanonCameraFactory(Microsoft.Extensions.Logging.Abstractions.NullLogger<CanonCamera>.Instance, time);
    try
    {
        await foreach (var change in factory.WatchUsbCamerasAsync(stop.Token))
        {
            var known = $"{change.At.ToLocalTime():HH:mm:ss.fff}, known {(time.GetUtcNow() - change.At).TotalSeconds:F2} s later";
            Log($"{change.Camera.Name} (04A9:{change.Camera.ProductId:X4}, USB serial {change.Camera.SerialNumber ?? "none"}) " + change.Kind switch
            {
                CanonUsbChangeKind.Present => "is there",
                CanonUsbChangeKind.Arrived => $"arrived at {known}",
                _ => $"left at {known}",
            });
            Log($"  {change.Camera.InstanceId}");
            if (change.Kind is not CanonUsbChangeKind.Left && parse.GetValue(connectOpt))
                await OpenAndCloseAsync(factory, change.Camera, stop.Token);
        }
    }
    catch (OperationCanceledException) { /* the time is up, or Enter */ }
    catch (IOException ex)
    {
        Log($"The watch ended: {ex.Message}");
        return 1;
    }
    return 0;
}

async Task OpenAndCloseAsync(CanonCameraFactory factory, CanonUsbCamera usb, CancellationToken ct)
{
    var took = ClockWatch.StartNew(time);
    try
    {
        await using var body = OperatingSystem.IsWindows() && usb.WpdDeviceId is { } wpdDeviceId
            ? await factory.ConnectWpdAutoAsync(wpdDeviceId, ct)
            : factory.ConnectUsb(0x04A9, usb.ProductId);
        var opened = await body.OpenSessionAsync(ct);
        Log($"  OpenSession = {opened} after {took.Elapsed.TotalSeconds:F2} s: {body.Model}, serial {body.SerialNumber}, {body.TransportName}");
        if (opened is EdsError.OK) Log($"  CloseSession = {await body.CloseSessionAsync(CancellationToken.None)}");
    }
    catch (Exception ex) when (ex is IOException or COMException or InvalidOperationException)
    {
        Log($"  no session after {took.Elapsed.TotalSeconds:F2} s: {ex.GetType().Name}: {ex.Message}");
    }
}

// Paths written by the most recent CollectAsync. A mode that has to judge the pixels rather than the
// response code needs the file, and threading a path back through every call site would churn eight
// of them for one caller's benefit.
var lastDownloads = new List<string>();

// The exposure the body was on before this run touched it, so the teardown can hand it back.
EdsAv? entryAv = null;
EdsTv? entryTv = null;
EdsISOSpeed? entryIso = null;
var outDir = Path.Combine(Environment.CurrentDirectory, $"mlu-matrix_{time.GetLocalNow():yyyyMMdd_HHmmss}");
Directory.CreateDirectory(outDir);

void Log(string line) => Console.WriteLine($"[{clock.Elapsed:mm\\:ss\\.f}] {line}");

var cameras = new CanonCameraFactory(Microsoft.Extensions.Logging.Abstractions.NullLogger<CanonCamera>.Instance, time);
CanonCamera? camera = null;
if (parse.GetValue(transportOpt) is { } link && link.StartsWith("wifi:", StringComparison.Ordinal))
{
    var wifiHost = link["wifi:".Length..];
    var (guid, guidPath, created) = PairedClientGuid();
    Log($"PTP/IP: {wifiHost}, client GUID from {guidPath}{(created ? " (new: the camera will ask to pair, press OK on it)" : "")}");
    // The viewer's name as well as its GUID: one pairing on the body then serves both programs.
    camera = cameras.ConnectWifi(wifiHost, "FC.SDK Viewer", guid);
}
else if (OperatingSystem.IsWindows())
{
    foreach (var (deviceId, friendlyName) in CanonCamera.EnumerateWpdCameras())
    {
        Log($"Found: {friendlyName}");
        camera = await cameras.ConnectWpdAutoAsync(deviceId);
        break;
    }
}
if (camera is null) { Log("No camera."); return 1; }

Log($"Transport: {camera.TransportName}");
if (camera.TransportFallbackReason is { } why) Log($"  raw ioctl rejected: {why}");

EdsError err;
try
{
    err = await camera.OpenSessionAsync();
}
catch (COMException ex)
{
    // ERROR_BUSY means another client already owns the device — NINA, EOS Utility, a stuck earlier
    // run. Worth naming, because the stack trace it used to print points at the property-request
    // deep inside session open and reads like a wire-format bug rather than "something else has it".
    Log(ex.HResult == unchecked((int)0x800700AA)
        ? "OpenSession: the camera is held by another application (ERROR_BUSY). Disconnect it there first."
        : $"OpenSession threw {ex.GetType().Name}: {ex.Message}");
    await camera.DisposeAsync();
    return 1;
}
catch (IOException ex)
{
    // PTP/IP: the body off the network or not waiting, a pairing nobody confirmed, or a GUID the
    // body refuses. Every one is an IOException, and the transport's message says which and what to do.
    Log($"OpenSession: {ex.Message}");
    await camera.DisposeAsync();
    return 1;
}
Log($"OpenSession = {err}");
if (err is not EdsError.OK) { await camera.DisposeAsync(); return 1; }

camera.ObjectAdded += (_, e) =>
{
    objects.Enqueue((clock.Elapsed, e.ObjectHandle));
    Log($"  *** ObjectAdded  handle=0x{e.ObjectHandle:X8}");
};
// Verbose in --diag: when a release is refused the only account of why is whatever the body
// volunteers on the event stream, and it volunteers it to nobody in particular.
if (mode is "diag")
{
    camera.PropertyChanged += (_, e) => Log($"       evt prop {e.PropertyId} = 0x{e.Value:X} ({e.Value})");
    camera.StateChanged += (_, e) => Log($"       evt state {e.EventType} param=0x{e.Param:X}");
}
camera.StartEventPolling(TimeSpan.FromMilliseconds(200));

if (cameraScript is not null)
{
    // None of the experiments' setup below: a script states what it wants, and leaves the rest of the
    // body as it found it.
    var file = parse.GetValue(scriptFileArg)!;
    Log($"Model: {camera.Model}  Serial: {camera.SerialNumber}  Battery: {camera.BatteryLevelPercent}%");
    Log($"Running {file.Name}");
    ScriptRunResult result;
    try
    {
        using var scriptCamera = new CanonScriptCamera(camera);
        result = await new ScriptRunner(scriptCamera, new ConsoleScriptHost(Log), time).RunAsync(cameraScript);
    }
    finally
    {
        await camera.StopEventPollingAsync();
        Log($"CloseSession = {await camera.CloseSessionAsync()}");
        await camera.DisposeAsync();
    }

    var transcript = Path.Combine(outDir, $"script-{Path.GetFileNameWithoutExtension(file.Name)}.txt");
    await File.WriteAllLinesAsync(transcript,
        [$"{file.Name} on {camera.Model} ({camera.TransportName})", result.Summary, "", .. result.Steps.Select(s => s.ToString())]);
    Console.WriteLine();
    Log($"======== {file.Name}: {result.Summary} ========");
    Log($"Transcript: {transcript}");
    return result.Succeeded ? 0 : 1;
}

if (mode is "cfnmenu")
{
    // Writes C.Fn values and restores them; sets nothing else up (no capture destination, no drive).
    Log($"Model: {camera.Model}  Serial: {camera.SerialNumber}  Battery: {camera.BatteryLevelPercent}%");
    try
    {
        return await CfnMenu.RunAsync(camera, Log, time, Path.Combine(outDir, "cfnmenu.txt"), parse.GetValue(firstRowOpt), parse.GetValue(rowsOpt), parse.GetValue(cfnValueOpt), parse.GetValue(cfnWordOpt), parse.GetValue(cfnUnwritableOpt));
    }
    finally
    {
        await camera.StopEventPollingAsync();
        Log($"CloseSession = {await camera.CloseSessionAsync()}");
        await camera.DisposeAsync();
    }
}

if (mode is "cfnwalk")
{
    // Writes nothing: the operator changes the menu, the walk files what the body announces.
    Log($"Model: {camera.Model}  Serial: {camera.SerialNumber}  Battery: {camera.BatteryLevelPercent}%");
    try
    {
        return await CfnWalk.RunAsync(camera, Log, time, outDir, parse.GetValue(firstRowOpt), parse.GetValue(rowsOpt));
    }
    finally
    {
        await camera.StopEventPollingAsync();
        Log($"CloseSession = {await camera.CloseSessionAsync()}");
        await camera.DisposeAsync();
    }
}

if (mode is "watch")
{
    // The "change it on the body, see what moves" method (the lens AF/MF switch, the movie lever)
    // without unplugging: inside our session remote mode is on, so the body's own buttons and menus
    // work, where with only Windows' driver attached a 6D answers every button with "busy". Nothing is
    // set up and nothing is written; the session is the whole point.
    Log($"Model: {camera.Model}  Serial: {camera.SerialNumber}  Battery: {camera.BatteryLevelPercent}%");
    var watchSeconds = parse.GetValue(secondsOpt);
    Log(watchSeconds > 0
        ? $"Watching for {watchSeconds} s. Change things on the body now."
        : "Watching. Change things on the body now; press Enter here to stop.");

    camera.PropertyChanged += (_, e) =>
    {
        var name = e.IsMapped ? e.PropertyId.ToString() : "(unmapped)";
        Log($"  prop 0x{e.PtpCode:X4} {name,-24} = 0x{e.Value:X8} ({e.Value})");
    };
    camera.StateChanged += (_, e) => Log($"  state {e.EventType} param=0x{e.Param:X}");

    static string Key(CanonCustomFunctionEntry e) => $"C.Fn {e.GroupId} #{e.MenuNumber} 0x{e.FunctionId:X4}";
    Dictionary<string, string>? lastCfn = null;
    string? lastCfnHex = null;
    async Task DiffCfnAsync(string why)
    {
        var (cfnErr, block) = await camera.GetCustomFunctionBlockAsync(refresh: true);
        if (cfnErr is not EdsError.OK || block is null) { Log($"  C.Fn block: {cfnErr}"); return; }
        var now = block.Entries.ToDictionary(Key, e => string.Join(",", e.Values));
        if (lastCfn is null)
        {
            Log($"  C.Fn block, {block.RawData.Length} bytes ({why}):");
            foreach (var (k, v) in now) Log($"    {k} = {v}");
        }
        else
        {
            foreach (var (k, v) in now)
                if (!lastCfn.TryGetValue(k, out var was)) Log($"  C.Fn NEW  {k} = {v}");
                else if (was != v) Log($"  C.Fn CHANGED {k}: {was}  ->  {v}");
            foreach (var k in lastCfn.Keys.Except(now.Keys)) Log($"  C.Fn GONE {k} (was {lastCfn[k]})");
        }
        // The block as received, whenever it differs from the last one: the decoded lines above are an
        // interpretation, and these bytes are what a test fixture or a second opinion needs.
        var hex = Convert.ToHexString(block.RawData);
        if (hex != lastCfnHex) Log($"  C.Fn raw ({block.RawData.Length} bytes): {hex}");
        lastCfnHex = hex;
        lastCfn = now;
    }

    using var stop = StopAfterOrAtEnter(watchSeconds);

    try
    {
        await DiffCfnAsync("at start");
        // A menu change may or may not be announced on the event stream; re-asking every two seconds
        // finds it either way, and the property lines above show which it was.
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), time, stop.Token); }
            catch (OperationCanceledException) { break; }
            await DiffCfnAsync("refresh");
        }
    }
    finally
    {
        await camera.StopEventPollingAsync();
        Log($"CloseSession = {await camera.CloseSessionAsync()}");
        await camera.DisposeAsync();
    }
    return 0;
}

int failures = 0;
try
{
    Log($"Model: {camera.Model}  Serial: {camera.SerialNumber}  Battery: {camera.BatteryLevelPercent}%");
    Log($"0x9130 ResetMirrorLockupState supported: {camera.SupportedOperations.Contains(0x9130)}");
    Log($"0x9128 RemoteReleaseOn supported:        {camera.SupportedOperations.Contains(0x9128)}");

    // Card, not host. A host-destination frame sits in the body's RAM until someone fetches it,
    // and two un-fetched frames are enough to make the next release answer DeviceBusy — a failure
    // mode with nothing to do with the question being asked, which cost a whole matrix run. On the
    // card the body owns its own storage and every exposure still announces itself as ObjectAddedEx.
    var dest = parse.GetValue(hostOpt) ? CanonCaptureDestination.Host : CanonCaptureDestination.Card;
    Log($"CaptureDestination={dest} = {await camera.SetCaptureDestinationAsync(dest)}");

    // Anything a previous (or crashed) run left un-fetched keeps the body busy. Handles are given
    // on the command line because a dead process took its own list to the grave.
    foreach (var handle in parse.GetValue(releaseOpt) ?? [])
        Log($"TransferComplete(0x{handle:X8}) = {await camera.TransferCompleteAsync(handle)}");
    // Not SetAutoPowerOffAsync: a 6D refuses 0xD114 with DeviceBusy in every state tried — drained,
    // under UILock, in live view — and announces no allowed values for it, so auto power-off is a
    // camera-menu setting here. The old line logged "AutoPowerOff=off = DeviceBusy" every run, which
    // read as if the harness were managing power when it could not. 0x911D is what actually works.
    Log($"KeepDeviceOn = {await camera.KeepDeviceOnAsync()}");
    // Self-timer drive was left set by an earlier session and adds a delay to every release; the
    // matrix wants the plainest possible release.
    Log($"DriveMode=Single = {await camera.SetDriveModeAsync(EdsDriveMode.SingleShooting)}");

    var (aeErr, ae) = await camera.GetAEModeAsync();
    var (tvErr, tv) = await camera.GetShutterSpeedAsync();
    Log($"AEMode = {ae} ({aeErr})   Tv = {tv} ({tvErr})");

    // Snapshot the exposure so the teardown can put it back. Several modes move all three: `meter`
    // sweeps ISO and ends on the last rung, `afpress` picks an ISO by metering and sets an aperture.
    // The teardown used to force Tv to a hardcoded 1/60 and ignore Av and ISO entirely, so a run left
    // the body on ISO 6400 at f/2.8 and the next hand-held shot inherited it.
    if (tvErr is EdsError.OK) entryTv = tv;
    if (await camera.GetApertureAsync() is (EdsError.OK, var entryAvValue)) entryAv = entryAvValue;
    if (await camera.GetISOAsync() is (EdsError.OK, var entryIsoValue)) entryIso = entryIsoValue;
    Log($"Exposure on entry: Av {entryAv?.ToString() ?? "?"}, Tv {entryTv?.ToString() ?? "?"}, ISO {entryIso?.ToString() ?? "?"}");

    // Printed every run, because EdsDriveMode's numbering is EDSDK's and not necessarily this body's:
    // a 450D was found sitting on 0x11, which the enum does not contain at all. Self-timer tests take
    // their value from --drive, chosen off this list rather than guessed from the enum.
    var driveValues = await camera.GetAllowedValuesAsync(EdsPropertyId.DriveMode);
    Log("DriveMode allowed: " + (driveValues is null
        ? "none announced"
        : string.Join(", ", driveValues.Select(v => $"0x{v:X}({(EdsDriveMode)v})"))));

    if (mode is "clack")
    {
        // Counting clacks does not work — an ordinary release is already mirror-up/shutter/mirror-down
        // inside ~100 ms. What a person CAN judge is whether anything happened at the instant of the
        // release, ten seconds before the exposure. Lockup engaged puts a mirror flip there; lockup
        // ignored leaves it silent and does everything at the end. Run with lockup off first so the
        // "silent at T+0" case is heard before the one being tested.
        // The two rounds are timing-identical — image at T+11s either way — so the log as it stood
        // could not tell them apart and the whole test rested on hearing one clack. Recording every
        // event record against its offset from the release makes the comparison objective: if the
        // body does something extra at T+0 with lockup armed, it shows up as a record the other
        // round does not have.
        var sinceFire = ClockWatch.StartNew(time);
        var round = "setup";
        var timeline = new ConcurrentQueue<string>();
        void Note(string what)
        {
            var line = $"[{round}] +{sinceFire.Elapsed.TotalSeconds,5:F1}s {what}";
            timeline.Enqueue(line);
            Log("    " + line);
        }
        camera.PropertyChanged += (_, e) => Note($"prop {e.PropertyId} = 0x{e.Value:X}");
        camera.StateChanged += (_, e) => Note($"state {e.EventType} = 0x{e.Param:X}");

        foreach (var mlu in new[] { EdsMirrorUpSetting.Off, EdsMirrorUpSetting.On })
        {
            Console.WriteLine();
            Log($"########## MIRROR LOCKUP {mlu.ToString().ToUpperInvariant()} ##########");
            Log($"  set = {await camera.SetMirrorLockupAsync(mlu)}");
            await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
            await camera.DrainEventsAsync();
            var (_, setting) = await camera.GetRawPropertyAsync(0xD13A);
            Log($"  0xD13A reads {setting} — {(setting == (uint)mlu ? "confirmed" : "MISMATCH, result is void")}");
            Log($"  drive 0x{SelfTimerDrive:X} = {await camera.SetRawPropertyAsync(0xD106, SelfTimerDrive)}");
            await camera.DrainEventsAsync();

            // Beeped, because this harness's stdout is not on the listener's screen — it goes to a
            // tool result — so a printed "FIRED NOW" reaches them late and out of band. The beeps
            // come from the machine next to the camera and stop one second BEFORE the release, so
            // the cue never masks the sound being listened for: three beeps, one second of silence,
            // then the shutter command. Anything the camera does, it does after that silence.
            for (int i = 12; i > 0; i--)
            {
                if (i <= 5 || i % 5 == 0) Log($"  ... firing in {i}s");
                if (i is 4 or 3 or 2 && OperatingSystem.IsWindows()) Console.Beep(1200, 120);
                await Task.Delay(TimeSpan.FromMilliseconds(i is 4 or 3 or 2 ? 880 : 1000), time);
            }

            objects.Clear();
            round = mlu.ToString();
            sinceFire.Restart();
            var sw = ClockWatch.StartNew(time);
            var e = await camera.TakePictureAsync();
            Log($"  >>>>> FIRED NOW <<<<<  ({e}) — one second after the last beep");
            for (int i = 1; i <= 12; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
                var got = !objects.IsEmpty;
                Log($"  T+{i,2}s{(got ? "   <<< image arrived — the exposure was HERE" : "")}");
                if (got) break;
            }
            Log($"  {mlu}: {await CollectAsync($"CLACK-{mlu}", TimeSpan.FromSeconds(10))} after {sw.Elapsed.TotalSeconds:F1}s");
            round = "between rounds";
        }

        // The whole point: the two rounds were previously indistinguishable in the log, so print
        // them side by side and let a difference — or the absence of one — be the finding.
        Console.WriteLine();
        Log("======== EVENT TIMELINE, BY ROUND (offsets are from the release) ========");
        string[] snapshot;
        snapshot = [.. timeline];
        foreach (var tag in new[] { "Off", "On" })
        {
            Log($"--- lockup {tag} ---");
            var rows = snapshot.Where(l => l.StartsWith($"[{tag}]", StringComparison.Ordinal)).ToArray();
            if (rows.Length is 0) Log("  (no event records at all in this round)");
            foreach (var row in rows) Log("  " + row);
        }
        return 0;
    }

    if (mode is "mluself")
    {
        // The measurement nobody has taken: with MLU armed and a self-timer running, does the mirror
        // actually go up during the countdown? A delivered file cannot answer it — the 6D delivers a
        // file either way — and the mirror is back down by the time anyone looks afterwards. So watch
        // 0xD1BF continuously across the whole countdown instead of sampling it at the ends.
        const ushort MirrorLockUpState = 0xD1BF;
        const ushort MirrorUpSetting = 0xD13A;

        var drive = SelfTimerDrive;
        Log($"MLU -> On = {await camera.SetMirrorLockupAsync(EdsMirrorUpSetting.On)}");
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
        await camera.DrainEventsAsync();
        var (_, mluSetting) = await camera.GetRawPropertyAsync(MirrorUpSetting);
        Log($"0xD13A reads {mluSetting} — MLU is {(mluSetting == 1 ? "CONFIRMED ON" : "NOT ON, stop here")}");
        if (mluSetting is not 1) return 1;

        Log($"DriveMode -> 0x{drive:X} = {await camera.SetRawPropertyAsync(0xD106, drive)}");
        await camera.DrainEventsAsync();
        var (_, driveNow) = await camera.GetPropertyAsync(EdsPropertyId.DriveMode);
        Log($"DriveMode reads 0x{driveNow:X}");

        objects.Clear();
        camera.PropertyChanged += (_, e) =>
        {
            if (e.PropertyId is EdsPropertyId.MirrorLockUpState)
                Log($"  !! 0xD1BF event -> 0x{e.Value:X}");
        };

        // Lead-in so a human can be listening at the right moment. The mirror is the instrument here:
        // 0xD1BF does not report live position on this body, so two distinct clacks (mirror, then
        // shutter) versus one is the only available evidence that lockup engaged.
        if (parse.GetValue(waitOpt) is var lead && lead > 0)
        {
            for (int i = lead; i > 0; i--)
            {
                if (i <= 5 || i % 5 == 0) Log($"  ... firing in {i}s — LISTEN");
                await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
            }
        }

        var sw = ClockWatch.StartNew(time);
        Log($"release = {await camera.TakePictureAsync()}  ({sw.ElapsedMilliseconds} ms)");
        uint last = uint.MaxValue;
        while (sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            var (e, v) = await camera.GetRawPropertyAsync(MirrorLockUpState);
            if (e is EdsError.OK && v != last)
            {
                Log($"  [{sw.Elapsed.TotalSeconds,5:F1}s] 0xD1BF = 0x{v:X}{(v != 0 ? "   <<< MIRROR UP" : "")}");
                last = v;
            }
            if (!objects.IsEmpty) break;
            await Task.Delay(TimeSpan.FromMilliseconds(150), time);
        }
        Log($"image after {sw.Elapsed.TotalSeconds:F1}s: {await CollectAsync("SELF", TimeSpan.FromSeconds(20))}");
        return 0;
    }

    if (mode is "mlucheck")
    {
        // Does a MirrorUpSetting write actually land? SetMirrorLockupAsync trusts the response code
        // on the property path, and this body ACKs the write while shooting straight through it.
        const ushort MirrorUpSetting = 0xD13A;
        const ushort MirrorLockUpState = 0xD1BF;
        var allowed = await camera.GetAllowedValuesAsync(EdsPropertyId.MirrorUpSetting);
        Log("0xD13A allowed values: " + (allowed is null ? "none announced" : string.Join(',', allowed)));

        foreach (var want in new[] { EdsMirrorUpSetting.On, EdsMirrorUpSetting.Off })
        {
            var (beforeErr, before) = await camera.GetRawPropertyAsync(MirrorUpSetting);
            var setErr = await camera.SetMirrorLockupAsync(want);
            await Task.Delay(TimeSpan.FromMilliseconds(2500), time);
            await camera.DrainEventsAsync();
            var (afterErr, after) = await camera.GetRawPropertyAsync(MirrorUpSetting);
            var (stateErr, state) = await camera.GetRawPropertyAsync(MirrorLockUpState);
            Log($"  set {want}: {setErr} | 0xD13A {before}({beforeErr}) -> {after}({afterErr}) "
                + $"| 0xD1BF {state}({stateErr}) | SDK claims {camera.MirrorLockupEnabled}");
            Log($"  => the write {(after == (uint)want ? "LANDED" : "DID NOT LAND — the ACK was empty")}");
        }
        return 0;
    }

    if (mode is "movie")
    {
        // Is the still/movie lever visible over PTP? Nothing is assumed about WHICH property reports
        // it: every announced code is dumped to a labelled file, and the two lever positions are
        // diffed. That is how the lens AF/MF switch was found, after an attempt to reason from a
        // property's allowed-value list got it wrong.
        //
        // Worth knowing because of the failure it would otherwise cause: if a still release is
        // discarded in movie mode, the caller gets OK and no image, which is the same shape as the
        // mirror-lockup trap and cost a session each time it has appeared.
        var tag = parse.GetValue(tagOpt) ?? "run";

        Log($"AEMode = {ae}");
        var (evfModeErr, evfMode) = await camera.GetRawPropertyAsync(0xD1B1);
        var evfModeAllowed = await camera.GetAllowedValuesAsync(EdsPropertyId.Evf_Mode);
        Log($"0xD1B1 Evf_Mode = {evfMode} ({evfModeErr}), allowed: "
            + (evfModeAllowed is null ? "none announced" : string.Join(",", evfModeAllowed)));

        // Live view is the other half: the envelope's image record is type 1 or 11 for stills and 9 for
        // movie mode, so the record types are an independent signal that needs no property at all.
        var recordTypes = new SortedSet<uint>();
        var lvErr = await camera.StartLiveViewAsync();
        Log($"\nStartLiveView = {lvErr}");
        if (lvErr is EdsError.OK)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1800), time);
            for (var i = 0; i < 12; i++)
            {
                var (recErr, records) = await camera.GetLiveViewRecordsAsync();
                if (recErr is EdsError.OK)
                    foreach (var r in records) recordTypes.Add(r.Type);
                await Task.Delay(TimeSpan.FromMilliseconds(150), time);
            }
            var hist = await camera.GetEvfHistogramAsync();
            Log($"  record types seen: {string.Join(", ", recordTypes.Select(t => $"0x{t:X}"))}");
            Log($"  image record 9 (movie) present: {recordTypes.Contains(9)}");
            Log($"  image record 1/11 (still) present: {recordTypes.Contains(1) || recordTypes.Contains(11)}");
            Log($"  histogram: {hist?.ToString() ?? "none"}");
            await camera.StopLiveViewAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(800), time);
        }

        // The dump goes next to the working directory rather than into the timestamped artefact folder,
        // so two runs land side by side and can be diffed without hunting.
        var snapshot = await camera.DumpPropertiesAsync();
        var dumpPath = Path.Combine(Environment.CurrentDirectory, $"movie-{tag}.txt");
        var lines = snapshot
            .OrderBy(p => p.PtpCode)
            .Select(p => $"0x{p.PtpCode:X4} {p.PropertyId?.ToString() ?? "(unmapped)",-28} = {p.Value,-12} "
                + $"allowed: {(p.AllowedValues is { Length: > 0 } a ? string.Join(",", a) : "-")}")
            .ToList();
        lines.Insert(0, $"# lever position: {tag}");
        lines.Insert(1, $"# AEMode={ae}  Evf_Mode=0x{evfMode:X}  LV={lvErr}  "
            + $"records={string.Join("/", recordTypes.Select(t => $"0x{t:X}"))}");
        await File.WriteAllLinesAsync(dumpPath, lines);

        // The question that decides whether any of this needs acting on: is a still release honoured in
        // this lever position, or does the body answer OK and produce nothing? The latter is the shape
        // of failure worth detecting, and the only way to know is to spend one actuation.
        if (parse.GetValue(shootOpt))
        {
            objects.Clear();
            await camera.DrainEventsAsync();
            var sw = ClockWatch.StartNew(time);
            var shotErr = await camera.TakePictureAsync();
            var shotMs = sw.Elapsed.TotalMilliseconds;
            var (delivered, shotBytes) = await CollectAsync($"MOVIE-{tag}", TimeSpan.FromSeconds(20));
            Log($"\nStill release with lever at '{tag}': {shotErr} in {shotMs:F0} ms, "
                + $"{(delivered ? $"IMAGE {shotBytes:N0} bytes" : "NO IMAGE")}");
            Log(delivered
                ? "  => a still capture works in this position; nothing to warn about."
                : "  => the release produced nothing. This is the silent-failure case worth detecting.");
        }

        Log($"\n{snapshot.Count} announced properties written to {dumpPath}");
        Log("Now flip the lever to the other position and run this again with a different --tag,");
        Log("then diff the two files. Any property that tracks the lever will stand out.");
        return 0;
    }

    if (mode is "mlushot")
    {
        // Exercises TakePictureWithMirrorLockupAsync end to end. Three things have to hold, and only
        // the first is about the photograph: it delivers a frame; it leaves the drive mode and the
        // lockup setting as it found them; and the marker that distinguishes a real lockup exposure
        // from an ordinary one is present.
        //
        // That marker matters because delivered files, frame sizes, 0xD1BF and total timing are all
        // identical either way. The only discriminator found is an OLCInfoChanged = 0x15 at +0.2 s,
        // against 0x10 -> 0xD with lockup off. It is an OLC group mask rather than a documented
        // mirror flag, and it earns its meaning from having been corroborated by an audible mirror and
        // a viewfinder that stayed black for a whole countdown.
        Log($"SupportsMirrorLockupCapture: {camera.SupportsMirrorLockupCapture}");
        Log($"MirrorLockupIsCustomFunction: {camera.MirrorLockupIsCustomFunction?.ToString() ?? "unknown"}");

        var (entryDriveErr, entryDriveMode) = await camera.GetDriveModeAsync();
        var entryLockup = camera.MirrorLockupEnabled;
        Log($"On entry: drive {entryDriveMode} ({entryDriveErr}), lockup {entryLockup?.ToString() ?? "unknown"}");

        var olc = new ConcurrentQueue<(double At, uint P1, uint P2)>();
        var watchClock = ClockWatch.StartNew(time);
        void OnState(object? _, CanonStateChangedEventArgs e)
        {
            if (e.EventType is CanonEventType.OLCInfoChanged)
                olc.Enqueue((watchClock.Elapsed.TotalSeconds, e.Param, 0));
        }
        camera.StateChanged += OnState;

        objects.Clear();
        watchClock.Restart();
        var mluErr = await camera.TakePictureWithMirrorLockupAsync();
        var elapsed = watchClock.Elapsed.TotalSeconds;
        var (gotMlu, mluBytes) = await CollectAsync("MLUSHOT", TimeSpan.FromSeconds(25));
        camera.StateChanged -= OnState;

        Log($"\nTakePictureWithMirrorLockup = {mluErr} after {elapsed:F1}s, "
            + $"{(gotMlu ? $"IMAGE {mluBytes:N0} bytes" : "NO IMAGE")}");

        (double At, uint P1, uint P2)[] seen;
        seen = [.. olc];
        Log($"OLCInfoChanged records: {(seen.Length is 0 ? "none" : string.Join(", ", seen.Select(s => $"0x{s.P1:X} at +{s.At:F1}s")))}");
        // 0x15 is an OLC GROUP MASK, not a flag value, so equality was the wrong test: this run
        // reported 0x17, which contains every bit of 0x15 plus one more, and an equality check called
        // that "absent". Test for containment instead. Being a mask also caps how much the marker can
        // ever prove; it earns its meaning from having once been corroborated by an audible mirror and
        // a viewfinder that stayed black for a whole countdown, not from the number itself.
        const uint LockupMask = 0x15;
        var marker = seen.FirstOrDefault(s => (s.P1 & LockupMask) == LockupMask);
        Log($"  lockup marker (0x{LockupMask:X} bits): "
            + (marker.P1 is not 0
                ? $"PRESENT as 0x{marker.P1:X} at +{marker.At:F1}s, consistent with raise-settle-expose"
                : "absent"));

        // The restore half. A self-timer left armed would silently delay every later exposure the
        // caller takes, which is the kind of side effect that gets blamed on the camera.
        var (exitDriveErr, exitDriveMode) = await camera.GetDriveModeAsync();
        Log($"\nAfter: drive {exitDriveMode} ({exitDriveErr}), lockup {camera.MirrorLockupEnabled?.ToString() ?? "unknown"}");
        var driveRestored = entryDriveErr is not EdsError.OK || exitDriveMode == entryDriveMode;
        Log($"  drive restored:  {(driveRestored ? "yes" : $"NO — left on {exitDriveMode}")}");
        Log($"  lockup restored: {(camera.MirrorLockupEnabled == entryLockup ? "yes" : $"NO — left {camera.MirrorLockupEnabled}")}");

        // The restore that could not happen inside the helper, now that the frame has been fetched.
        // This is the documented sequence rather than a workaround: an immediate restore was measured
        // failing on both settings while the identical write seconds later succeeded first time, the
        // difference being a frame still awaiting TransferComplete, which only the caller can clear.
        Log($"\nPending restore after capture: {camera.PendingMirrorLockupRestore?.ToString() ?? "nothing"}");
        if (camera.PendingMirrorLockupRestore is not null)
        {
            var applyErr = await camera.ApplyPendingMirrorLockupRestoreAsync();
            var (_, finalDrive) = await camera.GetDriveModeAsync();
            Log($"  ApplyPendingMirrorLockupRestore = {applyErr}");
            Log($"  now: drive {finalDrive}, lockup {camera.MirrorLockupEnabled?.ToString() ?? "unknown"}");
            Log($"  still pending: {camera.PendingMirrorLockupRestore?.ToString() ?? "nothing"}");
            driveRestored = finalDrive == entryDriveMode;
            Log(driveRestored && camera.MirrorLockupEnabled is not true
                ? "  => everything the helper changed is back."
                : "  *** something is STILL not restored.");
        }

        if (!gotMlu)
        {
            Log("\n*** No image. Before blaming the helper, note a control is needed: if a plain");
            Log("*** TakePictureAsync also fails right now, the body is not exposing at all.");
            objects.Clear();
            var ctrlErr = await camera.TakePictureAsync();
            var (gotCtrl, ctrlBytes) = await CollectAsync("MLUSHOT-CTRL", TimeSpan.FromSeconds(20));
            Log($"control plain release = {ctrlErr}, {(gotCtrl ? $"IMAGE {ctrlBytes:N0}" : "NO IMAGE")}");
            Log(gotCtrl
                ? "=> the body exposes fine, so the mirror-lockup path is what failed."
                : "=> the body is not exposing at all; this run proves nothing about lockup.");
            return 1;
        }

        return driveRestored ? 0 : 1;
    }

    if (mode is "power")
    {
        // Every run logs "AutoPowerOff=off = DeviceBusy", and that one line has two readings that
        // call for opposite actions: a write the body refused, or the documented no-op response to
        // setting a property to the value it already holds. Guessing was wrong once already today,
        // so this reads the value, reads its allowed list, and moves it — a write is only proven by
        // a read-back that changed.
        const ushort AutoPowerOff = 0xD114;

        var (readErr, current) = await camera.GetRawPropertyAsync(AutoPowerOff);
        var allowed = await camera.GetAllowedValuesAsync(EdsPropertyId.AutoPowerOffSetting);
        Log($"0xD114 currently {current} ({readErr})");
        Log($"0xD114 allowed:  {(allowed is null ? "none announced" : string.Join(", ", allowed))}");

        if (readErr is not EdsError.OK)
        {
            Log("*** The body does not report this property, so nothing below would mean anything.");
            return 1;
        }

        // DeviceBusy is Canon's generic refusal, not "read-only": this repo documents an undrained
        // event queue, a value already held, and a malformed record as three unrelated causes. So a
        // single busy write does not establish that the property cannot be written, and concluding
        // that from one attempt was reading a response code as truth again.
        //
        // The queue cause is already covered — SetPropertyBytesAsync drains and retries on busy — so
        // what is left is state: does the body accept this write under UILock, or in live view? Each
        // phase writes a value that DIFFERS from the current one, so a no-op can never explain a
        // pass, and each is judged on a read-back rather than its response code.
        var target = allowed?.FirstOrDefault(v => v != current)
            ?? (current == 0 ? 1u : 0u);
        Log($"\nTarget {target}, differs from {current} — a no-op cannot explain a pass.");

        async Task<(EdsError Set, uint After, bool Landed)> TryWriteAsync(string label, Func<Task> setup, Func<Task> teardown)
        {
            await setup();
            await camera!.DrainEventsAsync();
            var setErr = await camera.SetAutoPowerOffAsync(target);
            await Task.Delay(TimeSpan.FromMilliseconds(2000), time);
            await camera.DrainEventsAsync();
            var (_, got) = await camera.GetRawPropertyAsync(AutoPowerOff);
            await teardown();

            var landed = got == target;
            Log($"  {label,-22} set = {setErr,-12} reads back {got} => {(landed ? "LANDED" : "did not land")}");

            // Leave the body where it was found, so a later phase is not testing a changed baseline.
            if (landed)
            {
                await camera.SetAutoPowerOffAsync(current);
                await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
                await camera.DrainEventsAsync();
            }
            return (setErr, got, landed);
        }

        Log("");
        var plain = await TryWriteAsync("plain (drained)", () => Task.CompletedTask, () => Task.CompletedTask);

        // EDSDK takes the UI lock around some writes; a body that will not let a host change a menu
        // setting while the user could be in that menu is a plausible refusal this would clear.
        var locked = await TryWriteAsync("under UILock",
            async () => Log($"    SetUILock = {await camera.SetUILockAsync(true)}"),
            async () => Log($"    ResetUILock = {await camera.SetUILockAsync(false)}"));

        // The condition actually asked about. Live view is the body's busiest state, so if anything
        // makes this worse it is this — and if it makes it BETTER that is worth knowing too.
        var inLiveView = await TryWriteAsync("in live view",
            async () => { await camera.StartLiveViewAsync(); await Task.Delay(TimeSpan.FromMilliseconds(1500), time); },
            async () => { await camera.StopLiveViewAsync(); await Task.Delay(TimeSpan.FromMilliseconds(1000), time); });

        Log("");
        if (plain.Landed || locked.Landed || inLiveView.Landed)
        {
            Log("=> WRITABLE, but only in some states. The earlier 'not writable' verdict was wrong.");
            Log($"   plain {(plain.Landed ? "yes" : "no")}, UILock {(locked.Landed ? "yes" : "no")}, live view {(inLiveView.Landed ? "yes" : "no")}");
        }
        else
        {
            Log("=> Refused in all three states, and the body announces no allowed values for 0xD114.");
            Log("   That is as far as this can be pushed from the host: treat auto power-off as a");
            Log("   camera-menu setting, and use KeepDeviceOn (0x911D) to hold a body awake.");
            Log("   Still only one body — a 450D may differ, as it does for so much else.");
        }
        return 0;
    }

    if (mode is "meter")
    {
        // Is live-view record 17 real metering? Three questions, each with a way to fail.
        //
        // The record has been called "histogram — 4 channels x 256 bins x uint32" on the strength of
        // its size alone, which 4096 bytes of anything would satisfy. Structure, identity and
        // liveness all have to be shown separately.
        Log($"Av={parse.GetValue(avOpt)}: {await camera.SetApertureAsync(parse.GetValue(avOpt))}");
        Log($"Tv={parse.GetValue(tvOpt)}: {await camera.SetShutterSpeedAsync(parse.GetValue(tvOpt))}");

        await camera.StartLiveViewAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
        await camera.SetEvfAfSystemAsync(CanonEvfAfSystem.Live);

        var hist = await camera.GetEvfHistogramAsync();
        if (hist is not { } h)
        {
            Log("*** No histogram record. Either this body sends none, or the 4x256 grouping was");
            Log("*** rejected because the four channels did not count the same pixels.");
            await camera.StopLiveViewAsync();
            return 1;
        }

        // 1. Structure. The decoder already refused a payload whose four groups disagreed on the
        //    pixel count, so reaching here is itself the check; print it so it is visible.
        Log($"Structure: 4 x 256 bins, {h.PixelCount:N0} pixels per channel (all four agree)");
        Log($"Luma: {h}");

        // 2. Identity. Luma is a fixed blend of the colour channels, so of the 24 ways to assign four
        //    groups to (Y,R,G,B) only the right one satisfies Y = 0.299R + 0.587G + 0.114B. A scene
        //    where the channels differ — any indoor light is warm enough — makes that decisive.
        //    If the best fit is not clearly better than the next, this says so instead of asserting.
        double[] means = [Mean(h.Luma), Mean(h.Red), Mean(h.Green), Mean(h.Blue)];
        var fits = new List<(double Err, string Order)>();
        for (var y = 0; y < 4; y++)
        foreach (var (r, g, b) in Permutations(Enumerable.Range(0, 4).Where(i => i != y).ToArray()))
            fits.Add((Math.Abs(means[y] - (0.299 * means[r] + 0.587 * means[g] + 0.114 * means[b])),
                      $"Y={y} R={r} G={g} B={b}"));
        fits.Sort((a, b) => a.Err.CompareTo(b.Err));

        Log($"Channel means (as decoded Y,R,G,B): {string.Join(", ", means.Select(m => m.ToString("P1")))}");
        Log($"Best luma fit:   {fits[0].Order}  residual {fits[0].Err:P2}");
        Log($"Runner-up:       {fits[1].Order}  residual {fits[1].Err:P2}");
        Log(fits[0].Order is "Y=0 R=1 G=2 B=3"
            ? "  => the decoded order is confirmed."
            : "  *** the decoded order is WRONG — CanonEvfHistogram is mislabelling its channels.");
        if (fits[1].Err < fits[0].Err * 3)
            Log("  *** but the margin is thin. A scene with more colour separation would settle it.");

        // 3. Liveness. A static blob would survive every check above. Sweeping ISO must move it, and
        //    monotonically: this is the property that makes it a light meter rather than a constant.
        Log("\nExposure sweep — the histogram must track ISO, or it is not metering anything:");
        var sweep = new List<(EdsISOSpeed Iso, double Mean)>();
        foreach (var iso in new[] { EdsISOSpeed.ISO_100, EdsISOSpeed.ISO_400, EdsISOSpeed.ISO_1600, EdsISOSpeed.ISO_6400 })
        {
            var setErr = await camera.SetISOAsync(iso);
            await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
            var s = await camera.GetEvfHistogramAsync();
            if (s is not { } sh) { Log($"  {iso}: {setErr}, no frame"); continue; }
            sweep.Add((iso, sh.MeanLevel));
            Log($"  {iso,-12} mean {sh.MeanLevel,7:P2}   p99 {sh.Percentile(0.99),7:P1}   clipped high {sh.ClippedHighlights,6:P1}");
        }

        var rising = sweep.Count >= 3 && sweep.Zip(sweep.Skip(1)).All(p => p.Second.Mean >= p.First.Mean);
        Log(rising
            ? "  => monotonic in ISO. This is live metering of the actual exposure."
            : "  *** NOT monotonic — either the sweep clipped, or this record is not what it looks like.");

        await camera.StopLiveViewAsync();

        static double Mean(uint[] bins)
        {
            long total = 0, weighted = 0;
            for (var i = 0; i < bins.Length; i++) { total += bins[i]; weighted += (long)bins[i] * i; }
            return total is 0 ? 0 : weighted / (double)total / (bins.Length - 1);
        }

        static IEnumerable<(int, int, int)> Permutations(int[] v) =>
        [
            (v[0], v[1], v[2]), (v[0], v[2], v[1]), (v[1], v[0], v[2]),
            (v[1], v[2], v[0]), (v[2], v[0], v[1]), (v[2], v[1], v[0]),
        ];
        return 0;
    }

    if (mode is "afpress")
    {
        // Does 0x9128's p2 drive autofocus? Neither timing nor delivery could tell: with the cap on,
        // an "AF" press delivered a frame in 146 ms, far too quick to be a failed hunt, so probably
        // no AF was attempted — but "probably" is not a measurement. Listening did not settle it
        // either: no motor was heard on any row, and "I heard nothing" is the one report a listening
        // test cannot distinguish from "I missed it".
        //
        // So the observable is the delivered frame's own sharpness: each row starts from focus,
        // departs it by a fixed small amount, and a row that autofocused comes back sharp.
        //
        // That only means something against controls, because a sharpness measure that cannot see
        // focus would rank four defocused frames "all equal" and look exactly like a null result.
        // Each round therefore carries both ends of the scale:
        //
        //   blur — defocused, then released with no focus command at all   (known soft)
        //   doaf — defocused, then 0x9154 DoAf, proven on this body        (known sharp)
        //
        // If blur and doaf do not separate, the instrument is blind and the p2 rows are void — which
        // is what the previous run reported, for a reason worth keeping written down. The defocus
        // used to accumulate: NearLarge x6 at the top of every row, never undone, so by the second
        // row the lens sat on its near mechanical stop and contrast AF had no gradient left to climb.
        // Eight rows scored alike and it looked precisely like the sought-after null.
        //
        // Two changes follow from that. The defocus is now small and re-established from focus every
        // row, so it stays recoverable; and the setup is verified rather than assumed, by watching the
        // live-view JPEG shrink when the lens leaves focus. Cap OFF, lens switch at AF.
        const ushort RemoteReleaseOn = 0x9128, RemoteReleaseOff = 0x9129;

        var (_, focus) = await camera.GetFocusStateAsync();
        Log($"Focus: {focus}");
        if (!focus.AutoFocusAvailable) { Log("*** Autofocus unavailable — mount a lens, switch to AF."); return 1; }

        // The first pass ran f/5.6 1/125 at whatever ISO the body held and came back at 1% of full
        // scale. Underexposure is not neutral here: it buries scene structure under read noise,
        // which is the one thing a sharpness measure must not be reading.
        Log($"Av={parse.GetValue(avOpt)}: {await camera.SetApertureAsync(parse.GetValue(avOpt))}");
        Log($"Tv={parse.GetValue(tvOpt)}: {await camera.SetShutterSpeedAsync(parse.GetValue(tvOpt))}");

        // ...so the ISO is metered rather than guessed. The body is in Manual, so nothing else will
        // do it, and a run whose exposure was wrong is a run wasted — as the first one was.
        await camera.StartLiveViewAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
        await camera.SetEvfAfSystemAsync(CanonEvfAfSystem.Live);

        const double TargetLevel = 0.20;
        (EdsISOSpeed Iso, double Mean)? best = null;
        foreach (var candidate in new[]
        {
            EdsISOSpeed.ISO_100, EdsISOSpeed.ISO_200, EdsISOSpeed.ISO_400, EdsISOSpeed.ISO_800,
            EdsISOSpeed.ISO_1600, EdsISOSpeed.ISO_3200, EdsISOSpeed.ISO_6400,
        })
        {
            await camera.SetISOAsync(candidate);
            await Task.Delay(TimeSpan.FromMilliseconds(900), time);
            if (await camera.GetEvfHistogramAsync() is not { } m) continue;
            Log($"  meter {candidate,-12} mean {m.MeanLevel,7:P2}  clipped high {m.ClippedHighlights,6:P1}");
            if (best is null || Math.Abs(m.MeanLevel - TargetLevel) < Math.Abs(best.Value.Mean - TargetLevel))
                best = (candidate, m.MeanLevel);
        }
        await camera.StopLiveViewAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1000), time);

        if (best is not { } pick)
        {
            Log("*** The meter never answered, so the exposure would be a guess again. Refusing.");
            return 1;
        }
        Log($"ISO={pick.Iso} (metered {pick.Mean:P1}, target {TargetLevel:P0}): {await camera.SetISOAsync(pick.Iso)}");
        if (pick.Mean < 0.05)
            Log("*** Even the best rung is very dark — expect the sharpness controls not to separate.");

        // A cap, not a recipe: SetUpRowAsync steps until the frame has measurably shrunk and stops.
        const int DefocusSteps = 14;

        // How small the live-view JPEG must get before the lens counts as off focus.
        //
        // 10% is chosen from what the rig can actually deliver, not from what would be comfortable.
        // A subject at ~80 cm sits close to an EF50mm's 0.35 m minimum, so driving to the near stop
        // barely blurs it: 14 steps plateau at 12% below the focused size (124K -> 110K), the plateau
        // being the mechanical stop. An earlier 25% bar was therefore unreachable and voided every
        // row. 10% still clears the ~3% frame-to-frame wobble by 4x, and the CR2 sharpness measure
        // this only has to set up for is far more sensitive than JPEG size.
        const double DefocusTarget = 0.90;

        // The live-view JPEG's size is a focus gauge, and a free one: a sharper frame carries more
        // high-frequency detail and compresses worse. This body was measured going 51 -> 120 KB when
        // DoAf pulled it into focus. Averaging a few frames because the size wobbles with noise.
        async Task<int> FrameSizeAsync()
        {
            var total = 0;
            var got = 0;
            for (var i = 0; i < 4; i++)
            {
                var (err, jpeg) = await camera!.GetLiveViewFrameAsync();
                if (err is EdsError.OK && jpeg.Length > 0) { total += jpeg.Length; got++; }
                await Task.Delay(TimeSpan.FromMilliseconds(120), time);
            }
            return got is 0 ? 0 : total / got;
        }

        // Run focus in, then back out by a fixed amount, checking both ends against the frame size.
        //
        // The previous version drove NearLarge x6 at the top of every row and never undrove it, so
        // the defocus accumulated: by the second row the lens was pinned at the near mechanical stop
        // and every remaining frame was equally, maximally blurred. That is what made eight rows
        // score alike — and it looked exactly like the null result being hunted for. The fix is that
        // each row starts from focus and departs it by the same small, recoverable amount.
        async Task<(bool Ok, int Focused, int Defocused, string Note)> SetUpRowAsync(int defocusSteps)
        {
            await camera!.StartLiveViewAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
            await camera.SetEvfAfSystemAsync(CanonEvfAfSystem.Live);

            var afErr = await camera.AutoFocusLiveViewAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(4000), time);
            await camera.CancelAutoFocusAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(500), time);
            var focused = await FrameSizeAsync();

            // The defocus is defined by its measured optical effect, not by a step count. A fixed
            // count cannot be right for an unknown lens and scene: three NearLarge steps moved the
            // frame only 3% on an EF50mm at f/2.8 — nowhere near out of focus, since this body runs
            // ~120K focused against ~51K defocused — while six accumulated onto the mechanical stop
            // when they were never undone. So step until the frame has actually shrunk, and cap it.
            var driven = 0;
            var defocused = focused;
            while (driven < defocusSteps && defocused > focused * DefocusTarget)
            {
                if (await camera.DriveLensAsync(EdsDriveLensStep.NearLarge) is not EdsError.OK) break;
                driven++;
                await Task.Delay(TimeSpan.FromMilliseconds(300), time);
                defocused = await FrameSizeAsync();
            }

            // Both ends have to be shown, or "defocused" is an assumption. A frame that did not
            // shrink means either the AF never focused or the lens never moved, and in both cases
            // the row cannot distinguish a focus command from a no-op.
            var shrank = focused > 0 && defocused > 0 && defocused <= focused * DefocusTarget;
            var note = $"AF {afErr}, {driven} steps, {focused / 1024}K -> {defocused / 1024}K "
                + $"({(focused is 0 ? 0 : 100 - defocused * 100 / focused)}% smaller)";
            return (shrank, focused, defocused, note);
        }


        // Two things to put right once, before any row runs.
        Log("\nResetting the lens and the AF frame");
        await camera.StartLiveViewAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
        await camera.SetEvfAfSystemAsync(CanonEvfAfSystem.Live);

        // In Live (FlexiZone-Single) the magnification frame IS the AF frame, so a zoom pan from any
        // earlier session leaves the AF point wherever it was last dragged — the zoom measurements
        // left it in the bottom-right corner, so contrast AF was hunting on the corner of the room
        // rather than the subject, and answering OK for it.
        //
        // Centred while magnified, then zoomed back out: the centred frame carries over. (A pan at
        // 1x is accepted too, measured on a 6D and an R6 in issue #21; this comment used to say it
        // was discarded, which was arithmetic rather than a measurement.)
        await camera.SetEvfZoomAsync((uint)CanonEvfZoom.X5, verify: false);
        await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
        if (await camera.GetEvfZoomRectAsync() is { SensorWidth: > 0, Width: > 0 } r)
        {
            var (cx, cy) = ((r.SensorWidth - r.Width) / 2, (r.SensorHeight - r.Height) / 2);
            var (posErr, landed) = await camera.SetEvfZoomPositionAsync(cx, cy);
            Log($"  AF frame centred at ({cx},{cy}): {posErr}, landed {landed}");
        }
        else Log("  *** no zoom rect, so the AF frame position could not be reset");
        await camera.SetEvfZoomAsync((uint)CanonEvfZoom.Fit, verify: false);
        await Task.Delay(TimeSpan.FromMilliseconds(1200), time);

        // The lens may be sitting on its near stop from a previous run, and the first row's AF would
        // then have to recover from the worst possible starting point.
        for (var i = 0; i < 8; i++) { await camera.DriveLensAsync(EdsDriveLensStep.FarLarge); await Task.Delay(TimeSpan.FromMilliseconds(200), time); }
        await camera.StopLiveViewAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1000), time);

        var scores = new List<(int Round, string Tag, double Score)>();
        int busyRows = 0;
        foreach (var round in new[] { 1, 2 })
        foreach (var (tag, p2) in new (string, uint?)[] { ("blur", null), ("doaf", null), ("p2is0", 0), ("p2is1", 1) })
        {
            var setup = await SetUpRowAsync(DefocusSteps);
            Log($"\nround {round}, {tag} — {setup.Note}");
            if (!setup.Ok)
            {
                Log("  *** setup failed: the frame did not shrink, so the lens is not verifiably off");
                Log("  *** focus. Nothing this row produced could distinguish a focus command — void.");
                await camera.StopLiveViewAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
                continue;
            }

            // DoAf needs live view; the other rows must not have it, since entering live view is
            // itself a focus opportunity on a body doing contrast AF.
            //
            // The hunt MUST be cancelled before live view goes away. Tearing down live view with a
            // hunt still in flight wedged this body for three solid minutes — every subsequent
            // release answered DeviceBusy, including the controls, which invalidated a whole run.
            // 0x9154 returns on acceptance, not on focus, so its OK says nothing about whether the
            // lens has stopped moving. AfCancel is not a tidy-up here, it is what keeps the body
            // usable.
            string focusNote = "none";
            if (tag is "doaf")
            {
                var afErr = await camera.AutoFocusLiveViewAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(4000), time);
                var cancelErr = await camera.CancelAutoFocusAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(500), time);
                // The control has to prove it recovered the focus it was meant to recover, not just
                // that the command was accepted. Back near the focused size means it worked.
                var recovered = await FrameSizeAsync();
                focusNote = $"0x9154 = {afErr}, 0x9160 = {cancelErr}, "
                    + $"{setup.Defocused / 1024}K -> {recovered / 1024}K "
                    + $"({(recovered > setup.Defocused * 1.1 ? "RECOVERED" : "did NOT recover")})";
            }
            await camera.StopLiveViewAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
            await camera.DrainEventsAsync();

            var pressMs = 0d;
            if (p2 is { } stage)
            {
                Log("  LISTEN NOW (3 beeps, then the press)");
                for (int i = 0; i < 3; i++)
                {
                    if (OperatingSystem.IsWindows()) Console.Beep(1200, 120);
                    await Task.Delay(TimeSpan.FromMilliseconds(700), time);
                }
            }

            objects.Clear();
            await camera.DrainEventsAsync();
            var sw = ClockWatch.StartNew(time);
            EdsError e1;
            if (p2 is { } s2)
            {
                e1 = await camera.SendRawCommandAsync(RemoteReleaseOn, 3, s2);
                pressMs = sw.Elapsed.TotalMilliseconds;
                await Task.Delay(TimeSpan.FromMilliseconds(2500), time);
                await camera.SendRawCommandAsync(RemoteReleaseOff, 2);
                await camera.SendRawCommandAsync(RemoteReleaseOff, 1);
            }
            else
            {
                // The controls release the ordinary way, so the only thing that differs between a
                // control and a p2 row is the focus command under test.
                e1 = await camera.TakePictureAsync();
                pressMs = sw.Elapsed.TotalMilliseconds;
            }
            var (got, bytes) = await CollectAsync($"{round}{tag}", TimeSpan.FromSeconds(12));
            Log($"  {tag}: release = {e1}   focus {focusNote}   {pressMs:F0} ms   {(got ? $"IMAGE {bytes:N0}" : "no image")}");

            // Score it now, while the file is to hand. The verdict is the whole point of the mode and
            // used to be computed by a throwaway script outside the repo, which made the result
            // unreproducible.
            if (got && lastDownloads.FirstOrDefault() is { } shotPath)
            {
                try
                {
                    var score = FocusScore.Measure(shotPath);
                    scores.Add((round, tag, score));
                    Log($"  sharpness {score:F4}");
                }
                catch (Exception ex)
                {
                    Log($"  *** could not score {Path.GetFileName(shotPath)}: {ex.Message}");
                }
            }

            // A wedged body answers DeviceBusy to everything, and the rows keep printing as if they
            // were results. That is the shape of a run that reads like six tidy findings and is
            // really one fault repeated, so it stops here instead.
            if (e1 is EdsError.DeviceBusy)
            {
                Log("  *** DeviceBusy — attempting recovery (AfCancel + drain)");
                await camera.CancelAutoFocusAsync();
                await camera.DrainEventsAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(2000), time);
                if (++busyRows >= 2)
                {
                    Log("*** Two busy releases: the body is wedged and every later row would be void.");
                    Log("*** Aborting. Nothing above the first busy row is affected.");
                    break;
                }
            }
            else busyRows = 0;
        }

        // The verdict. Controls first, because whether they separated decides if anything else counts.
        Log("\n=== sharpness (higher is sharper; only comparable within this run) ===");
        foreach (var group in scores.GroupBy(s => s.Tag).OrderBy(g => g.Key is "blur" ? 0 : g.Key is "doaf" ? 1 : 2))
            Log($"  {group.Key,-6} {string.Join("  ", group.Select(s => s.Score.ToString("F4")))}");

        double? Average(string tag) =>
            scores.Where(s => s.Tag == tag).Select(s => s.Score).DefaultIfEmpty(0).Average() is var a && a > 0 ? a : null;

        var (soft, sharp) = (Average("blur"), Average("doaf"));
        Log("");
        if (soft is not { } softAvg || sharp is not { } sharpAvg)
        {
            Log("*** Controls missing, so nothing here is evidence. Both blur and doaf must deliver.");
            return 1;
        }

        // A measure that cannot see focus scores four defocused frames alike, which looks exactly like
        // the null result this mode hunts for. The separation between the controls is what rules that
        // out, and 1.3x is well beyond the few percent that scene drift moves the number by.
        var separation = sharpAvg / softAvg;
        Log($"Controls: blur {softAvg:F4} vs doaf {sharpAvg:F4} = {separation:F2}x separation");
        if (separation < 1.3)
        {
            Log("*** The controls did not separate, so this measurement is blind to focus here and the");
            Log("*** p2 rows are VOID. Do not read a null result out of them. Likely causes: too little");
            Log("*** defocus to recover, AF that never achieved focus, or a scene without fine detail.");
            return 1;
        }

        Log("=> The measurement can see focus. The p2 rows are therefore readable:");
        var midpoint = (softAvg + sharpAvg) / 2;
        foreach (var tag in new[] { "p2is0", "p2is1" })
        {
            if (Average(tag) is not { } avg) { Log($"  {tag}: no frames"); continue; }
            var focused = avg > midpoint;
            Log($"  {tag}: {avg:F4} sits with {(focused ? "DOAF — this release autofocused" : "BLUR — this release did NOT autofocus")}");
        }
        return 0;
    }

    if (mode is "press")
    {
        // What are 0x9128's two parameters? libgphoto2 documents them as
        //   p1: 1 = half press, 2 = full press, 3 = half+full in one go
        //   p2: 0 = AF, 1 = MF
        // but that is someone else's source read, not a measurement, and this repo has been wrong
        // before by trusting a claim it did not test. We send only p1 today, so if p2=1 really does
        // release without autofocus it is exactly what a telescope needs and we are not using it.
        const ushort RemoteReleaseOn = 0x9128, RemoteReleaseOff = 0x9129;

        // The matrix is void unless autofocus is actually possible: with the lens at MF or absent,
        // p2=0 and p2=1 would both do nothing about focus and the rows would look identical for a
        // reason that has nothing to do with the parameter.
        var (_, focus) = await camera.GetFocusStateAsync();
        Log($"Focus: {focus}");
        if (!focus.AutoFocusAvailable)
        {
            Log("*** Autofocus is unavailable, so the AF/MF parameter cannot show a difference.");
            Log("*** Mount a lens and set its switch to AF. Refusing to run a matrix that cannot answer.");
            return 1;
        }
        if (!camera.SupportedOperations.Contains(RemoteReleaseOn))
        {
            Log("*** This body has no 0x9128 (it is a DIGIC III single-shot-release body). Nothing to test.");
            return 1;
        }

        Log($"Av={parse.GetValue(avOpt)}: {await camera.SetApertureAsync(parse.GetValue(avOpt))}");
        Log($"Tv={parse.GetValue(tvOpt)}: {await camera.SetShutterSpeedAsync(parse.GetValue(tvOpt))}");
        Log($"ISO={parse.GetValue(isoOpt)}: {await camera.SetISOAsync(parse.GetValue(isoOpt))}");

        // Autofocus with nothing to do completes instantly and hides the very difference being
        // measured, so the lens is driven off focus before each AF row. DriveLens only works in
        // live view, hence the start/stop around it.
        async Task Defocus()
        {
            await camera!.StartLiveViewAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
            await camera.SetEvfAfSystemAsync(CanonEvfAfSystem.Live);

            // Reported, not assumed. A defocus that quietly failed would leave autofocus with
            // nothing to do, and then the AF and MF rows would agree for a reason that has nothing
            // to do with p2 — which is exactly how the first run of this matrix proved nothing.
            var results = new List<EdsError>();
            for (int i = 0; i < 6; i++)
            {
                results.Add(await camera.DriveLensAsync(EdsDriveLensStep.NearLarge));
                await Task.Delay(TimeSpan.FromMilliseconds(250), time);
            }
            var ok = results.Count(r => r is EdsError.OK);
            Log($"  defocus: DriveLens NearLarge x6 -> {ok}/6 OK"
                + (ok == 0 ? "   *** the lens did not move; the AF row below is void" : ""));

            await camera.StopLiveViewAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
        }

        async Task<(bool Delivered, long Bytes, double PressMs, double TotalMs)> Press(string id, uint p1, uint p2)
        {
            objects.Clear();
            await camera!.DrainEventsAsync();

            // The event stream is the instrument that settled mirror lockup, and it is the right one
            // here too: if p2 selects autofocus, an AF row emits focus records that an MF row does
            // not, whatever the timings say.
            var seen = new ConcurrentQueue<string>();
            void OnProp(object? _, CanonPropertyChangedEventArgs e)
            { seen.Enqueue($"prop {e.PtpCode:X4}=0x{e.Value:X}"); }
            void OnState(object? _, CanonStateChangedEventArgs e)
            { seen.Enqueue($"{e.EventType}=0x{e.Param:X}"); }
            camera.PropertyChanged += OnProp;
            camera.StateChanged += OnState;

            var sw = ClockWatch.StartNew(time);
            var onErr = await camera.SendRawCommandAsync(RemoteReleaseOn, p1, p2);
            var pressMs = sw.Elapsed.TotalMilliseconds;

            await Task.Delay(TimeSpan.FromMilliseconds(1500), time);

            // Mirror the press: full then half, so a half-press left over cannot hold the body.
            if (p1 is 2 or 3) await camera.SendRawCommandAsync(RemoteReleaseOff, 2);
            if (p1 is 1 or 3) await camera.SendRawCommandAsync(RemoteReleaseOff, 1);

            var (delivered, bytes) = await CollectAsync(id, TimeSpan.FromSeconds(12));
            Log($"  0x9128({p1},{p2}) = {onErr,-12} press {pressMs,7:F0} ms   "
                + $"{(delivered ? $"IMAGE {bytes:N0} bytes" : "no image")}   total {sw.Elapsed.TotalSeconds:F1}s");
            return (delivered, bytes, pressMs, sw.Elapsed.TotalMilliseconds);
        }

        Log("\n--- control: the ordinary path must deliver, or nothing below means anything ---");
        objects.Clear();
        await camera.DrainEventsAsync();
        Log($"TakePicture = {await camera.TakePictureAsync()}");
        var (c1, c1Bytes) = await CollectAsync("CTRL-1", TimeSpan.FromSeconds(15));
        Log($"  control 1: {(c1 ? $"IMAGE {c1Bytes:N0} bytes" : "*** NO IMAGE — matrix is void")}");
        if (!c1) { Log("Aborting: the body is not delivering at all."); return 1; }

        Log("\n--- phase 1: what p1 does ---");
        Log("    p1: 1=half 2=full 3=half+full     p2: 0=AF 1=MF   (per libgphoto2 — under test)");
        foreach (var (p1, p2) in new (uint, uint)[] { (1, 0), (1, 1), (2, 0), (2, 1), (3, 0), (3, 1) })
        {
            // Only the AF rows need the lens moved off focus; doing it for the MF rows too keeps the
            // starting state identical, so a timing difference cannot be blamed on the setup.
            await Defocus();
            await Press($"P{p1}{p2}", p1, p2);
        }

        // Phase 2 exists because phase 1 cannot answer p2. Both AF and MF rows delivered a frame in
        // ~290 ms, which is what you get whenever autofocus has nothing to do — and timing was
        // always the weaker instrument anyway.
        //
        // The discriminating question is what happens when autofocus CANNOT succeed. In One-Shot the
        // body is focus-priority: no lock, no shutter. So with the lens capped, a press that really
        // uses AF should deliver nothing, while a press that skips AF should still expose (a black
        // frame is still a frame — this is judged on delivery, not on content). AI Servo is
        // release-priority and should expose either way, which is the control that proves the cap
        // itself is not what stopped the shutter.
        if (parse.GetValue(cappedOpt))
        {
            Log("\n--- phase 2: p2 where autofocus CANNOT lock (lens capped) ---");
            Log("    expectation if p2 selects AF:  OneShot+AF fails, everything else delivers");

            foreach (var af in new[] { EdsAFMode.OneShot, EdsAFMode.AIServo })
            {
                var setErr = await camera.SetPropertyAsync(EdsPropertyId.AFMode, (uint)af);
                await Task.Delay(TimeSpan.FromMilliseconds(700), time);
                var (_, nowRaw) = await camera.GetPropertyAsync(EdsPropertyId.AFMode);
                var now = (EdsAFMode)nowRaw;
                Log($"\n  AFMode -> {af} ({setErr}), reads {now}"
                    + (now == af ? "" : "   *** DID NOT TAKE, these two rows are void"));

                foreach (uint p2 in new uint[] { 0, 1 })
                    await Press($"CAP-{af}-{p2}", 3, p2);
            }
            await camera.SetPropertyAsync(EdsPropertyId.AFMode, (uint)EdsAFMode.OneShot);
        }
        else
        {
            Log("\n(phase 2 skipped — pass --capped, with the lens cap ON, to discriminate p2)");
        }

        Log("\n--- control: same again at the end ---");
        objects.Clear();
        await camera.DrainEventsAsync();
        Log($"TakePicture = {await camera.TakePictureAsync()}");
        var (c2, c2Bytes) = await CollectAsync("CTRL-2", TimeSpan.FromSeconds(15));
        Log($"  control 2: {(c2 ? $"IMAGE {c2Bytes:N0} bytes" : "*** NO IMAGE — the body stopped mid-run")}");
        if (!c2) failures++;
        return failures;
    }

    if (mode is "evfout")
    {
        // Issue #21: Evf_OutputDevice (0xD1B0) is a bit mask whose value at rest differs by body, and
        // what the SDK writes to it at live-view start and stop decides two things nobody can read off
        // a response code: whether the body's own controls still work during live view (an R6 on PC
        // alone ignored its wired remote, dial and buttons), and whether a stop really leaves the body
        // as it was found (a 6D was left with live view on its own screen).
        //
        // Every reading here bypasses the cache (refresh: true). The cache mirrors our own writes, so
        // a cached read after a write is this harness agreeing with itself.
        async Task<uint?> ReadOutput()
        {
            await camera!.DrainEventsAsync();
            var (e, bytes) = await camera.GetRawPropertyBytesAsync(0xD1B0, refresh: true);
            return e is EdsError.OK && bytes.Length >= 4 ? BitConverter.ToUInt32(bytes, 0) : null;
        }
        static string Show(uint? v) => v is { } x ? $"0x{x:X} ({(EdsEvfOutputDevice)(x & 0x7FFF_FFFF)})" : "unreadable";

        // Real frames only: a JPEG start-of-image and a plausible size. Counting OK answers would
        // count the zero-length frames an idle body hands out forever.
        async Task<(int Frames, int Bytes)> CountFrames(TimeSpan window)
        {
            var (frames, last) = (0, 0);
            var sw = ClockWatch.StartNew(time);
            while (sw.Elapsed < window)
            {
                var (e, jpeg) = await camera!.GetLiveViewFrameAsync();
                if (e is EdsError.OK && jpeg.Length > 1000 && jpeg[0] == 0xFF && jpeg[1] == 0xD8)
                {
                    frames++;
                    last = jpeg.Length;
                }
                else await Task.Delay(TimeSpan.FromMilliseconds(30), time);
            }
            return (frames, last);
        }

        // The operator's part, and the only one that spends shutter actuations: does a press on the
        // BODY (its shutter button, or a wired remote) still expose? Three beeps, then press and hold
        // for two seconds. Judged on an object arriving, which is the only evidence there is.
        var pressTest = parse.GetValue(shootOpt);
        async Task<string> BodyPress(string id)
        {
            if (!pressTest) return "not tested (pass --shoot)";
            // Self-paced when someone is at the keyboard: a run started remotely gave the operator
            // no way to know a prompt was up, and its control was void for that reason alone.
            if (!Console.IsInputRedirected)
            {
                Console.Write($"    [{id}] hand on the camera? Press Enter here, then wait for the beeps... ");
                Console.ReadLine();
            }
            objects.Clear();
            Log("    >>> after the third beep, press the shutter button ON THE BODY and hold it 2 s <<<");
            for (int i = 0; i < 3; i++)
            {
                if (OperatingSystem.IsWindows()) Console.Beep(1200, 120);
                await Task.Delay(TimeSpan.FromMilliseconds(880), time);
            }
            Log("    >>> PRESS NOW <<<");
            // Frames keep being read while waiting: the issue's remote failed with frames flowing, and
            // a press against a stalled stream would be a different experiment.
            var sw = ClockWatch.StartNew(time);
            while (sw.Elapsed < TimeSpan.FromSeconds(10) && objects.IsEmpty)
                await CountFrames(TimeSpan.FromMilliseconds(300));
            var (delivered, size) = await CollectAsync(id, TimeSpan.FromSeconds(1));
            return delivered ? $"EXPOSED ({size:N0} bytes)" : "NOTHING in 10 s";
        }

        var allowedOutputs = await camera.GetRawAllowedValuesAsync(0xD1B0);
        Log("Evf_OutputDevice allowed: " + (allowedOutputs is null
            ? "none announced"
            : string.Join(", ", allowedOutputs.Select(v => $"0x{v:X}"))));

        var atRest = await ReadOutput();
        Log($"Evf_OutputDevice at rest: {Show(atRest)}");
        if (atRest is null)
        {
            Log("Cannot read the property, so nothing below could be judged. Stopping.");
            return 1;
        }
        if ((atRest.Value & 0x0A) != 0)
            Log("  NOTE: the body is ALREADY sending to the host, so this is not its value at rest. "
                + "Power-cycle it and run again for the restore rows to mean anything.");

        if (pressTest)
        {
            // The control. If a press with live view off does not expose, the operator, the lens or
            // the card is the reason, and every "NOTHING" below would say nothing about live view.
            Log("\n--- control: body press with live view off ---");
            var control = await BodyPress("evfout-control");
            Log($"  control: {control}");
            if (!control.StartsWith("EXPOSED"))
            {
                Log("  The control did not expose. The press rows below are VOID.");
                failures++;
            }
        }

        (string Name, Func<Task<EdsError>> Start)[] rows =
        [
            ("default (current | PC)", () => camera.StartLiveViewAsync()),
            ("PC alone", () => camera.StartLiveViewAsync(EdsEvfOutputDevice.PC)),
            ("TFT | PC", () => camera.StartLiveViewAsync(EdsEvfOutputDevice.TFT | EdsEvfOutputDevice.PC)),
        ];

        var summary = new List<string>();
        foreach (var (name, start) in rows)
        {
            Log($"\n--- start: {name} ---");
            Log($"  StartLiveView = {await start()}");
            await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
            var during = await ReadOutput();
            var (frames, bytes) = await CountFrames(TimeSpan.FromSeconds(3));
            Log($"  during: {Show(during)}   {frames} real frames in 3 s (last {bytes:N0} bytes)");
            if (frames is 0)
            {
                Log("  NO FRAMES. Live view did not start, so this row says nothing about the body's controls.");
                failures++;
            }

            var press = await BodyPress($"evfout-{name.Replace(' ', '_').Replace('|', '+')}");
            Log($"  body press: {press}");

            Log($"  StopLiveView = {await camera.StopLiveViewAsync()}");
            await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
            var after = await ReadOutput();
            var restored = after == atRest;
            Log($"  after stop: {Show(after)}   {(restored ? "back to its value at rest" : "NOT RESTORED")}");
            if (!restored) failures++;

            summary.Add($"{name,-24} during {Show(during),-16} frames {frames,3}  press: {press,-28} after stop {Show(after)}"
                + (restored ? "" : "  <-- NOT RESTORED"));
        }

        // An exposure during live view, then a stop. Found by accident on a 6D: after a body press at
        // TFT | PC the stop left the output at 3. The stop's own write is not visible from outside, so
        // this releases over PTP (no operator needed), stops, and then writes the value at rest
        // itself every half second, logging each answer, until the body holds it. How long that takes
        // and what the refusals say is the finding.
        if (parse.GetValue(ptpReleaseOpt))
        {
            foreach (var output in new[] { EdsEvfOutputDevice.PC, EdsEvfOutputDevice.TFT | EdsEvfOutputDevice.PC })
            {
                Log($"\n--- PTP release during live view at {output}, then stop ---");
                Log($"  StartLiveView = {await camera.StartLiveViewAsync(output)}");
                await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
                var (frames, _) = await CountFrames(TimeSpan.FromSeconds(1));
                Log($"  during: {Show(await ReadOutput())}   {frames} real frames in 1 s");

                objects.Clear();
                var release = ClockWatch.StartNew(time);
                Log($"  TakePicture = {await camera.TakePictureAsync()} after {release.ElapsedMilliseconds} ms");
                var (delivered, size) = await CollectAsync($"evfout-ptp-{(uint)output}", TimeSpan.FromSeconds(10));
                Log($"  {(delivered ? $"EXPOSED ({size:N0} bytes)" : "NOTHING: this row is void")}");
                if (!delivered) failures++;

                var sinceStop = ClockWatch.StartNew(time);
                Log($"  StopLiveView = {await camera.StopLiveViewAsync()} after {sinceStop.ElapsedMilliseconds} ms");
                var held = false;
                for (int i = 0; i < 30 && !held; i++)
                {
                    var now = await ReadOutput();
                    held = now == atRest;
                    Log($"    +{sinceStop.Elapsed.TotalSeconds,4:F1}s reads {Show(now)}"
                        + (held ? "   holds its value at rest" : ""));
                    if (held) break;
                    Log($"    +{sinceStop.Elapsed.TotalSeconds,4:F1}s write {Show(atRest)}: "
                        + $"{await camera.SetRawPropertyAsync(0xD1B0, atRest.Value & 0x7FFF_FFFF)}");
                    await Task.Delay(TimeSpan.FromMilliseconds(500), time);
                }
                summary.Add($"{$"PTP release at {output}",-24} stop restored "
                    + (held ? $"by +{sinceStop.Elapsed.TotalSeconds:F1}s" : "NEVER in 15 s"));
                if (!held) failures++;
            }
        }

        // Two starts and one stop: the second start reads the value the first one wrote, and must
        // not take that for the body's value at rest.
        Log("\n--- two starts, one stop ---");
        Log($"  StartLiveView = {await camera.StartLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
        Log($"  StartLiveView = {await camera.StartLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
        Log($"  StopLiveView = {await camera.StopLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
        var afterDouble = await ReadOutput();
        Log($"  after: {Show(afterDouble)}   {(afterDouble == atRest ? "back to its value at rest" : "NOT RESTORED")}");
        if (afterDouble != atRest) failures++;
        summary.Add($"{"two starts, one stop",-24} after stop {Show(afterDouble)}"
            + (afterDouble == atRest ? "" : "  <-- NOT RESTORED"));

        // A body an earlier session left on PC alone. The SDK cannot know its value at rest and
        // writes TFT; this row only records what that leaves, then puts the real value back.
        Log("\n--- found already on PC alone (an earlier session's leftover) ---");
        Log($"  raw write 0xD1B0 = 2: {await camera.SetRawPropertyAsync(0xD1B0, 2)}");
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
        Log($"  found: {Show(await ReadOutput())}");
        Log($"  StartLiveView = {await camera.StartLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
        Log($"  StopLiveView = {await camera.StopLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
        var afterLeftover = await ReadOutput();
        Log($"  after: {Show(afterLeftover)}   (TFT is the documented fallback; value at rest was {Show(atRest)})");
        summary.Add($"{"leftover PC alone",-24} after stop {Show(afterLeftover)}");
        if (afterLeftover != atRest)
        {
            Log($"  putting the value at rest back: {await camera.SetRawPropertyAsync(0xD1B0, atRest.Value & 0x7FFF_FFFF)}");
            await Task.Delay(TimeSpan.FromMilliseconds(1500), time);
            Log($"  now: {Show(await ReadOutput())}");
        }

        Console.WriteLine();
        Log($"======== {camera.Model}: Evf_OutputDevice at rest {Show(atRest)} ========");
        foreach (var line in summary) Log("  " + line);
        return failures;
    }

    if (mode is "lens")
    {
        // Can the body tell us where the lens's AF/MF switch is? It matters twice over: a caller on
        // a telescope wants to know autofocus is unavailable, and the 0x9128 AF/MF parameter can
        // only be tested in the one configuration where AF is actually possible.
        //
        // Run three times — no lens, lens at AF, lens at MF — and diff. Any code that moves between
        // AF and MF while the lens stays mounted is reporting the switch; anything that only moves
        // when the lens comes off is reporting the mount.
        (ushort Code, string Name)[] candidates =
        [
            (0xD108, "FocusMode"), (0xD1A8, "LensStatus"), (0xD1DD, "LensID"),
            (0xD128, "LensBarrelStatus"), (0xD17A, "ContinuousAFValid"), (0xD124, "RefocusState"),
            (0xD1BA, "Evf_AFMode"), (0xD1D3, "FocusInfoEx"),
        ];

        var (_, lens) = await camera.GetLensNameAsync();
        Log($"Lens name: \"{lens}\"   (tag this run: no lens / lens AF / lens MF)");

        // The name's own bytes, whole: a leading 0 (an R6 with a Sigma 35mm Art, and any bare mount)
        // shows here and nowhere else, since a string read stops at it (issue #28).
        var (nameErr, nameBytes) = await camera.GetRawPropertyBytesAsync(0xD1D8);
        Log(nameErr is EdsError.OK
            ? $"  0xD1D8 LensName           [{nameBytes.Length,3} bytes: {string.Join(' ', nameBytes.Select(b => b.ToString("X2")))}]"
            : $"  0xD1D8 LensName           = {nameErr}");
        Log("");

        foreach (var (code, name) in candidates)
        {
            var (e, v) = await camera.GetRawPropertyAsync(code);
            var (be, bytes) = await camera.GetRawPropertyBytesAsync(code);
            var allowed = await camera.GetRawAllowedValuesAsync(code);
            var hex = be is EdsError.OK && bytes.Length > 0
                ? string.Join(' ', bytes.Take(16).Select(b => b.ToString("X2")))
                : "-";
            Log($"  0x{code:X4} {name,-18} = {(e is EdsError.OK ? $"0x{v:X8} ({v})" : e.ToString()),-22} "
                + $"[{bytes.Length,3} bytes: {hex}]");
            if (allowed is { Length: > 0 })
                Log($"         allowed: {string.Join(',', allowed.Select(a => $"0x{a:X}"))}");
        }

        // FocusMode is the one our EdsAFMode already names, so spell out its reading.
        var (fe, fv) = await camera.GetPropertyAsync(EdsPropertyId.AFMode);
        Log($"\n  EdsPropertyId.AFMode = {(EdsAFMode)fv} ({fe})");
        var (fsErr, focus) = await camera.GetFocusStateAsync();
        Log($"  GetFocusStateAsync   = {focus}  ({fsErr})");
        Log($"  0x9128 RemoteReleaseOn advertised: {camera.SupportedOperations.Contains(0x9128)}");
        Log($"  0x9154 DoAf advertised:            {camera.SupportedOperations.Contains(0x9154)}");
        return 0;
    }

    if (mode is "zoompix")
    {
        // The rect record is the body's own claim about magnification. This checks the claim against
        // the pixels: a 5x crop must LOOK like a crop. Needed because the record numbering is our own
        // reading of one model's bytes — if type 18 were something else, the rect could track
        // perfectly while the image never changed.
        //
        // Stopped down first, because the earlier runs were so overexposed that a crop and a full
        // frame were both white rectangles and the visual test could not have failed.
        // The mode dial is physical on a 6D, so the body cannot be put into Av over PTP to meter for
        // itself — the exposure has to be dialled in from here. Overridable, because the right
        // values depend on the room.
        var av = parse.GetValue(avOpt);
        var shutter = parse.GetValue(tvOpt);
        var iso = parse.GetValue(isoOpt);
        Log($"Av = {av}: {await camera.SetApertureAsync(av)}");
        Log($"Tv = {shutter}: {await camera.SetShutterSpeedAsync(shutter)}");
        Log($"ISO = {iso}: {await camera.SetISOAsync(iso)}");

        Log($"StartLiveView = {await camera.StartLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(2000), time);
        Log($"SetEvfAfSystem(Live) = {await camera.SetEvfAfSystemAsync(CanonEvfAfSystem.Live)}");
        await Task.Delay(TimeSpan.FromMilliseconds(900), time);

        async Task Shot(string tag)
        {
            for (int i = 0; i < 30; i++)
            {
                var (e, jpeg) = await camera!.GetLiveViewFrameAsync();
                if (e is EdsError.OK && jpeg.Length > 1000 && jpeg[0] == 0xFF && jpeg[1] == 0xD8)
                {
                    await File.WriteAllBytesAsync(Path.Combine(outDir, $"{tag}.jpg"), jpeg);
                    Log($"  {tag,-16} {jpeg.Length,7:N0} bytes   rect {await camera.GetEvfZoomRectAsync()}");
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), time);
            }
            Log($"  {tag}: NO FRAME");
        }

        // Centre the crop first, so 1x / 5x / 10x differ only in magnification.
        await camera.SetEvfZoomAsync(CanonEvfZoom.X5);
        await camera.SetEvfZoomPositionAsync(2184, 1456);
        await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
        await camera.SetEvfZoomAsync(CanonEvfZoom.Fit);
        await Task.Delay(TimeSpan.FromMilliseconds(1200), time);

        Log("\n--- magnification, same centre ---");
        await Shot("mag_1x");
        Log($"  zoom X5  = {await camera.SetEvfZoomAsync(CanonEvfZoom.X5)}");
        await Shot("mag_5x");
        Log($"  zoom X10 = {await camera.SetEvfZoomAsync(CanonEvfZoom.X10)}");
        await Shot("mag_10x");

        // Panning at 5x across the frame. Four corners plus centre: if these are really different
        // regions of the sensor, the five images show five different parts of the scene.
        Log("\n--- panning at 5x ---");
        await camera.SetEvfZoomAsync(CanonEvfZoom.X5);
        await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
        // Corners in SENSOR coordinates. An earlier pass used 9999 as "far enough" and the axis
        // simply kept its previous value: a coordinate beyond the sensor is rejected outright, not
        // clamped, so the frames all looked like the pan had failed. 4368 (inside 5472) does clamp.
        foreach (var (tag, x, y) in new (string, uint, uint)[]
                 {
                     ("pan_topleft", 0, 0), ("pan_topright", 5471, 0), ("pan_centre", 2184, 1456),
                     ("pan_bottomleft", 0, 3647), ("pan_bottomright", 5471, 3647),
                 })
        {
            await camera.SetEvfZoomPositionAsync(x, y);
            await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
            await Shot(tag);
        }

        await camera.SetEvfZoomAsync(CanonEvfZoom.Fit);
        Log($"\nStopLiveView = {await camera.StopLiveViewAsync()}");
        Log($"Images in {outDir}");
        return 0;
    }

    if (mode is "pan")
    {
        // SetEvfZoomPositionAsync with its default verify, timed, then judged on record 13 (the
        // magnifier) in a frame read after it returned. At 1x the settle used to wait on record 18,
        // which does not move there, so every 1x pan ran the 3 s timeout out (issue #21). P1-P4 pass
        // under 700 ms, the most any pan took over WPD on a 6D or an R6 (raw ioctl and COM). It is
        // WPD's bound. Over PTP/IP a pan returns after a few frame fetches, and a fetch grows with the
        // JPEG: on a 6D a lit scene (177 KB frames) took up to 787 ms where the same scene with the lens
        // cap on (113 KB) stayed under 692 ms, and 999 ms was seen (issue #29). Record 13 was exact in
        // 180 of 180 of those pans, so over Wi-Fi a "slow" here is the scene, not a fault. In P1-P4
        // each target differs from the position before it, so a frame from before the move cannot
        // pass for the landing; P5 is the case where it can (issue #30). C1 and C5 check that the
        // centring after each verified zoom landed, which is what the advice for the R6's drop after
        // a zoom-out rests on (issue #30, `zoompan`).
        const long MaxMs = 700;
        int rounds = parse.GetValue(roundsOpt);
        Log($"StartLiveView = {await camera.StartLiveViewAsync()}");
        var (afErr, afSystem) = await camera.GetEvfAfSystemAsync();
        Log($"Evf_AFMode = {afSystem} ({afErr}). With a lens attached, the 5x rows need Live or Quick.");

        // About half the polls answer ObjectNotReady with no image, so a read waits for a real frame.
        async Task<CanonEvfFrameInfo?> Info()
        {
            for (var t = ClockWatch.StartNew(time); t.ElapsedMilliseconds < 3000;)
            {
                var (e, jpeg, info) = await camera!.GetLiveViewFrameAndInfoAsync();
                if (e is EdsError.OK && !jpeg.IsEmpty) return info;
                await Task.Delay(TimeSpan.FromMilliseconds(30), time);
            }
            return null;
        }

        // Frames keep coming from before a move for a while, so each pan starts from a settled body.
        async Task Settle()
        {
            for (var t = ClockWatch.StartNew(time); t.ElapsedMilliseconds < 1500;) await Info();
        }

        if (await Info() is not { Magnifier: { } m0, Sensor: { } sensor })
        {
            Log("No frame with records 13 and 14: nothing below this line means anything.");
            Log($"StopLiveView = {await camera.StopLiveViewAsync()}");
            return 1;
        }
        var (cx, cy) = ((sensor.Width - m0.Width) / 2, (sensor.Height - m0.Height) / 2);
        Log($"sensor {sensor.Width}x{sensor.Height}, magnifier {m0.Width}x{m0.Height}, centre ({cx},{cy})");

        var rows = new List<(string Check, string Expect, long Ms, bool Ok)>();

        async Task ZoomCentred(uint z)
        {
            // Verified, so the pan below goes out after the body shows the new magnification: an R6
            // drops a pan sent 13-17 ms after zooming out to 1x (issue #30, `zoompan`). Judged on
            // record 13 in a frame read after the settle; the time is the verified zoom's own.
            var sw = ClockWatch.StartNew(time);
            var ze = await camera!.SetEvfZoomAsync(z);
            var zms = sw.ElapsedMilliseconds;
            await camera.SetEvfZoomPositionAsync(cx, cy, verify: false);
            await Settle();
            var at = (await Info())?.Magnifier;
            var ok = ze is EdsError.OK && at is { } c && c.X == cx && c.Y == cy;
            rows.Add(($"C{z} zoom {z}, then centre", $"record 13 at ({cx},{cy}) 1.5 s after the pan; zoom time, no bound", zms, ok));
            Log($"  zoom {z} = {ze}, {zms} ms; centre ({cx},{cy}): record 13 {(at is { } g ? $"({g.X},{g.Y})" : "no frame")}"
                + $"  {(ok ? "ok" : "FAIL")}");
        }
        async Task Pan(string check, string expect, uint x, uint y, Func<CanonEvfRect, bool> landedRight)
        {
            var sw = ClockWatch.StartNew(time);
            var (e, returned) = await camera!.SetEvfZoomPositionAsync(x, y);
            var ms = sw.ElapsedMilliseconds;
            var now = (await Info())?.Magnifier;
            var ok = e is EdsError.OK && ms < MaxMs && now is { } r && landedRight(r);
            rows.Add((check, expect, ms, ok));
            // What the call returned is logged as well: the zoom rect of the frame it settled on, which
            // at 5x is the magnifier's position and at 1x the whole sensor.
            Log($"  {check}: ({x},{y}) = {e}, {ms} ms, returned {(returned is { } q ? $"({q.X},{q.Y})" : "no frame")}, "
                + $"record 13 {(now is { } g ? $"({g.X},{g.Y})" : "no frame")}  {(ok ? "ok" : "FAIL")}");
        }

        for (int round = 1; round <= rounds; round++)
        {
            Log($"--- round {round}");
            await ZoomCentred(1);
            await Pan("P1 1x, to (1000,1000)",
                "record 13 at (1000,1000), under 0.7 s (3 s, the settle timeout, before #21)",
                1000, 1000, r => r.X == 1000 && r.Y == 1000);
            await ZoomCentred(5);
            await Pan("P2 5x, to (3000,2000)", "record 13 at (3000,2000), under 0.7 s",
                3000, 2000, r => r.X == 3000 && r.Y == 2000);
            await Pan("P3 5x, back to the centre", $"record 13 at ({cx},{cy}), under 0.7 s",
                cx, cy, r => r.X == cx && r.Y == cy);
            // The body clamps (0,0) to the corner of its AF area, so the landing is near the corner,
            // not on it: within 600 px of it covers every body measured, and leaves the centre out.
            await Pan("P4 5x, to (0,0), clamped",
                "record 13 near (0,0): (271,364) on a 6D with a lens, (196,212) on an R6, (0,0) bare; under 0.7 s",
                0, 0, r => r.X <= 600 && r.Y <= 600);

            // P5 is the stale start of issue #30: an unverified pan, then 0.3 s later a verified one.
            // Over PTP/IP an R6 hands out the first pan's landing after the second command went out,
            // and judged on arrival it passed for the second one's. The target is new to each round
            // and no other pan visits it, so no frame from before the move can show it: a call that
            // returns it saw the landing, and one that runs out its timeout on an old frame fails.
            // Judged on what the call returned (record 18 at 5x is the magnifier's position); record
            // 13 is read afterwards too, to say where the body went.
            var step = 100u * (uint)((round - 1) % 10);
            var (tx, ty) = (1500u + step, 800u + step);
            await camera.SetEvfZoomPositionAsync(3000, 2000, verify: false);
            for (var t = ClockWatch.StartNew(time); t.ElapsedMilliseconds < 300;) await Info();
            var quick = ClockWatch.StartNew(time);
            var (qe, landed) = await camera.SetEvfZoomPositionAsync(tx, ty);
            var qms = quick.ElapsedMilliseconds;
            var after = (await Info())?.Magnifier;
            var qok = qe is EdsError.OK && landed is { } l && l.X == tx && l.Y == ty;
            rows.Add(("P5 5x, new target 0.3 s after a raw pan", "returns the target, not (3000,2000); no time bound", qms, qok));
            Log($"  P5 5x, ({tx},{ty}) 0.3 s after a raw pan to (3000,2000): = {qe}, {qms} ms, "
                + $"returned {(landed is { } lr ? $"({lr.X},{lr.Y})" : "no frame")}, "
                + $"record 13 after {(after is { } a ? $"({a.X},{a.Y})" : "no frame")}  {(qok ? "ok" : "FAIL")}");
            await Settle();
        }

        await ZoomCentred(1);
        Log($"StopLiveView = {await camera.StopLiveViewAsync()}");

        Console.WriteLine();
        Log("================ PAN SUMMARY ================");
        foreach (var check in rows.GroupBy(r => r.Check))
        {
            var passed = check.Count(r => r.Ok);
            Log($"{check.Key,-26} {check.Min(r => r.Ms)}-{check.Max(r => r.Ms)} ms, {passed}/{check.Count()} ok."
                + $" Expected: {check.First().Expect}");
            failures += check.Count() - passed;
        }
        Log($"pan: {failures} check(s) failed, exit code {failures}");
        return failures;
    }

    if (mode is "rec10")
    {
        // Issue #30: does record 10 say when a frame was made, so that a pan's settle can ignore every
        // frame made before the 0x9159 was sent? Every poll is logged with its host time, record 10's
        // two words, record 13 (the magnifier) and a hash of the JPEG; every 0x9159 with the host time
        // it was sent and answered. The pans go out raw (verify: false), so nothing between two polls
        // but the command itself. The fixtures read record 10 as [Unix seconds][a word under 1000];
        // whether that word is milliseconds or a frame counter is the first thing the summary answers.
        int rounds = parse.GetValue(roundsOpt);
        // The CSV is read by tools, not people: a French locale wrote "1275,7" and split every time in two.
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        var rows = new List<(double T0, double T1, string Phase, string Kind, string Detail,
            uint? S, uint? W1, (uint X, uint Y)? Mag, uint? Zoom, int Len, uint Hash)>();
        var pans = new List<(string Name, double Sent, double Answered, uint X, uint Y, EdsError Err)>();

        static uint U32(ReadOnlySpan<byte> s, int at) => BitConverter.ToUInt32(s[at..(at + 4)]);
        static uint Fnv(ReadOnlySpan<byte> s)
        {
            uint h = 2166136261;
            foreach (var b in s) h = (h ^ b) * 16777619;
            return h;
        }
        double Now() => clock.Elapsed.TotalMilliseconds;

        (uint Width, uint Height)? sensor = null;
        (uint W, uint H)? magSize = null;

        async Task Poll(string phase, int ms)
        {
            var until = Now() + ms;
            while (Now() < until)
            {
                var t0 = Now();
                var (e, records) = await camera!.GetLiveViewRecordsAsync();
                var t1 = Now();
                if (e is not EdsError.OK || records.Count is 0)
                {
                    rows.Add((t0, t1, phase, "empty", e.ToString(), null, null, null, null, 0, 0));
                    await Task.Delay(TimeSpan.FromMilliseconds(15), time);
                    continue;
                }
                uint? s = null, w1 = null, zoom = null;
                (uint, uint)? mag = null;
                int len = 0; uint hash = 0;
                foreach (var r in records)
                {
                    var p = r.Payload.Span;
                    if (r.IsImage) { len = p.Length; hash = Fnv(p); }
                    else if (r.Type == 10 && p.Length >= 8) (s, w1) = (U32(p, 0), U32(p, 4));
                    else if (r.Type == 13 && p.Length >= 16) { mag = (U32(p, 0), U32(p, 4)); magSize = (U32(p, 8), U32(p, 12)); }
                    else if (r.Type == 14 && p.Length >= 8) sensor = (U32(p, 0), U32(p, 4));
                    else if (r.Type == 4 && p.Length >= 4) zoom = U32(p, 0);
                }
                rows.Add((t0, t1, phase, len > 0 ? "frame" : "noimage", "", s, w1, mag, zoom, len, hash));
                if (len is 0) await Task.Delay(TimeSpan.FromMilliseconds(15), time);
            }
        }

        async Task Pan(string name, uint x, uint y, int watchMs)
        {
            var sent = Now();
            var (e, _) = await camera!.SetEvfZoomPositionAsync(x, y, verify: false);
            var answered = Now();
            pans.Add((name, sent, answered, x, y, e));
            rows.Add((sent, answered, name, "0x9159", $"({x},{y}) = {e}", null, null, null, null, 0, 0));
            Log($"  {name}: 0x9159({x},{y}) = {e}, sent at {sent:F0} ms, answered in {answered - sent:F0} ms");
            await Poll(name, watchMs);
        }

        Log($"StartLiveView = {await camera.StartLiveViewAsync()}");
        var (afErr, afSystem) = await camera.GetEvfAfSystemAsync();
        Log($"Evf_AFMode = {afSystem} ({afErr}). With a lens attached, the 5x pans need Live or Quick.");
        await Poll("warmup", 1500);
        await Poll("rest-1x", 6000);
        if (sensor is not { } sz || magSize is not { } ms0 || rows.All(r => r.S is null))
        {
            Log("No frame with records 10, 13 and 14: nothing below this line means anything.");
            Log($"StopLiveView = {await camera.StopLiveViewAsync()}");
            return 1;
        }
        var (cx, cy) = ((sz.Width - ms0.W) / 2, (sz.Height - ms0.H) / 2);
        Log($"sensor {sz.Width}x{sz.Height}, magnifier {ms0.W}x{ms0.H}, centre ({cx},{cy})");

        for (int round = 1; round <= rounds; round++)
        {
            Log($"--- round {round}");
            Log($"  zoom 1 = {await camera.SetEvfZoomAsync(1, verify: false)}");
            await Pan($"r{round} 1x centre", cx, cy, 2500);
            await Pan($"r{round} 1x (1000,1000)", 1000, 1000, 2500);
            // The stale-target shape of #27: the next target is where the magnifier stood a moment ago.
            Log($"  zoom 5 = {await camera.SetEvfZoomAsync(5, verify: false)}");
            await Poll($"r{round} zoom5", 2500);
            await Pan($"r{round} 5x (1000,1000) again", 1000, 1000, 2500);
            await Pan($"r{round} 5x (3000,2000)", 3000, 2000, 2500);
            await Pan($"r{round} 5x centre", cx, cy, 2500);
            await Pan($"r{round} 5x (0,0) clamped", 0, 0, 2500);
            // Two pans 300 ms apart, the second back to where the first started: the body is still
            // sending frames from before the first when the second goes out.
            await Pan($"r{round} 5x quick (3000,2000)", 3000, 2000, 300);
            await Pan($"r{round} 5x quick back (0,0)", 0, 0, 2500);
        }
        Log($"  zoom 1 = {await camera.SetEvfZoomAsync(1, verify: false)}");
        await camera.SetEvfZoomPositionAsync(cx, cy, verify: false);
        Log($"StopLiveView = {await camera.StopLiveViewAsync()}");

        var csv = Path.Combine(outDir, "rec10-polls.csv");
        await File.WriteAllLinesAsync(csv,
            ["t0_ms,t1_ms,phase,kind,detail,rec10_w0,rec10_w1,rec13_x,rec13_y,rec4_zoom,jpeg_len,jpeg_fnv"
            , .. rows.Select(r => string.Join(',',
                $"{r.T0:F1}", $"{r.T1:F1}", $"\"{r.Phase}\"", r.Kind, $"\"{r.Detail}\"",
                r.S is { } s ? $"0x{s:X8}" : "", r.W1?.ToString() ?? "",
                r.Mag?.X.ToString() ?? "", r.Mag?.Y.ToString() ?? "", r.Zoom?.ToString() ?? "",
                r.Len.ToString(), r.Len > 0 ? $"{r.Hash:X8}" : ""))]);

        // ---- What record 10 is
        var frames = rows.Where(r => r.Kind is "frame" && r.S is not null).ToList();
        var polls = rows.Count(r => r.Kind is not "0x9159");
        Console.WriteLine();
        Log("================ RECORD 10 ================");
        Log($"{polls} polls, {frames.Count} with an image and record 10, {rows.Count(r => r.Kind is "empty")} empty, "
            + $"{rows.Count(r => r.Kind is "noimage")} with records but no image");
        var maxW1 = frames.Max(r => r.W1!.Value);
        Log($"word 1 ranges {frames.Min(r => r.W1!.Value)}-{maxW1} ({(maxW1 < 1000 ? "always under 1000" : "reaches 1000 or more: not milliseconds")})");
        // The body's own clock, which is local time: read as Unix seconds it lands hours off UTC (+10 h on
        // the 6D run of 2026-11-16, +1 h on the R6 runs in #30), so it is printed without a zone, beside
        // the host's local time.
        Log($"word 0 as Unix seconds, the body's local clock: {DateTimeOffset.FromUnixTimeSeconds(frames[0].S!.Value):yyyy-MM-dd HH:mm:ss} .. "
            + $"{DateTimeOffset.FromUnixTimeSeconds(frames[^1].S!.Value):yyyy-MM-dd HH:mm:ss}  (host local now {time.GetLocalNow():yyyy-MM-dd HH:mm:ss})");

        double Cam(uint s, uint w1) => (s - (double)frames[0].S!.Value) * 1000 + w1;   // ms, if word 1 is ms
        int sameStamp = 0, sameStampSameJpeg = 0, newStampSameJpeg = 0, backwards = 0, plusOne = 0;
        var deltas = new List<double>();
        for (int i = 1; i < frames.Count; i++)
        {
            var (a, b) = (frames[i - 1], frames[i]);
            var d = Cam(b.S!.Value, b.W1!.Value) - Cam(a.S!.Value, a.W1!.Value);
            if (b.S == a.S && b.W1 == a.W1) { sameStamp++; if (b.Hash == a.Hash) sameStampSameJpeg++; continue; }
            if (b.Hash == a.Hash) newStampSameJpeg++;
            if (d < 0) backwards++;
            if (b.S == a.S && b.W1 == a.W1 + 1) plusOne++;
            deltas.Add(d);
        }
        deltas.Sort();
        string Pct(double p) => deltas.Count is 0 ? "-" : $"{deltas[(int)Math.Min(deltas.Count - 1, p * deltas.Count)]:F0}";
        Log($"consecutive frames: {sameStamp} repeat record 10 ({sameStampSameJpeg} of them with the same JPEG), "
            + $"{newStampSameJpeg} new record 10 with the same JPEG, {backwards} go backwards, {plusOne} step word 1 by exactly 1");
        Log($"step between distinct stamps, as ms: min {Pct(0)}, median {Pct(0.5)}, p90 {Pct(0.9)}, max {Pct(1)}");
        var rest = frames.Where(r => r.Phase is "rest-1x").ToList();
        if (rest.Count > 1)
        {
            var camSpan = Cam(rest[^1].S!.Value, rest[^1].W1!.Value) - Cam(rest[0].S!.Value, rest[0].W1!.Value);
            Log($"rest-1x: {rest.Count} frames over {rest[^1].T1 - rest[0].T1:F0} ms of host time and {camSpan:F0} ms of record 10 time");
        }

        // Host-to-camera offset: a frame is received after it is made, so the smallest
        // (receipt - stamp) over the run puts every stamp on the host clock no later than its receipt.
        var offset = frames.Min(r => r.T1 - Cam(r.S!.Value, r.W1!.Value));
        double Made(uint? s, uint? w1) => Cam(s!.Value, w1!.Value) + offset;
        var lat = frames.Select(r => r.T1 - (Cam(r.S!.Value, r.W1!.Value) + offset)).OrderBy(v => v).ToList();
        Log($"receipt - made (host clock, made = stamp + min offset): median {lat[lat.Count / 2]:F0} ms, "
            + $"p90 {lat[(int)(lat.Count * 0.9)]:F0} ms, max {lat[^1]:F0} ms");

        // ---- Each pan: does "made before the send" pick out exactly the frames that still show the old position?
        Console.WriteLine();
        Log("================ PANS ================");
        // "New" is where the pan ended up (record 13 on the last frame watched), not "anything but the start":
        // a target that clamps to where the magnifier already stood (5x (0,0) after a clamped (0,0)) lands
        // on its own start, and the frames in between are the previous pan arriving late. Judged against the
        // start, every landed frame of such a pan read "old" and was counted as the body's latency.
        Log("new = record 13 where the pan ended up (its last frame); old = anywhere else. made-send in ms on the host clock.");
        int oldBefore = 0, oldAfter = 0, newBefore = 0, newAfter = 0;
        foreach (var p in pans)
        {
            var before = frames.LastOrDefault(r => r.T1 <= p.Sent && r.Mag is not null);
            var after = frames.Where(r => r.T0 >= p.Answered && r.Phase == p.Name && r.Mag is not null).ToList();
            if (before.Mag is not { } from || after.Count is 0) { Log($"{p.Name}: no frame either side"); continue; }
            var line = new System.Text.StringBuilder($"{p.Name}: from ({from.X},{from.Y}) to ({p.X},{p.Y}), {after.Count} frames:");
            if (after.All(r => r.Mag == from)) { Log($"{line} record 13 never moved, not counted"); continue; }
            var landing = after[^1].Mag!.Value;
            if (landing == from)
            {
                Log($"{line} ends where it started ({from.X},{from.Y}), so its landing cannot be told from no move; "
                    + "the other positions seen were an earlier pan arriving late. Not counted");
                continue;
            }
            bool moved = false;
            foreach (var r in after)
            {
                var m = Made(r.S, r.W1) - p.Sent;
                var isOld = r.Mag != landing;
                if (isOld && m < 0) oldBefore++;
                else if (isOld) oldAfter++;
                else if (m < 0) newBefore++;
                else newAfter++;
                if (!moved || isOld)
                    line.Append($" [{r.T1 - p.Sent:F0} ms recv, made {m:+0;-0}, {(isOld ? "old" : $"({r.Mag!.Value.X},{r.Mag!.Value.Y})")}]");
                if (!isOld && !moved) { moved = true; line.Append(" ->"); }
            }
            Log(line.ToString());
        }
        Console.WriteLine();
        Log($"frames after a send: old & made before {oldBefore}, old & made after {oldAfter}, "
            + $"new & made before {newBefore}, new & made after {newAfter}");
        Log("A frame made before its send that shows the new position means the offset is off (or record 10 is "
            + "not when a frame was made). Old frames made after the send are the body's own latency, which "
            + "a settle that ignores frames made before the send still has to wait out.");
        Log($"Polls: {csv}");
        return 0;
    }

    if (mode is "zoom")
    {
        // Why does 0x9158 answer OK and leave the feed at full frame? Judged on the zoom rect the
        // body itself reports in the live-view envelope (record type 18: x, y, w, h) — not on the
        // response code, which is already known to lie here, and not on eyeballing a JPEG.
        const uint ZoomRectRecord = 18;
        const ushort LvAfSystem = 0xD1BA;
        const ushort LvViewTypeSelect = 0xD1BC;

        static uint U32(ReadOnlySpan<byte> s, int at) => BitConverter.ToUInt32(s[at..(at + 4)]);

        async Task<(uint X, uint Y, uint W, uint H)?> Rect(int tries = 30)
        {
            for (int i = 0; i < tries; i++)
            {
                var (e, records) = await camera!.GetLiveViewRecordsAsync();
                if (e is EdsError.OK)
                    foreach (var r in records)
                        if (r.Type == ZoomRectRecord && r.Payload.Length >= 16)
                        {
                            var s = r.Payload.Span;
                            return (U32(s, 0), U32(s, 4), U32(s, 8), U32(s, 12));
                        }
                await Task.Delay(TimeSpan.FromMilliseconds(100), time);
            }
            return null;
        }

        string Show((uint X, uint Y, uint W, uint H)? r) =>
            r is { } v ? $"({v.X},{v.Y}) {v.W}x{v.H}" : "no frame";

        Log($"StartLiveView = {await camera.StartLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(2000), time);

        var baseline = await Rect();
        Log($"baseline rect: {Show(baseline)}");
        if (baseline is null) { Log("No frames — nothing below this line means anything."); return 1; }

        foreach (var code in new[] { LvAfSystem, LvViewTypeSelect })
        {
            var (e, v) = await camera.GetRawPropertyAsync(code);
            var allowed = await camera.GetRawAllowedValuesAsync(code);
            Log($"  0x{code:X4} = {(e is EdsError.OK ? $"0x{v:X}" : e.ToString())}"
                + $"   allowed: {(allowed is null ? "none announced" : string.Join(',', allowed.Select(a => $"0x{a:X}")))}");
        }

        // 1: does ANY zoom factor move the rect? gphoto2 passes the value straight through and
        // documents only 1 and 5; EDSDK's property uses 1/5/10. Neither is evidence for this body.
        Log("\n--- zoom factors, AF system as found ---");
        foreach (uint z in new uint[] { 1, 2, 3, 5, 10 })
        {
            var err2 = await camera.SetEvfZoomAsync(z);
            await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
            await camera.DrainEventsAsync();
            var r = await Rect();
            Log($"  zoom {z,-3} = {err2,-10} rect {Show(r)}"
                + $"{(r is { } v && baseline is { } b && (v.W != b.W || v.H != b.H) ? "   <<< MOVED" : "")}");
        }
        await camera.SetEvfZoomAsync(1);
        await Task.Delay(TimeSpan.FromMilliseconds(800), time);

        // 2: a 6D disables magnification in Face+Tracking AF. If that is the gate, changing the LV
        // AF system and re-trying is what shows it.
        Log("\n--- zoom 5 across LV AF systems (0xD1BA) ---");
        foreach (uint af in new uint[] { 0, 1, 2 })
        {
            var setAf = await camera.SetRawPropertyAsync(LvAfSystem, af);
            await Task.Delay(TimeSpan.FromMilliseconds(900), time);
            await camera.DrainEventsAsync();
            var (_, nowAf) = await camera.GetRawPropertyAsync(LvAfSystem);
            var err3 = await camera.SetEvfZoomAsync(5);
            await Task.Delay(TimeSpan.FromMilliseconds(1200), time);
            var r = await Rect();
            Log($"  LvAfSystem->{af} ({setAf}, reads 0x{nowAf:X})  zoom5={err3}  rect {Show(r)}"
                + $"{(r is { } v && baseline is { } b && (v.W != b.W || v.H != b.H) ? "   <<< MOVED" : "")}");
            await camera.SetEvfZoomAsync(1);
            await Task.Delay(TimeSpan.FromMilliseconds(600), time);
        }

        // 3: with the gate open, which factors are real? The first sweep ran in the blocking AF mode
        // and so proved nothing about the factors themselves.
        Log("\n--- zoom factors, LvAfSystem=1 (gate open) ---");
        await camera.SetRawPropertyAsync(LvAfSystem, 1);
        await Task.Delay(TimeSpan.FromMilliseconds(900), time);
        foreach (uint z in new uint[] { 1, 2, 3, 4, 5, 6, 8, 10, 15 })
        {
            var err4 = await camera.SetEvfZoomAsync(z);
            await Task.Delay(TimeSpan.FromMilliseconds(1100), time);
            var r = await Rect();
            var factor = r is { } v && v.W > 0 ? $"{5472.0 / v.W:F2}x" : "?";
            Log($"  zoom {z,-3} = {err4,-10} rect {Show(r),-24} => {factor}");
        }

        // 4: panning. Only meaningful while zoomed, and the rect origin is the read-out that says
        // whether a coordinate landed where it was asked to.
        Log("\n--- pan at zoom 5 (rect origin is the instrument) ---");
        await camera.SetEvfZoomAsync(5);
        await Task.Delay(TimeSpan.FromMilliseconds(1100), time);
        foreach (var (x, y) in new (uint, uint)[] { (0, 0), (1000, 500), (2184, 1456), (4368, 2912), (9999, 9999) })
        {
            var errp = await camera.SetEvfZoomPositionAsync(x, y);
            await Task.Delay(TimeSpan.FromMilliseconds(900), time);
            var r = await Rect();
            var landed = r is { } v && v.X == x && v.Y == y ? "exact"
                : r is { } v2 ? $"clamped to ({v2.X},{v2.Y})" : "no frame";
            Log($"  asked ({x},{y}) = {errp,-10} rect {Show(r),-24} {landed}");
        }

        await camera.SetEvfZoomAsync(1);
        Log($"\nStopLiveView = {await camera.StopLiveViewAsync()}");
        return 0;
    }

    if (mode is "zoompan")
    {
        // Seen in rec10 (#30): a pan sent 5 ms after zooming 5x -> 1x never moved record 13, where the
        // same pan after a zoom that changed nothing did. Each trial starts settled at a known zoom and
        // position, sends the zoom, waits, sends the pan, and watches record 13. The 1->1 and
        // 5->5 pairs are the controls: the same zoom command, no change of magnification.
        // A trial is judged on record 13 reaching the target, not on leaving the start: over PTP/IP an
        // R6 hands out frames seconds late (#30), so the settled start can be a stale frame, and a drop
        // judged against it reads as a move. Both targets lie inside the sensor, where a pan lands exactly.
        int rounds = parse.GetValue(roundsOpt);
        var pairs = parse.GetValue(pairsOpt)!;
        var delays = parse.GetValue(delaysOpt)!;
        int watchMs = parse.GetValue(watchMsOpt);
        static uint U32(ReadOnlySpan<byte> s, int at) => BitConverter.ToUInt32(s[at..(at + 4)]);

        async Task<((uint X, uint Y)? Mag, uint? Zoom, (uint W, uint H)? Sensor, (uint W, uint H)? Size)> Frame()
        {
            for (var t = ClockWatch.StartNew(time); t.ElapsedMilliseconds < 1000;)
            {
                var (e, records) = await camera!.GetLiveViewRecordsAsync();
                if (e is EdsError.OK && records.Any(r => r.IsImage))
                {
                    (uint, uint)? mag = null, sensor = null, size = null; uint? zoom = null;
                    foreach (var r in records)
                    {
                        var p = r.Payload.Span;
                        if (r.Type == 13 && p.Length >= 16) { mag = (U32(p, 0), U32(p, 4)); size = (U32(p, 8), U32(p, 12)); }
                        else if (r.Type == 14 && p.Length >= 8) sensor = (U32(p, 0), U32(p, 4));
                        else if (r.Type == 4 && p.Length >= 4) zoom = U32(p, 0);
                    }
                    return (mag, zoom, sensor, size);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(10), time);
            }
            return (null, null, null, null);
        }
        async Task<((uint X, uint Y)? Mag, uint? Zoom)> Settle(int ms)
        {
            ((uint X, uint Y)? Mag, uint? Zoom) last = (null, null);
            for (var t = ClockWatch.StartNew(time); t.ElapsedMilliseconds < ms;)
                if (await Frame() is { Mag: not null } f) last = (f.Mag, f.Zoom);
            return last;
        }

        Log($"StartLiveView = {await camera.StartLiveViewAsync()}");
        var (afErr, afSystem) = await camera.GetEvfAfSystemAsync();
        Log($"Evf_AFMode = {afSystem} ({afErr}).");
        await Settle(1500);
        if (await Frame() is not { Sensor: { } sz, Size: { } m0 })
        {
            Log("No frame with records 13 and 14: nothing below this line means anything.");
            Log($"StopLiveView = {await camera.StopLiveViewAsync()}");
            return 1;
        }
        var centre = ((sz.W - m0.W) / 2, (sz.H - m0.H) / 2);
        Log($"sensor {sz.W}x{sz.H}, magnifier {m0.W}x{m0.H}, centre {centre}");
        Log($"pairs {string.Join(" ", pairs.Select(p => $"{p.From}:{p.To}"))}, delays {string.Join(" ", delays)} ms, watch {watchMs} ms, {rounds} round(s)");

        var trials = new List<(string Pair, int Delay, string Target, bool Landed, long PanAt, long PanTook, string Detail)>();
        (uint, uint)[] targets = [centre, (1000, 1000)];
        for (int round = 1; round <= rounds; round++)
        {
            Log($"--- round {round}");
            foreach (var (from, to) in pairs)
            foreach (var delay in delays)
            foreach (var target in targets)
            {
                // Settled start: magnification `from`, magnifier at (0,0), which lands near a corner,
                // far from both targets.
                await camera.SetEvfZoomAsync(from, verify: false);
                await Settle(1200);
                await camera.SetEvfZoomPositionAsync(0, 0, verify: false);
                var start = await Settle(1200);

                var sw = ClockWatch.StartNew(time);
                var zErr = await camera.SetEvfZoomAsync(to, verify: false);
                var zoomAt = sw.ElapsedMilliseconds;
                // Task.Delay moves in 15.6 ms steps on Windows (20 ms waits about 30, 50 and 60 both
                // about 62), too coarse for delays under 100 ms: sleep to within two steps, then yield.
                if (delay > 32) await Task.Delay(TimeSpan.FromMilliseconds(delay - 32), time);
                while (sw.ElapsedMilliseconds - zoomAt < delay) await Task.Yield();
                // Timed at its call and at its answer: the event pump takes the same session gate every
                // 200 ms, so a pan can wait for a GetEvent in flight, and it reaches the wire between the two.
                var panAt = sw.ElapsedMilliseconds;
                var (pErr, _) = await camera.SetEvfZoomPositionAsync(target.Item1, target.Item2, verify: false);
                var panAnsweredAt = sw.ElapsedMilliseconds;
                var panSent = ClockWatch.StartNew(time);

                long firstAt = -1;
                ((uint X, uint Y)? Mag, uint? Zoom) last = (null, null);
                while (panSent.ElapsedMilliseconds < watchMs)
                {
                    var f = await Frame();
                    if (f.Mag is null) continue;
                    last = (f.Mag, f.Zoom);
                    if (firstAt < 0 && f.Mag == target) firstAt = panSent.ElapsedMilliseconds;
                }
                var landed = last.Mag == target;
                var pair = $"{from}x->{to}x";
                var t = $"({target.Item1},{target.Item2})";
                var detail = $"start {start.Mag} z{start.Zoom}, zoom={zErr} at +{zoomAt} ms, pan at +{panAt} ms ={pErr} at +{panAnsweredAt} ms, end {last.Mag} z{last.Zoom}";
                trials.Add((pair, delay, t, landed, panAt, panAnsweredAt - panAt, detail));
                Log($"  {pair} delay {delay,4} ms target {t,-12} {(landed ? $"landed, first seen at {firstAt} ms" : "NOT LANDED")}   {detail}");
            }
        }

        await camera.SetEvfZoomAsync(1, verify: false);
        await Settle(800);
        await camera.SetEvfZoomPositionAsync(centre.Item1, centre.Item2, verify: false);
        Log($"StopLiveView = {await camera.StopLiveViewAsync()}");

        Console.WriteLine();
        Log("================ ZOOM THEN PAN ================");
        foreach (var g in trials.GroupBy(r => (r.Pair, r.Delay)))
            Log($"{g.Key.Pair,-7} delay {g.Key.Delay,4} ms: landed {g.Count(r => r.Landed)}/{g.Count()}"
                + $", pan at +{g.Min(r => r.PanAt)}-{g.Max(r => r.PanAt)} ms, answered {g.Min(r => r.PanTook)}-{g.Max(r => r.PanTook)} ms later"
                + $"  ({string.Join(", ", g.GroupBy(r => r.Target).Select(tg => $"{tg.Key} {tg.Count(r => r.Landed)}/{tg.Count()}"))})");
        return 0;
    }

    if (mode is "evf")
    {
        // Live-view magnification, panning and autofocus — plus the string properties, which are
        // read here because they are the cheapest possible check that the byte accessor works at
        // all, and one of them can be checked against a value from a different part of the firmware.
        Log("--- string properties (byte accessor) ---");
        foreach (var id in new[]
                 {
                     EdsPropertyId.LensName, EdsPropertyId.BodyIDEx, EdsPropertyId.OwnerName,
                     EdsPropertyId.Artist, EdsPropertyId.Copyright,
                 })
        {
            var (e, text) = await camera.GetPropertyStringAsync(id);
            var (bytesErr, bytes) = await camera.GetPropertyBytesAsync(id);
            Log($"  {id,-12} = {(e is EdsError.OK ? $"\"{text}\"" : e.ToString())}"
                + $"   [{bytes.Length} bytes{(bytesErr is EdsError.OK ? "" : $", {bytesErr}")}]");
        }
        // Two different identifiers, not two readings of one: 0xD1AF is the serial printed on the
        // body, GetDeviceInfo's is a 32-hex-digit internal id. Printed together so nobody re-derives
        // that the hard way.
        var (_, bodyId) = await camera.GetBodyIdAsync();
        Log($"  BodyIDEx (0xD1AF): \"{bodyId}\"   GetDeviceInfo serial: \"{camera.SerialNumber}\"");

        Log($"\n  0x9154 DoAf:         {camera.SupportsLiveViewAutoFocus}");
        Log($"  0x9158 Zoom:         {camera.SupportsEvfZoom}");
        Log($"  0x9159 ZoomPosition: {camera.SupportsEvfZoomPosition}");

        Log("\n--- live view ---");
        Log($"StartLiveView = {await camera.StartLiveViewAsync()}");
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time);

        // A frame is only evidence if it has real bytes in it — a body that has stopped streaming
        // answers OK forever with a zero-length payload.
        async Task<int> Frames(string tag, int want = 3)
        {
            int got = 0;
            for (int i = 0; i < 25 && got < want; i++)
            {
                var (e, jpeg) = await camera!.GetLiveViewFrameAsync();
                if (e is EdsError.OK && jpeg.Length > 1000 && jpeg[0] == 0xFF && jpeg[1] == 0xD8)
                {
                    var path = Path.Combine(outDir, $"{tag}_{got}.jpg");
                    await File.WriteAllBytesAsync(path, jpeg);
                    if (got is 0) Log($"  {tag}: {jpeg.Length:N0} bytes -> {Path.GetFileName(path)}");
                    got++;
                }
                else await Task.Delay(TimeSpan.FromMilliseconds(120), time);
            }
            if (got is 0) Log($"  {tag}: NO FRAME — nothing below this line means anything");
            return got;
        }

        // The envelope's non-image records are where the zoom rect must live. Logging type+length at
        // each zoom level is what makes it identifiable: the record that changes when zoom changes.
        async Task Records(string tag)
        {
            var (e, records) = await camera!.GetLiveViewRecordsAsync();
            if (e is not EdsError.OK || records.Count is 0) { Log($"  {tag} records: none ({e})"); return; }
            foreach (var r in records)
            {
                var head = string.Join(' ', r.Payload.Span[..Math.Min(32, r.Payload.Length)].ToArray().Select(b => b.ToString("X2")));
                Log($"  {tag} record type={r.Type,-3} len={r.Payload.Length,-8} {(r.IsImage ? "(JPEG)" : head)}");
            }
        }

        await Frames("zoom1");
        await Records("zoom1");
        Log($"  rect: {await camera.GetEvfZoomRectAsync()}");

        // The guard, both ways round. LiveFace is the factory default and silently blocks
        // magnification, so the SDK must refuse rather than relay the camera's OK — and it must NOT
        // refuse once the AF method allows it. A test that only showed one direction would be
        // satisfied by a method that always refuses.
        Log("\n--- the AF-method gate ---");
        var (_, afWas) = await camera.GetEvfAfSystemAsync();
        var afAllowed = await camera.GetRawAllowedValuesAsync(0xD1BA);
        Log($"  Evf_AFMode as found: {afWas}");
        Log($"  Evf_AFMode allowed:  {(afAllowed is null ? "none announced" : string.Join(", ", afAllowed.Select(a => $"{(CanonEvfAfSystem)a}({a})")))}");
        // With a manual lens or a telescope there are no electronic contacts, so whether this
        // setting is even changeable is the thing to watch — the unlock depends on it entirely.
        Log($"  Lens: \"{(await camera.GetLensNameAsync()).Value}\"");

        foreach (var af in new[] { CanonEvfAfSystem.LiveFace, CanonEvfAfSystem.Live })
        {
            Log($"\n  SetEvfAfSystem({af}) = {await camera.SetEvfAfSystemAsync(af)}");
            await Task.Delay(TimeSpan.FromMilliseconds(900), time);
            await camera.DrainEventsAsync();
            var (_, afNow) = await camera.GetEvfAfSystemAsync();
            Log($"    reads back: {afNow}{(afNow == af ? "" : "  <<< DID NOT TAKE")}");

            var zoomErr = await camera.SetEvfZoomAsync(CanonEvfZoom.X5);
            var rect = await camera.GetEvfZoomRectAsync();
            Log($"    SetEvfZoom(X5) = {zoomErr}   rect {rect}");

            // Only one of these is a rule. Zoom in Live MUST work — if it does not, the feature is
            // broken. Whether LiveFace blocks it is lens-dependent: with an EF lens attached it is
            // silently ignored, with no lens (the telescope case) it magnifies anyway. So that row
            // is reported rather than asserted, and the SDK decides by verifying the rect instead of
            // by knowing this rule — which is why it gets both cases right without being told.
            if (af is CanonEvfAfSystem.Live)
            {
                Log($"    => must be OK: {(zoomErr is EdsError.OK ? "CORRECT" : "*** WRONG ***")}");
                if (zoomErr is not EdsError.OK) failures++;
            }
            else
            {
                Log($"    => lens-dependent, not asserted: this body "
                    + $"{(zoomErr is EdsError.OK ? "ALLOWED" : "BLOCKED")} zoom in {af}");
            }

            await Frames($"af_{af}_zoom5", want: 1);
            await camera.SetEvfZoomAsync(CanonEvfZoom.Fit, verify: false);
            await Task.Delay(TimeSpan.FromMilliseconds(700), time);
        }

        // Pan, with the gate open. The rect origin says where the crop actually landed; the camera
        // clamps silently to keep the crop on the sensor.
        Log("\n--- pan at 5x ---");
        await camera.SetEvfAfSystemAsync(CanonEvfAfSystem.Live);
        await Task.Delay(TimeSpan.FromMilliseconds(700), time);
        Log($"  zoom X5 = {await camera.SetEvfZoomAsync(CanonEvfZoom.X5)}");
        foreach (var (x, y) in new (uint, uint)[] { (0, 0), (2184, 1456), (4368, 2912) })
        {
            Log($"  SetEvfZoomPosition({x},{y}) = {await camera.SetEvfZoomPositionAsync(x, y)}");
            await Task.Delay(TimeSpan.FromMilliseconds(900), time);
            Log($"    landed: {await camera.GetEvfZoomRectAsync()}");
            await Frames($"pan_{x}x{y}", want: 1);
        }

        Log($"\n  back to 1x = {await camera.SetEvfZoomAsync(CanonEvfZoom.Fit)}");
        await Task.Delay(TimeSpan.FromMilliseconds(1000), time);
        await Frames("zoom1_again", want: 1);

        Log("\n--- live-view autofocus (0x9154) ---");
        camera.PropertyChanged += (_, e) => Log($"       evt prop {e.PropertyId} = 0x{e.Value:X}");
        camera.StateChanged += (_, e) => Log($"       evt state {e.EventType} param=0x{e.Param:X}");
        var afStart = clock.Elapsed;
        Log($"  AutoFocusLiveView = {await camera.AutoFocusLiveViewAsync()}  (+{(clock.Elapsed - afStart).TotalMilliseconds:F0} ms)");
        // AF returns on acceptance, not on focus — the outcome is on the event stream, and the frames
        // are the visual record of whether the image actually snapped into focus.
        for (int i = 0; i < 6; i++) { await Task.Delay(TimeSpan.FromMilliseconds(500), time); await camera.DrainEventsAsync(); }
        await Frames("after_af", want: 2);
        Log($"  AfCancel = {await camera.CancelAutoFocusAsync()}");

        Log($"\nStopLiveView = {await camera.StopLiveViewAsync()}");
        Log($"Frames written to {outDir}");
        return 0;
    }

    if (mode is "diag")
    {
        // Everything the body will admit about why it might refuse to release, before asking it to.
        foreach (var id in new[]
                 {
                     EdsPropertyId.BatteryLevel, EdsPropertyId.AvailableShots, EdsPropertyId.AFMode,
                     EdsPropertyId.DriveMode, EdsPropertyId.Av, EdsPropertyId.ISOSpeed,
                     EdsPropertyId.SaveTo, EdsPropertyId.ImageQuality,
                 })
        {
            var (e, v) = await camera.GetPropertyAsync(id);
            Log($"  {id,-16} = {(e is EdsError.OK ? $"0x{v:X} ({v})" : e.ToString())}");
        }

        Log("\n--- diag 1: MLU off, Tv 1/60, single 0x910F, watch the stream for 15 s");
        await SetMlu(false);
        await SetTv(EdsTv.Tv_1_60);
        objects.Clear();
        await camera.DrainEventsAsync();
        await Release("0x910F");
        Log($"  result: {await CollectAsync("D1", TimeSpan.FromSeconds(15))}");

        Log("\n--- diag 2: MLU off, bulb 3 s — the path that worked last session");
        await SetTv(EdsTv.Bulb);
        objects.Clear();
        await camera.DrainEventsAsync();
        await BulbStart();
        await Wait(3);
        await BulbEnd();
        Log($"  result: {await CollectAsync("D2", TimeSpan.FromSeconds(15))}");

        Log("\n--- diag 3: MLU off, live view vitality probe (mirror should flip audibly)");
        Log($"  StartLiveView = {await camera.StartLiveViewAsync()}");
        int real = 0;
        for (int i = 0; i < 400 && real < 10; i++)
        {
            var (fe, jpeg) = await camera.GetLiveViewFrameAsync();
            if (fe is EdsError.OK && jpeg is [0xFF, 0xD8, ..]) real++;
            await Task.Delay(TimeSpan.FromMilliseconds(25), time);
        }
        Log($"  live-view frames with real JPEG data: {real}");
        Log($"  StopLiveView = {await camera.StopLiveViewAsync()}");
        return 0;
    }

    var tests = new (string Id, string What, Func<Task> Run)[]
    {
        ("C1", "CONTROL, MLU off: single 0x910F at 1/60 — must deliver a file",
            async () => { await SetTv(EdsTv.Tv_1_60); await Release("0x910F"); }),

        ("T1", "MLU on: single 0x910F at 1/60 (baseline discard)",
            async () => { await SetTv(EdsTv.Tv_1_60); await Release("0x910F"); }),

        ("T2", "MLU on: 0x910F, wait 3s, 0x910F — the two-press analogue",
            async () => { await SetTv(EdsTv.Tv_1_60); await Release("0x910F #1"); await Wait(3); await Release("0x910F #2"); }),

        ("T3", "MLU on: BulbStart, 1s, 0x910F, 4s, BulbEnd — release inside the bulb window",
            async () => { await SetTv(EdsTv.Bulb); await BulbStart(); await Wait(1); await Release("0x910F"); await Wait(4); await BulbEnd(); }),

        ("T4", "MLU on: 0x910F, 2s, BulbStart, 4s, BulbEnd — release raises, bulb exposes",
            async () => { await SetTv(EdsTv.Bulb); await Release("0x910F"); await Wait(2); await BulbStart(); await Wait(4); await BulbEnd(); }),

        ("T5", "MLU on: BulbStart, 2s, BulbStart, 4s, BulbEnd — bulb start twice",
            async () => { await SetTv(EdsTv.Bulb); await BulbStart(); await Wait(2); await BulbStart(); await Wait(4); await BulbEnd(); }),

        ("T6", "MLU on: BulbStart, 4s, BulbEnd, 1.5s, 0x910F — bulb arms, release fires",
            async () => { await SetTv(EdsTv.Bulb); await BulbStart(); await Wait(4); await BulbEnd(); await Wait(1.5); await Release("0x910F"); }),

        ("T7", "MLU on: release, 1s, 0x9130 ResetMirrorLockupState, 1s, release",
            async () => { await SetTv(EdsTv.Tv_1_60); await Release("release #1"); await Wait(1); await Step("0x9130 reset MLU state", () => camera.ResetMirrorLockupStateAsync()); await Wait(1); await Release("release #2"); }),

        // Only a body with the real 0xD1BF property can answer this, and it is the measurement the
        // 450D could never give: did the first press actually raise the mirror, or was it discarded?
        // "Nothing was delivered" cannot tell those apart; a mirror reported Up between the presses
        // would mean MLU remote capture is a sequencing problem rather than a refusal.
        ("T8", "MLU on: release, read 0xD1BF mirror state, 2s, release, read again",
            async () =>
            {
                await SetTv(EdsTv.Tv_1_60);
                await Release("release #1");
                await MirrorState("after press 1");
                await Wait(2);
                await Release("release #2");
                await MirrorState("after press 2");
            }),

        ("C2", "CONTROL, MLU off: BulbStart, 3s, BulbEnd — must deliver a file",
            async () => { await SetTv(EdsTv.Bulb); await BulbStart(); await Wait(3); await BulbEnd(); }),

        // The manual's own MLU workaround for the physical shutter button: in self-timer the body
        // raises the mirror, waits out the countdown, then exposes — one press, no second press. If
        // any drive mode makes remote MLU work, it is this one.
        ("T9", $"MLU on + self-timer drive 0x{SelfTimerDrive:X}: single release",
            async () => { await SetDrive(SelfTimerDrive); await SetTv(EdsTv.Tv_1_60); await Release("release"); }),

        ("T10", $"MLU on + self-timer drive 0x{SelfTimerDrive2:X}: single release",
            async () => { await SetDrive(SelfTimerDrive2); await SetTv(EdsTv.Tv_1_60); await Release("release"); }),

        ("T11", $"MLU on + self-timer drive 0x{SelfTimerDrive3:X}: single release",
            async () => { await SetDrive(SelfTimerDrive3); await SetTv(EdsTv.Tv_1_60); await Release("release"); }),

        // Self-timer plus a second press. If the timer raises the mirror and then waits for a
        // confirming press rather than exposing on its own, this is the combination that finds it.
        ("T12", $"MLU on + self-timer drive 0x{SelfTimerDrive:X}: release, 5s, release",
            async () => { await SetDrive(SelfTimerDrive); await SetTv(EdsTv.Tv_1_60); await Release("release #1"); await Wait(5); await Release("release #2"); }),

        ("C3", "CONTROL, MLU off: single release at 1/60 — must deliver a file",
            async () => { await SetDrive(0x00); await SetTv(EdsTv.Tv_1_60); await Release("release"); }),

        // The control that decides whether the T9/T10/T11 rows mean anything. If a self-timer drive
        // does not deliver with lockup OFF, then the body does not honour self-timer on a PTP release
        // at all, and those rows are measuring the drive mode rather than mirror lockup.
        ("C4", $"CONTROL, MLU off + self-timer drive 0x{SelfTimerDrive:X}: does the timer fire remotely at all?",
            async () => { await SetDrive(SelfTimerDrive); await SetTv(EdsTv.Tv_1_60); await Release("release"); }),

        ("C5", $"CONTROL, MLU off + self-timer drive 0x{SelfTimerDrive2:X}: does the timer fire remotely at all?",
            async () => { await SetDrive(SelfTimerDrive2); await SetTv(EdsTv.Tv_1_60); await Release("release"); }),

        ("C6", $"CONTROL, MLU off + self-timer drive 0x{SelfTimerDrive3:X}: does the timer fire remotely at all?",
            async () => { await SetDrive(SelfTimerDrive3); await SetTv(EdsTv.Tv_1_60); await Release("release"); }),
    };

    var results = new List<(string Id, string What, bool Mlu, bool Delivered, long Bytes)>();

    foreach (var (id, what, run) in tests)
    {
        if (only is not null && !only.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
        if (id is "T7" && !camera.SupportedOperations.Contains(0x9130))
        {
            Log($"\n===== {id} SKIPPED — body does not advertise 0x9130 =====");
            continue;
        }

        bool wantMlu = id[0] is 'T';
        Console.WriteLine();
        Log($"===== {id}  {what}");

        if (!await SetMlu(wantMlu)) { failures++; results.Add((id, what, wantMlu, false, 0)); continue; }

        objects.Clear();
        await camera.DrainEventsAsync();
        await run();

        var (delivered, bytes) = await CollectAsync(id, TimeSpan.FromSeconds(15));
        results.Add((id, what, wantMlu, delivered, bytes));
        Log($"===== {id} {(delivered ? $"EXPOSED — {bytes:N0} bytes" : "nothing delivered")}");

        // Long enough for a raised mirror to drop on its own, so the next test starts from a known
        // state rather than inheriting this one's.
        if (wantMlu && !delivered) await Wait(settleSeconds, "settle (let any raised mirror drop)");
    }

    Console.WriteLine();
    Log("================ SUMMARY ================");
    foreach (var (id, what, mlu, delivered, bytes) in results)
        Log($"{id,-3} MLU={(mlu ? "on " : "off")}  {(delivered ? $"EXPOSED {bytes,10:N0} b" : "nothing        ")}  {what}");

    var controls = results.Where(r => r.Id[0] is 'C').ToList();
    if (controls.Count > 0 && controls.All(c => !c.Delivered))
    {
        Log("!! Both controls failed — the body was not exposing at all, so every MLU result here is void.");
        failures++;
    }
}
finally
{
    Log($"\nRestoring: MLU off = {await camera.SetMirrorLockupAsync(EdsMirrorUpSetting.Off)}");

    // Put back what was found, rather than a hardcoded 1/60 plus whatever ISO and aperture the run
    // happened to end on. Writes of a value the body already holds answer DeviceBusy, which is
    // harmless here and why these are logged rather than checked.
    if (entryTv is { } restoreTv)
        Log($"Restoring: Tv = {restoreTv} = {await camera.SetShutterSpeedAsync(restoreTv)}");
    if (entryAv is { } restoreAv)
        Log($"Restoring: Av = {restoreAv} = {await camera.SetApertureAsync(restoreAv)}");
    if (entryIso is { } restoreIso)
        Log($"Restoring: ISO = {restoreIso} = {await camera.SetISOAsync(restoreIso)}");
    await camera.StopEventPollingAsync();
    Log($"CloseSession = {await camera.CloseSessionAsync()}");
    await camera.DisposeAsync();
    Log($"Artefacts in {outDir}");
}
return failures;

async Task<bool> SetMlu(bool on)
{
    var want = on ? EdsMirrorUpSetting.On : EdsMirrorUpSetting.Off;
    var e = await camera!.SetMirrorLockupAsync(want);
    // SetMirrorLockupAsync verifies with a fresh C.Fn read-back and answers OperationRefused when
    // the body kept its old value, so this is a real check and not an echoed ACK.
    Log($"  MLU -> {want} = {e}   (camera reports {camera.MirrorLockupEnabled?.ToString() ?? "unknown"})");
    if (e is EdsError.OK) return true;
    Log("  !! could not establish the mirror-lockup state — skipping this test rather than guessing");
    return false;
}

async Task SetTv(EdsTv tv)
{
    var e = await camera!.SetShutterSpeedAsync(tv);
    var (_, now) = await camera.GetShutterSpeedAsync();
    Log($"  Tv -> {tv} = {e}   (camera reports {now})");
}

// Named for what actually goes on the wire: TakePictureAsync sends the 0x9128/0x9129 press pair on
// bodies that have it and the single-shot 0x910F on those that do not, and a log that says "0x910F"
// on a 6D is a log that will mislead whoever reads it next.
Task<EdsError> Release(string label) =>
    Step($"{label} ({(camera!.SupportedOperations.Contains(0x9128) ? "0x9128/9" : "0x910F")})",
        () => camera.TakePictureAsync());

// Raw, not EdsDriveMode: the value has to come from the body's own allowed list (printed at
// startup), and a 450D offers one the enum does not name.
async Task SetDrive(uint mode)
{
    var e = await camera!.SetRawPropertyAsync(0xD106, mode);
    await camera.DrainEventsAsync();
    var (_, now) = await camera.GetPropertyAsync(EdsPropertyId.DriveMode);
    Log($"  DriveMode -> 0x{mode:X} = {e}   (camera reports 0x{now:X}"
        + $"{(now == mode ? "" : " — DID NOT TAKE, this row is void")})");
}

// Only meaningful where 0xD1BF exists; elsewhere GetMirrorLockupStateAsync derives Enable/Disable
// from the setting and says nothing about the mirror, so the log marks which kind of answer it is.
async Task MirrorState(string when)
{
    var (e, state) = await camera!.GetPropertyAsync(EdsPropertyId.MirrorLockUpState);
    Log(e is EdsError.OK
        ? $"  mirror state {when}: 0x{state:X} (0xD1BF, real)"
        : $"  mirror state {when}: unavailable ({e}) — body has no 0xD1BF, position unknowable");
}
Task<EdsError> BulbStart() => Step("0x9125 BulbStart", () => camera!.BulbStartAsync());
Task<EdsError> BulbEnd() => Step("0x9126 BulbEnd", () => camera!.BulbEndAsync());

async Task<EdsError> Step(string label, Func<Task<EdsError>> op)
{
    var sw = ClockWatch.StartNew(time);
    var e = await op();
    sw.Stop();
    // The timing is the tell: a discarded release comes back in ~20 ms, a real release sequence
    // occupies the body for ~2.1 s.
    Log($"  {label,-24} = {e,-16} {sw.ElapsedMilliseconds,6} ms");
    return e;
}

async Task Wait(double seconds, string? label = null)
{
    if (label is not null) Log($"  ... {label}, {seconds:0.#}s");
    await Task.Delay(TimeSpan.FromSeconds(seconds), time);
}

// Waits out the window, then downloads whatever arrived. Returns the largest file, because a
// sequence that fires twice is exactly the thing worth noticing.
async Task<(bool Delivered, long Bytes)> CollectAsync(string id, TimeSpan window)
{
    var deadline = ClockWatch.StartNew(time);
    while (deadline.Elapsed < window)
    {
        if (!objects.IsEmpty) break;
        await Task.Delay(TimeSpan.FromMilliseconds(100), time);
    }
    // Something arrived — give a second frame a chance to show up before moving on.
    await Task.Delay(TimeSpan.FromMilliseconds(1500), time);

    (TimeSpan At, uint Handle)[] found;
    found = [.. objects];
    if (found.Length is 0) return (false, 0);

    long largest = 0;
    lastDownloads.Clear();
    foreach (var (at, handle) in found)
    {
        var (_, name) = await camera!.GetObjectFileNameAsync(handle);
        var ext = Path.GetExtension(name) is { Length: > 0 } x ? x : ".cr2";
        var path = Path.Combine(outDir, $"{id}_{at:mm\\-ss}_{handle:X8}{ext}");
        await using (var fs = File.Create(path))
        {
            var e = await camera.DownloadAsync(handle, fs);
            Log($"  downloaded {Path.GetFileName(path)}: {e}, {fs.Length:N0} bytes  (camera name {name ?? "?"})");
            largest = Math.Max(largest, fs.Length);
            if (e is EdsError.OK) lastDownloads.Add(path);
        }
        await camera.TransferCompleteAsync(handle);
    }
    return (true, largest);
}

// The PTP/IP identity the viewer pairs under, shared with it: a Canon body refuses any client GUID
// other than the one it was paired with, so a GUID of this tool's own would mean pairing the body
// again every time one program followed the other.
static (Guid Guid, string Path, bool Created) PairedClientGuid()
{
    var path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FC.SDK", "viewer-ptpip-client.guid");
    if (File.Exists(path) && Guid.TryParse(File.ReadAllText(path).Trim(), out var stored))
        return (stored, path, false);

    var guid = Guid.NewGuid();
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, guid.ToString());
    return (guid, path, true);
}
