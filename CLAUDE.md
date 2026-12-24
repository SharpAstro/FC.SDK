# FC.SDK — Developer Guide

## Build

```
dotnet build
```

Requires .NET 10 SDK. No native dependencies needed to compile — LibUsbDotNet is a NuGet package, WPD COM interop is source-generated.

## Architecture

Four layers, bottom-up:

### Transport (`Transport/`)

`IPtpTransport` is the seam. Three implementations:

**`ConnectAsync` must be idempotent**: `CanonCamera.OpenSessionAsync` connects again after the caller
already did. Over WiFi a second handshake opened a second command connection the body never answered,
and it dropped both a minute later — every WiFi `OpenSession` failed that way until 2026-11-06
(`PtpIpTransportTests` pins it). The WPD and PTP/IP transports are idempotent; `UsbPtpTransport`
still reopens the device on a second call.

- **`WpdPtpTransport`** — Windows only. Uses WPD COM API via `[GeneratedComInterface]` (AOT safe). Talks to the camera through the stock MTP class driver (`wpdmtp.sys`) — no driver replacement needed. Does NOT use the raw `SendAsync`/`ReceiveAsync` path; instead exposes `ExecuteCommandAsync`, `ExecuteCommandReadDataAsync`, `ExecuteCommandWriteDataAsync` which map to the three WPD MTP extension command phases. The COM interfaces are defined in `WpdInterop.cs` with full vtable ordering.

- **`UsbPtpTransport`** — Cross-platform via LibUsbDotNet. Requires WinUSB driver on Windows (Zadig). Claims USB interface 0 (class 0x06 Still Image), uses Bulk-Out (EP2), Bulk-In (EP1), Interrupt-In (EP3). Canon VID = `0x04A9`.

- **`PtpIpTransport`** — WiFi/TCP (CIPA DC-005). Two `TcpClient` connections to port 15740 (command + event). `PtpIpFraming` translates between `PtpSession`'s PTP containers and PTP/IP packets, which carry no container header and announce a data-out phase in the request itself; `PtpIpFramingTests` pins the byte layout. **A Canon body pairs with the client GUID** and answers `InitFail` to any other, so callers pass a persisted one to `ConnectWifi` (the viewer keeps its own under `%LOCALAPPDATA%\FC.SDK`). First connection requires on-camera pairing approval: the prompt appears within half a second and neither body times it out (nothing in 180 s on a 6D, issue #29), so the handshake has its own bounds: 5 s for the event connection's TCP connect and its `Init_Event_Ack` (measured at 17 ms or less), 120 s for `Init_Command_Ack`, which is the operator pressing OK (64.2 s the slowest measured, pressed late on purpose; a paired 6D took 4.26 s on its first connection of a day). The prompt outlives that bound: pressing OK afterwards pairs the body, but its connection must be started again before the next connect, and the error says so. **The command connection's TCP connect is retried for 30 s** (`ConnectBudget`: 2 s attempts, at most one a second), because **a Canon body is off the network after every session**: a 6D drops its Wi-Fi link 0.7 to 1.5 s after a close for about 10.5 s, an R6 for about 19.5 s, and each repeats it every 70.7 s / 80.0 s while it waits, on its own clock (issue #29, 2026-11-15, home network only). 4.0's single 5 s connect failed every reconnect started within seconds of a close (0 of 9); the retry got 24 of 24. A refusing body (an R6 on its "target not found" screen) and an absent one look alike to a 2 s attempt on Windows, where a refusal takes 2.1 s to report, so the budget's `IOException` names both. Every failure to connect is an `IOException` that names its step, and none leaves as a `SocketException`. With nothing listening a connect fails after 30 s. Disposing the transport ends a connect in progress. **Not tried yet: a connect started in the first 2 s after a close**, while the body is still on the network (the earliest one measured started 2.5 s after). If the body takes that connection and then leaves, the retry is over and the connect waits the whole 120 s for an answer. They go through a linked token: `TcpClient.ReceiveTimeout`/`SendTimeout` do nothing for async reads, which is why a silent host used to hang `OpenSession` for good. The camera is either its own AP at `192.168.0.1` or on a home network at a DHCP address, where the viewer's scan finds it with an SSDP M-SEARCH (`WifiDiscovery`) or offers the last host that connected. The scan sends three searches spread over its 3 s window (at 0, 1 and 2 s). That costs nothing and cures nothing: 123 of 150 scans found a 6D that way against 118 back to back (issue #29). A scan misses a body that is off the network, as above, and the "(last connected)" row is what covers it. A reply that goes silent for 60 s (`ReplyIdleTimeout`, idle rather than total so a 25 MB download is not cut) fails as an `IOException` and the link stays refused, since a late reply would answer the wrong command; an R6 once stopped answering mid live view and the viewer hung. **Once a request is on the wire its reply is read to the end, whoever stopped waiting.** A cancelled caller returns at once, the read goes on by itself, and the next command waits for it before writing anything; a reply nobody waits for may go silent for 5 s (`AbandonedReplyIdleTimeout`) before the link is refused. Before that a cancelled `GetEvent` left its reply in the stream and `CloseSession` read it as its own ("Expected PTP/IP Operation_Response, got StartDataPacket", 2 runs in 10 on a 6D, issue #29). PTP/IP is the only transport whose reply read honoured the caller's token, so the only one that needed this. For the same reason the event pump's stop waits up to 2 s for its `GetEvent` in flight before cancelling it, and `CloseSessionAsync` sends `CloseSession` even when the steps before it fail.

### Protocol (`Protocol/`)

- **`PtpPacket`** — `readonly ref struct` over `Span<byte>` for zero-copy read. Static factory methods write command/data containers. Wire format: 12-byte header (uint32 Length, uint16 Type, uint16 Code, uint32 TxId). All serialization via `BinaryPrimitives`, little-endian.

- **`PtpSession`** — Owns the transaction ID counter (`Interlocked.Increment`). `SemaphoreSlim(1)` enforces PTP half-duplex (one command in flight at a time). Uses `ArrayPool<byte>.Shared` for buffer rental. Three send patterns: command-only, command+data, command+receive-data. Its receive buffer is a fixed 512 KB, so PTP/IP and USB take a data-in phase through `IPtpDataInTransport` instead, sized by the camera's own announcement (Start_Data total, or the data container's length word) — a full-size image fails otherwise.

- **`PtpErrorMapper`** — Maps `PtpResponseCode` to `EdsError`. PTP standard codes (0x2xxx) and Canon vendor codes (0xAxxx) both handled.

### Canon (`Canon/`)

- **`CanonPtpSession`** — Wraps all Canon vendor opcodes (0x9xxx range). Session lifecycle: `OpenSession(0x1002)` → `GetDeviceInfo(0x1001)` → `SetRemoteMode(0x9114, 1)` → `SetEventMode(0x9115, 1)` → `SetRequestOLCInfoGroup(0x913D, 0x1fff)` → drain `GetEvent` → `RequestDevicePropValue(0x9127)` for the properties the camera never volunteers → drain again. Capture uses `RemoteReleaseOn/Off(0x9128/0x9129)`; param1 is the press stage (1=half, 2=full, 3=half+full), and we do not yet send param2 (0=AF, 1=MF). Bulb wraps AF + `BulbStart(0x9125)` / `BulbEnd(0x9126)`.

- **`CanonPropertyMap`** — `FrozenDictionary<EdsPropertyId, (ushort PtpCode, int Size)>` mapping EDSDK property IDs to Canon PTP property codes (0xD1xx), plus the reverse map for naming raw codes in diagnostics dumps.

- **`CanonPropertyCache`** — Mirror of the camera's property state, fed **only** by the event stream. See "Reading and writing EOS properties" below; this is the single most load-bearing thing to understand about the Canon protocol.

- **`EventPoller`** — Background `Task.Run` loop calling `CanonPtpSession.DrainEventsAsync` every ~200ms. Decoding, cache updates and event dispatch all live in `PollEventsAsync`, so every consumer sees the same stream no matter who polled. Events are variable-length records terminated by sentinel `{length=8, type=0}`, decoded into `CanonPtpEvent` structs (which retain the raw payload for records wider than three words).

### Public API (root)

- **`CanonCamera`** — Entry point. Static factories: `ConnectUsb`, `ConnectWifi`, `ConnectWpd`, `ConnectWpdIoctl`. Async session/capture/live-view/property methods. Event handlers (`PropertyChanged`, `ObjectAdded`, `StateChanged`) are subscribed for the object's whole lifetime, not just while the poller runs, because the open-session drain and property reads also pull events. Diagnostics: `DumpPropertiesAsync`, `SupportedOperations`, `GetRawPropertyAsync`/`SetRawPropertyAsync`, `GetAllowedValuesAsync`, `CreateDeviceReportAsync`.

- **`CanonDeviceReport`** — the one artefact to ask a bug reporter for. Markdown: model, transport, every advertised operation, every announced property with its allowed values, and the **decoded Custom Function block in wire order with menu numbers**. On a 450D that order maps straight to the camera's own menu numbers, so a reporter could name every entry from their camera; on a 6D it does within the one group the body sends (menu I, II, III come as wire groups 1, 3, 4); on an EOS R6 it does not (an R6 lists entries in id order), and the report says so — there a second report after changing one item, or a `watch` run, is what names an id. It also refuses to be trusted on a weak battery: a body reporting `0xD111` level 0 (libgphoto2's "low") gets a loud warning, and level 1 a milder note. The scale is not linear and 1 means half charged (see `CanonBattery`), but at level 1 a 450D has been seen to drop live view mid-stream and announce dial movements nobody made. (It does *not* stop capturing — that symptom turned out to be mirror lockup; see the Testing section.)

## What is still missing vs EDSDK

**`docs/edsdk-feature-gaps.md`** is the tracked list — read it before concluding that something is
absent by design, and update it when a gap closes. Still open at 3.0: no PTP filesystem (six opcodes
declared, zero uses), 31 of EDSDK's 234 property pairs mapped, no movie control, and no hotplug on
macOS (Windows and Linux: next section).

## Cameras plugged in and out

`CanonCamera.WatchUsbCamerasAsync` (6.1) is `SharpAstro.Usb`'s watch over every USB device, the sibling
`../USB.Lib`, with `Transport/UsbCameraWatch.cs` deciding which of them are Canon cameras and when.

- **Canon's vendor id is not enough.** `0x04A9` is on its printers and scanners too. On Windows a camera
  is one WPD lists, on Linux one with a PTP interface (class 06).
- **A camera is on USB before it can be connected to.** On Windows its driver has to start, and be
  installed in a socket the body is new to: done 0.3 to 0.5 s after the arrival on a 6D (measured in
  USB.Lib, 2026-12-24). So the watch looks again every 250 ms, for 30 s, and reports the arrival then.
  A device that never becomes a camera is never reported, and its leaving is not either.
- **The WPD device id is the USB instance id, rewritten** (`\\?\`, `#` for `\`, the WPD interface class),
  which is what ties the two lists together. A body that reports no USB serial (a 6D) has another id
  in every socket: it is an address, not an identity. `ReadWpdIdentityAsync` reads which body it is.
- **`Left` is how an unplugged camera is noticed over WPD COM**, which raises no `ConnectionLost`. Windows
  records a hub pulled with a 6D on it 2.5 s late, so `Left` can come after the first failed command. A
  body that is switched off leaves the bus as well, and USB does not tell which it was.
- **Not seen: a body on Windows whose driver was replaced for libusb** (WPD does not list it), and
  anything on macOS, where `CanWatchUsbCameras` is false.
- **USB.Lib gets no logger here.** It names every device that comes or goes, often with its serial
  number, and the viewer's log is what a bug reporter is asked for. `UsbCameraWatch` logs the Canon ones.
- `UsbCameraWatchTests` runs it on a scripted bus and a fake clock. On a body:
  `FC.SDK.Diagnostics usb --connect` prints each change, how long after it was known, and whether a
  session opens at once.

## Live-view magnification, verified on a 6D

Full write-up in **`docs/canon-live-view-zoom.md`**. Three things that are easy to get wrong:

- **Zoom is an operation, not a property.** `0x9158 Zoom` (1 arg) and `0x9159 ZoomPosition` (2 args:
  x, y). EDSDK exposes them as `Evf_Zoom` (0x507) / `Evf_ZoomPosition` (0x508) and **no such PTP
  property exists** — do not map those ids. `../tianwen` deferred its whole DSLR planetary mode
  waiting for a point/rect property accessor that was never needed.
- **`Evf_AFMode` (0xD1BA, libgphoto2 `LvAfSystem`) can silently gate magnification** — and it is a
  condition, not a rule. *With a lens attached*, the factory-default `LiveFace` makes the zoom
  operation answer `OK` while the feed stays at full frame; `Live` and `Quick` crop. *With no lens*
  (a body on a telescope) the same body magnifies in all three, and the pan inset disappears too. So
  do not encode the rule: `SetEvfZoomAsync` verifies against the zoom rect and answers
  `OperationRefused` only when the frame really did not crop — same pattern as the mirror-lockup
  refusal, and it gets both configurations right without knowing which it is in. Set `Live` anyway;
  it worked in every configuration measured.
- **The zoom rect is the only honest read-out of magnification**, and it comes from the live-view envelope, not a
  property: record type 18 is `[x][y][w][h]`, type 14 the sensor size. The factor is a *threshold*
  (5–8 all give 5×) and "5×" is really 4.96×, so read `GetEvfZoomRectAsync` rather than trusting what
  was asked for. **But 18 is the origin of the image sent plus the size of the area shown, and at
  10× the JPEG is still the 5× image**, so 18 reads the 5× origin with the 10× size. Where the
  magnifier (and so a pan) actually is, at every magnification 1× included, is record 13.
  `GetLiveViewFrameAndInfoAsync` decodes 4, 7, 8, 10, 13, 14 and 18 from the same envelope as the
  frame; panning is exact and silently clamped, and record 13 reports where it landed. Record 10
  is when the body made the frame, and `SetEvfZoomPositionAsync` settles only on frames made after
  its command: an R6 over PTP/IP hands out frames up to 2.7 s late, 9.6 s on a congested link
  (issue #30). A pan sent within the body's own delay after an unverified one can still settle on
  that pan's landing, which the body makes after the command.

**Allowed values are what you may *write*, not what a property can *report*.** `Evf_AFMode`/`AFMode`
(0xD108) follows the lens's own AF/MF switch and reads `ManualFocus` when it is at MF — a value
absent from its own allowed-value list. Reading that list as "the values this property can hold" is
what made the switch look undetectable. `GetFocusStateAsync` combines the focus mode with lens
presence to answer the question that actually matters:
**can this camera autofocus at all right now** — false on a telescope and false at MF, and in both
cases an AF command answers `OK` and moves nothing.

**Lens presence is `LensStatus` (0xD1A8): 1 with a lens, 0 bare**, on an R6 and a 6D (issue #28,
2026-11-14), read raw and carried as `CanonFocusState.LensPresent`; the name decides only on a body
that does not report it. The name alone fails: an R6 sends a Sigma 35mm F1.4 Art's name as
`00 "35mm"` (a 6D sends `"35mm"`), and a leading 0 is also how both bodies mark the name of a lens
that came off: a 6D keeps the old name behind it, an R6 62 non-text bytes that are not the old name
(2026-11-15). So `GetLensNameAsync` skips one leading 0 only
when the status says a lens is fitted (`CanonLens`, `CanonLensTests`). The focus mode fails too: a
bare mount read `OneShot` on a 6D on 2026-08-03 and `ManualFocus` on a 6D and an R6 on 2026-11-14,
cause not found. Both readings follow a lens change only while events are drained.

**Property reads are typed now.** `CanonPropertyMap` carries a `CanonPropertyType` instead of a dead
`Size` field, and `GetPropertyAsync` refuses a non-scalar rather than answering `OK` with the first
four bytes of a string read as an integer — which is what `OwnerName`, `LensName`, `Artist` and
`Copyright` did before 3.0. Use `GetPropertyStringAsync` / `GetPropertyBytesAsync`; EOS strings are
plain null-terminated ASCII, **not** PTP length-prefixed UTF-16.

## `0x9128` never autofocuses on a 6D, and neither `p2` value changes that

Measured with `FC.SDK.Diagnostics afpress`, `EF50mm f/1.8 STM` at AF, judged on the sharpness of the
delivered CR2 rather than on a response code — which is worthless here, since all four rows answer
`OK` and deliver a ~21 MB frame in 130–310 ms either way.

| row | normalised contrast (round 1 / 2) |
|---|---|
| `blur` — release with no focus command | 0.0598 / 0.0597 |
| **`doaf` — 0x9154 first (the control)** | **0.1135 / 0.1140** |
| `0x9128(3, 0)` — "AF" | 0.0599 / 0.0600 |
| `0x9128(3, 1)` — "MF" | 0.0597 / 0.0598 |

**The controls separate 1.9×, and both `p2` rows sit on `blur` to three significant figures.** So
`p2=1` is *not* the un-wired way to release without autofocus that it was hoped to be: on this body
nothing about the release focuses in the first place, so there is nothing to switch off. It does not
follow that `p2` is meaningless everywhere — only that it has no observable effect here.

**One alternative is still open**: every row above used `p1=3` (half+full in one go), which may simply
leave no time for an AF cycle. A half-press, a pause, then a full press is the discriminating test and
has not been run. Note `0x9128(2, ·)` alone answers `DeviceBusy`, so the full press evidently needs
the half press to precede it.

Getting to a usable measurement took four void runs, and each failure is a method to avoid:

- **A listening test cannot report a negative.** "I heard nothing" and "I missed it" are the same
  transcript. It only became worth anything once the operator independently heard `DriveLens` run,
  which calibrated the ear as a working sensor.
- **A sharpness comparison with no in-focus frame proves nothing.** Four defocused frames scoring
  alike looks exactly like the sought-after null; a measure blind to focus produces it too. Every
  round now carries `blur` and `doaf`, and the rows are declared void unless those two separate.
- **Defocus must not accumulate.** `DriveLens NearLarge` ×6 at the top of every row, never undone,
  walked the lens onto its near mechanical stop by row 2 — after which contrast AF had no gradient to
  climb and all eight frames were equally, maximally blurred.
- **The AF frame is the zoom frame in `Live` mode**, so a pan left over from the zoom measurements
  had AF hunting in the bottom-right corner of the room while answering `OK`. Focused frames went
  112K → 124–138K once it was centred. (This used to add that centring had to happen while
  magnified, because a 1× pan was "discarded". That was arithmetic, never sent: a pan at 1× is
  accepted and moves the magnifier and the AF frame, measured on a 6D and an R6 in issue #21.)
- **Defocus by measured effect, not step count.** A subject at ~80 cm is near an EF50mm's 0.35 m
  minimum, so the near stop barely blurs it — 14 steps plateau at 12% below the focused JPEG size.
  A threshold picked for a scene that did not exist voided every row twice.

## Reading and writing EOS properties

**There is no EOS "get property" operation.** Calling standard PTP `GetDevicePropValue` (0x1015) for a 0xD1xx code
answers `OperationNotSupported` → `EdsError.NotSupported`. Note this is *not* the same as the operation being absent:
a 450D advertises 0x1015 in its supported-operations set and still refuses every vendor code, so its presence in a
device report proves nothing and must not be read as "the property path will work here".
Canon 0x9127 is `RequestDevicePropValue`, *not* a getter — it only asks the camera to emit
the value as an event. Values arrive exclusively as `PropValueChanged` (0xC189) records in the `GetEvent` (0x9116)
stream; the selectable-value lists arrive as `AvailListChanged` (0xC18A). Both feed `CanonPropertyCache`, and
`GetPropertyAsync` answers out of it (requesting a push + draining first if the code has not been seen, then falling
back to 0x1015 for pre-vendor-extension PowerShots). This mirrors EDSDK and libgphoto2 — `ptp_canon_eos_getdevicepropdesc`
is a pure cache lookup.

Consequences worth remembering:

- **The event pump is not optional.** An undrained event queue makes the camera answer `DeviceBusy` to
  `SetDevicePropValueEx`, so `SetPropertyUInt32Async` drains-and-retries on busy, and `TakePictureAsync` drains first.
- **`SetDevicePropValueEx` (0x9110) writes a 12-byte record**, not 8: `[size:u32][propCode:u32][value:u32]`, where
  `size` covers the whole record. Verified against libgphoto2 `ptp_canon_eos_setdevicepropvalue` and the decompiled
  EDSDK (`rev/EDSDK_decompiled.c:65711` bounds-checks `*param_3 > 0xb` before reading `param_3[1]` as the prop code).
  Omitting the size word is what made every property write fail with `DeviceBusy`.
- **Setting a property to the value it already holds returns `DeviceBusy`** on at least CaptureDestination, so writes
  are skipped when the cache already agrees.
- **A body answers `OK` to writes of properties it does not have.** A 450D ACKs `SetDevicePropValueEx` for 0xD13A
  (MirrorUpSetting) — a property it never announces — and does nothing. A write's response code therefore proves
  nothing; `SetPropertyUInt32Async` only mirrors a write into the cache when the camera has previously announced the
  property, otherwise the phantom value answers every later read. This masked the C.Fn fallback for a whole debugging
  session: the "property write" path reported success, so the block write below never even ran.
- **`SaveTo` is not passed through.** EDSDK numbers it Camera=1/Host=2/Both=3; the PTP CaptureDestination property
  (0xD11C) uses Host=4 and takes the card value from the body's own allowed-value list (2 in practice). Sending EDSDK's
  Host=2 selects the *card*. `CanonCaptureDestination` holds the wire values and `SetSaveToAsync` translates.
- **Capturing to the host needs `PCHDDCapacity` (0x911A)** with `(0x0FFFFFFF, 0x1000, 1)`, otherwise `AvailableShots`
  stays at 0 and the body refuses to release. `SetCaptureDestinationAsync` sends it automatically.
- **The destination decides which event announces the image, and both must be handled.** A card-destination frame
  arrives as `ObjectAddedEx` (0xC181/0xC1A7); a host-destination frame as `RequestObjectTransfer` (0xC186/0xC1A9),
  because the body is holding it in RAM for the host to fetch. `CanonCamera.AnnouncesNewImage` covers all four and
  `ObjectAdded` fires for any of them — matching EDSDK's `kEdsObjectEvent_DirItemCreated` /
  `_DirItemRequestTransfer` pair. Listening only for the card family is a silent failure with a nasty tail: the
  exposure happens, no callback fires, and **the un-fetched frame occupies the body until `TransferComplete` (0x9117)
  arrives**. Two of them were enough to make a 450D answer `DeviceBusy` to every later release, drop out of live view
  immediately after entering it, and refuse to finish powering off (the top LCD froze on the remaining-shots count) —
  recoverable only by pulling the battery. Diagnosed for most of a session as a camera that had stopped releasing.
- **`SetRequestOLCInfoGroup` (0x913D, mask 0x1fff)** is required on newer bodies before they report Tv/Av/ISO and AF
  state via `OLCInfoChanged` (0xC1A5).

## The still/movie lever is readable, and costs nothing to ignore

Measured on a 6D with `FC.SDK.Diagnostics movie --tag <position>`, which dumps all 110 announced
properties per lever position so the two can be diffed. Diffing everything rather than guessing which
property reports it is the same method that found the lens AF/MF switch, after reasoning from an
allowed-value list got that one wrong.

- **`Evf_Mode` (0xD1B1) goes 1 → 2**, and **2 is not in its own allowed list of `1,0`**. Third
  independent instance of the rule: *allowed values are what you may write, not what a property can
  report.* A body sets this for itself from a physical lever, so the writable set does not bound it.
- **`0xD1C2` goes 0 → 1**, which EDSDK's own extracted table names `FixedMovie` (0x01000422). Second,
  independent indicator.
- **A still release still works in movie position**: `OK` in 274 ms, a 21.7 MB CR2 delivered. So there
  is nothing to warn about and no code needs to care. That is the whole reason this was worth ten
  minutes: the fear was a release answering `OK` and producing nothing, the shape that cost a session
  for mirror lockup and again for the un-fetched-frame wedge.
- **Record type 9 does NOT appear**, contradicting the note that "9 is movie mode". Live view in movie
  position still delivers image record 1. Record 9 presumably needs actual movie *recording*, which we
  cannot start (`Record`, 0x510, has no PTP pairing in EDSDK's table either). Corrected accordingly.
- Movie position also narrows `Tv` (52 values down to 22) and `ISOSpeed`, moves `MeteringMode` 4 → 5,
  and empties `AFMode`'s allowed list. All consequences of the lever rather than indicators of it.
  (This used to add that the lever changes the C.Fn block at 0xD1A0 from 156 to 188 bytes. A 6D sends
  only the C.Fn group its menu last showed, and 188 bytes is its group 3, so that was most likely the
  body showing another group; see `docs/canon-custom-functions.md`.)

## Mirror-lockup capture, and why its cleanup is the caller's job

`TakePictureWithMirrorLockupAsync` does the verified 6D recipe: arm `0xD13A`, select a self-timer
drive off the body's **own allowed list**, release, restore. Verified with `FC.SDK.Diagnostics
mlushot`: 21.9 MB CR2 in ~2.5 s with the lockup marker present.

- **Mirror lockup armed in a single-shot drive gets no picture at all.** A 6D's armed release only
  RAISES the mirror; the body waits for a second press and drops the mirror again 30 s later (measured
  2026-09-30 through TianWen: a power-cycled body armed at connect, its drive read back as single shot,
  announced no object in 30 s, twice, where this helper delivered 14 frames of 14). This note used to
  say the opposite, that the body "just shoots"; the likeliest reading is that the arm had not taken,
  since a body can acknowledge a write and keep its setting. `TakePictureAsync` warns when it is asked
  to release in that state. Lockup exposes in a self-timer drive, where the body's firmware owns raise
  → settle → expose. The settle is therefore whatever the body offers and cannot be chosen; `0x9128`'s
  second parameter was the standing hope for an arbitrary delay and turned out to do nothing at all here.
- **The restore has to happen after the caller fetches the image**, and this is the non-obvious part.
  Restoring immediately failed on hardware for *both* settings, while the identical write seconds later
  succeeded first time. `TakePictureAsync` returns when the release finishes, which is before the image
  arrives, and a frame awaiting `TransferComplete` keeps the body refusing property writes. So the
  helper does a best effort, records the remainder on `PendingMirrorLockupRestore`, and the caller
  applies it with `ApplyPendingMirrorLockupRestoreAsync` once they have the frame. Skip that and the
  body is left on a self-timer, delaying every later exposure in a way that reads as a camera fault.
- **`0x15` is an OLC group *mask*, not a flag**, so test containment rather than equality. Runs have
  reported `0x15` and `0x17`; the latter carries every bit of the former, and an equality check called
  it absent. That also caps what the marker proves: it earns its meaning from having once been
  corroborated by an audible mirror and a viewfinder black for a whole countdown, not from the number.

## A press left held keeps the body busy, and closing the session does not let go of it

Every press `0x9128` makes is let go of with `0x9129`, whatever answered after it (`ShutterPresses`, one
rule for `TakePictureAsync` and `BulbStartAsync`). Both used to return early on an error with the half
press still held: a bulb start refused with the mode dial off B (`NotSupported`) and a release whose
transport failed mid-press each left a 6D answering `DeviceBusy` to every write, across reconnects,
until a power cycle. Measured 2026-09-30: an ISO write refused busy, one `ReleaseShutterAsync`, the
same write taken. Letting go with nothing held is answered OK, so a caller that opens a session on a
body an earlier session may have left pressed can simply let go first.

Two more facts from the same bench, a 6D over WPD: a body set to RAW+JPEG announces two objects a shot
(the raw first, then the JPEG), and a host-destination frame of either kind is held until
`TransferCompleteAsync`, so a caller has to release every handle `ObjectAdded` hands it, not only the one
it downloads (eight unreleased JPEGs stopped the body releasing); and `GetObjectFileNameAsync`
(`0x9103`) answers `InternalError` there, so an object's kind has to be read off its bytes.

## Canon PTP opcodes reference

| Opcode | Name | Data phase |
|--------|------|-----------|
| 0x1002 | OpenSession | none |
| 0x1003 | CloseSession | none |
| 0x910F | RemoteRelease | none — single-shot release on bodies without 0x9128/0x9129 |
| 0x9110 | SetDevicePropValueEx | write: [size:u32][propcode:u32][value:u32] — size covers the record (12 for a scalar) |
| 0x9114 | SetRemoteMode | none, param=1 (EOS M / newer PowerShots want 0x15 — not implemented; an EOS R6 over WiFi takes 1) |
| 0x9115 | SetEventMode | none, param=1 |
| 0x9116 | GetEvent | read: event record list |
| 0x9117 | TransferComplete | none, param=objectHandle |
| 0x911A | PCHDDCapacity | none, params=(freeClusters, bytesPerSector, reset) |
| 0x911B / 0x911C | SetUILock / ResetUILock | none |
| 0x911D | KeepDeviceOn | none |
| 0x9125 | BulbStart | none |
| 0x9126 | BulbEnd | none |
| 0x9127 | RequestDevicePropValue | none, param=propcode — a *request to emit*, NOT a getter |
| 0x9128 | RemoteReleaseOn | none, **two** params per libgphoto2: p1 = 1 half-press / 2 full-press / 3 half+full in one go, p2 = 0 AF / 1 MF. p1 is measured on a 6D; **p2 has no effect there** — see below. We send only p1 |
| 0x9129 | RemoteReleaseOff | none, param=0x01(AF)/0x02(shutter) |
| 0x9130 | ResetMirrorLockupState | none |
| 0x913D | SetRequestOLCInfoGroup | none, param=group mask (0x1fff = all) |
| 0x9104 | GetObject | read: file data |
| 0x9151 | InitiateViewfinder | none |
| 0x9152 | TerminateViewfinder | none |
| 0x9153 | GetViewfinderData | read: JPEG frame (~160KB), **params=(0x00200000, 0, 0)** — the first is the max payload size. An empty param list is accepted and answers OK forever with a zero-length frame; see `docs/wpd-ioctl-wire-format.md` |
| 0x9160 | AfCancel | none |

Seen on the wire from EDSDK but not yet identified: 0x100A, 0x100E, 0x9101, 0x9102, 0x9103,
0x9107, 0x9109.

## Canon PTP property codes

All PTP property codes MUST be verified against [libgphoto2 ptp.h](https://github.com/gphoto/libgphoto2/blob/master/camlibs/ptp2/ptp.h) (`PTP_DPC_CANON_EOS_*` defines) before adding to `CanonPropertyMap`. Do not guess codes from EDSDK property IDs — the mapping is not sequential and many codes are unintuitive (e.g. 0xD14B is GPSLogCtrl, not NoiseReduction; 0xD1C1 is AloMode, not MirrorUpSetting).

| PTP code | EdsPropertyId | Description |
|----------|--------------|-------------|
| 0xD101 | Av | Aperture |
| 0xD102 | Tv | Shutter speed |
| 0xD103 | ISOSpeed | ISO |
| 0xD105 | AEMode | Shooting mode |
| 0xD111 | BatteryLevel | libgphoto2 `BatteryPower`: a level, not a percentage — 0 low, 1 50%, 2 100%, 4 75%, 5 25% (`CanonBattery`) |
| 0xD114 | AutoPowerOffSetting | Auto power-off timeout |
| 0xD11C | SaveTo | Capture destination |
| 0xD120 | ImageQuality | libgphoto2 `ImageFormat`: a structure, read it with `GetImageFormatAsync` (`CanonImageFormat`). 0xD121/0xD122 (`ImageFormatCF`/`SD`) carry the same layout |
| 0xD138 | *(unmapped)* | libgphoto2 `AEModeDial`: the physical mode dial. EOS R6: Tv 1, Av 2, M 3, B 4, C1 7. Read it with `GetRawPropertyAsync`; `AEModeSelect` is not mapped to it because the pairing is inferred, not extracted |
| 0xD21C | *(unmapped)* | libgphoto2 `BatteryInfoEx` (not `BatteryInfo`, 0xD1A6): `[count][percent]…`, behind `BatteryLevelPercent` on EOS bodies; the last measurement, not a live figure |
| 0xD1A6 | *(unmapped)* | libgphoto2 `BatteryInfo`: `[size][percent]`, 8 zero bytes, the battery model. **Reading it makes an R6 measure** and re-send 0xD21C; `ReadBatteryLevelPercentAsync` reads it (#57) |
| 0xD13A | MirrorUpSetting | MLU on/off |
| 0xD178 | NoiseReduction | High ISO NR |
| 0xD1AB | TempStatus | Sensor/body temperature |
| 0xD1AC | *(unmapped)* | libgphoto2 `ShutterCounter`; read with `GetShutterCountAsync`. A 6D reports it only in its session-open dump: no update after a release, and a fresh 0x9127 request after a shot brings nothing either (two shots, 2026-11-07), so the figure is the count at connect. An EOS R6 refuses it even when requested. `0xD167` `ShutterReleaseCounter` is no counter on an R6: it stayed `0x10` across shots |
| 0xD1B0 | Evf_OutputDevice | Live view output |
| 0xD1B2 | Evf_DepthOfFieldPreview | DoF preview in LV |
| 0xD1BF | MirrorLockUpState | MLU state |

Long exposure noise reduction has NO direct PTP property on Canon — it is always a Custom Function. Use the `CanonCustomFunctionBlock` API.

### Custom Function block, verified on a 450D

Full write-up in **`docs/canon-custom-functions.md`**: the wire layout confirmed against both a real
450D dump and Canon's own manuals, and why EDSDK is no help for per-model ids (its C.Fn writer takes
the id from its *caller* and linearly searches the block — there is no per-model table in the DLL,
and the whole 0xD180–0xD1A0 range is absent from EDSDK's own property table).

- **Reads and writes both work** via 0xD1A0 (`CustomFuncEx`): the write is 0x9110 with the whole modified block as
  payload (`[8+total_size][0xD1A0][block]`), same as EDSDK. No UILock needed.
- **The group header is three words** — `[group_id][group_size][entry_count]`, entries at `+12`.
  `group_size` excludes its own word and only balances under this reading. EDSDK's writer appears to
  use two words, but it walks an already-parsed in-memory form, not the wire block.
- **Which settings live here is per-model AND per-setting.** From the manuals: a 450D keeps long-exposure
  NR, high-ISO NR and mirror lockup as C.Fn; a 6D has all three as ordinary properties; a 200D II has
  the NR pair as properties but mirror lockup still as C.Fn-5. Do not assume they move together.
- **Extending to a new body needs a measurement, not a dump.** On a 450D group order and entry order
  match the camera's own C.Fn menu (verified item-for-item), so a dump plus menu numbers was enough.
  **Not on an EOS R6** (corrected 2026-11-17). A 6D's groups and entries follow its menu too, but it
  sends menu I, II, III as wire groups 1, 3, 4; an EOS R6 mixes menu groups inside one wire group
  and lists entries in ascending id order. Both send one group at a time. Map a body by changing each item on it with `FC.SDK.Diagnostics watch`
  or `cfnwalk` running, as the R6 table in `CanonCustomFunctionCatalog` was.
- **An R6 stores both increment items in `0x0101`**, holding whichever was set last (0 = 1/3, 1 = 1/2,
  2 = 1-stop), so the block cannot report both; the Tv and ISO allowed lists can, until
  something writes `0x0101`: a write moves the Av/Tv lists to the written step while the body can stay
  where it was (written 1 from 1/3: half-stop lists, a dial still stepping in thirds, 2026-11-17).
  Do not write it. Eleven R6 items take a
  C.Fn write the body's menu then shows, `0x0711` (release without a lens) among them; `0x0706` and
  `0x0106` refuse every write tried. The two ranges take writes too, but only values on the menu's
  own scale display: the menu offers whole stops only, at either increment, and a third-stop limit
  was stored and drawn as nonsense. Its range items
  (`0x010C`, `0x010D`) are words of APEX × 768, and `0x0106` holds the bracketed-shot count itself.
- **Verify writes with a fresh read-back** (request 0xD1A0 → drain, bypassing the cache) after a ~2.5 s window —
  a response code alone proves nothing on a body that also ACKs phantom property writes. `SetMirrorLockupAsync`
  returns `OperationRefused` when the camera kept its old value.
- **Mirror lockup on the 450D is C.Fn 0x060F** (no 0xD13A/0xD1BF properties). The mapping is per-body:
  `CanonCustomFunctionId.MirrorLockupIdFor(model)` — never guess ids for unverified bodies.
- **High-ISO NR on the 450D is C.Fn 0x0202** (no 0xD178 property), and it is two-state Off/On rather than the
  four-level `EdsHighIsoNR` scheme. The SDK translates by meaning: Off ↔ `Disable`, On ↔ `Standard`.
- **A 450D silently ignores RemoteRelease (0x910F) while MLU is enabled**: the command answers OK, no mirror moves,
  no event is emitted, no exposure ever arrives. Re-confirmed 2026-08-02 on clean evidence (battery level 1, body
  demonstrably still exposing minutes earlier): the discard is recognisable by timing — 0x910F returns in ~20 ms
  against the ~2.1 s a real release sequence takes. Also discarded in 2-s self-timer drive (the manual's own
  MLU workaround for the physical button — it does NOT extend to PTP releases) and on a double press. The viewer
  warns instead of pretending a second press will expose. MLU state on such bodies is Enable/Disable derived from
  the setting; there is no way to know the mirror's actual position.
- **Remote bulb WORKS on a 450D — verified end to end.** `EdsTv.Bulb` is **0x0C** (0x04 is the old
  PowerShot-protocol value); it is the 53rd entry in the body's own allowed list and an ordinary property write
  flips the top LCD to buLb. Bare `BulbStart`/`BulbEnd` (0x9125/0x9126) then delivered a real exposure whose own
  EXIF read 4.0 s — exactly the start→end interval. No UILock needed. What made bulb look unsupported for a whole
  session: `BulbStartAsync` unconditionally sent an AF prelude via 0x9128, which this body does not have, so the
  wrapper failed with NotSupported *before 0x9125 was ever sent*. The prelude is now gated on 0x9128 support.
- **MLU discards bulb too, and no two-command sequence gets around it.** Settled on a *fully charged* battery
  (level 2) with `rev/MluMatrix`, six sequences bracketed by controls that both delivered 11.2 MB CR2s minutes
  either side:

  | | MLU armed | MLU off (control) |
  |---|---|---|
  | `0x910F` | nothing | 11.2 MB |
  | `0x910F`, 3 s, `0x910F` (the two-press analogue) | nothing | — |
  | `BulbStart`, 1 s, `0x910F`, 4 s, `BulbEnd` | nothing | — |
  | `0x910F`, 2 s, `BulbStart`, 4 s, `BulbEnd` | nothing | — |
  | `BulbStart`, 2 s, `BulbStart`, 4 s, `BulbEnd` | nothing | — |
  | `BulbStart`, 4 s, `BulbEnd`, 1.5 s, `0x910F` | nothing | — |
  | self-timer drive `0x10` (2 s) | nothing | **11.2 MB** |
  | self-timer drive `0x07` (10 s) | nothing | **11.2 MB ×6 burst** |
  | self-timer drive `0x11` (unnamed) | nothing | **11.2 MB** |
  | `BulbStart`, 3 s, `BulbEnd` | — | 11.2 MB |

  **A 6D is the opposite case, and it needs a self-timer.** Where a 450D discards, a 6D honours mirror
  lockup over PTP — but *only* in a self-timer drive mode, which supplies the settle. In `Single`
  drive the same body simply shoots: an armed release delivers a frame in 0.4 s, and two presses give
  two frames rather than raise-then-expose. So **mirror lockup + self-timer is the working recipe, and
  mirror lockup alone is silently ignored** — the worse failure of the two, since the caller gets a
  frame and believes they had lockup. Working recipe, measured:

  | 6D drive | `EdsDriveMode` name | real settle | lockup engages? |
  |---|---|---|---|
  | `0x10` | `Timer_2sec_RemoteControl` | **10.3 s** | yes |
  | `0x11` | *unnamed by the enum* | **2.9 s** | yes |

  **The enum's names are simply wrong here** — `0x10` is the ten-second timer and the unnamed `0x11`
  is the two-second one. `0x11` is therefore the one to use: native firmware sequencing (the body
  owns raise → settle → expose, so a dead host cannot strand the mirror up) with ~2 s of dead time.

  **`OLCInfoChanged = 0x15` at +0.2 s is the lockup marker**, and it is the only thing that
  distinguishes the two cases — delivered files, frame sizes, `0xD1BF`, and total timing are all
  identical. With lockup off the same slot carries `0x10`→`0xD`. Reproduced on both drive modes, so
  it is independent of timer length. Corroborated three ways on `0x10`: the marker, an audible mirror
  at T+0, and a **viewfinder that stayed black for the entire countdown** — that last one is the
  cheapest conclusive probe and should be the first one reached for next time. Note `0x15` is an OLC
  group mask, not a documented mirror flag; it earns its meaning from the visual confirmation.

  This is the mechanism behind NINA's "mirror lockup delay", except NINA's delay is user-configurable
  and this one is whatever the body's timer is. It cannot be otherwise: 0x9128's second parameter was
  the standing hope for an arbitrary settle, and libgphoto2 documents it as AF/MF, not a delay. There is
  no known way to ask an EOS for a settle of one's choosing over PTP.

  **The SDK now refuses rather than relaying the camera's empty ACK.** `TakePictureAsync` and
  `BulbStartAsync` answer `OperationRefused` in 0 ms — before anything reaches the wire — when mirror
  lockup is armed and `CanonCamera.SupportsMirrorLockupCapture` is false. That flag is inferred from
  **where the body keeps the setting**: a Custom Function means no mirror-lockup capture over PTP, the
  real `0xD13A` property means it is fine. Both bodies measured agree, and NINA draws the same line
  with the same advice ("turn MLU off under the camera's Custom Function menu"), which is independent
  corroboration from an EDSDK client. The inference is over n=2, so the property has a setter to
  overrule it, and an un-probed camera is assumed capable — refusing on no evidence would be worse
  than the bug it replaces.

  **The self-timer rows have their own controls and need them.** "Nothing with MLU on" would prove
  nothing if the body simply ignored self-timer drive on a PTP release — so each was re-run with
  lockup off, and all three delivered. The timer genuinely self-releases over PTP; only lockup stops
  it. Two incidental findings from those controls: drive `0x07` fires a **six-shot burst**, not one
  frame (enough un-fetched frames to wedge the body — see the capture-destination note above), and
  `0x910F` blocks ~5 s in timer modes regardless of the countdown length, so its duration is not a
  countdown measurement. Take drive values off the body's own allowed list, never from
  `EdsDriveMode`: a 450D offers `0x11`, which that enum does not name.

  The physical body needs two shutter presses in MLU — raise, then expose — so every row is some way of spelling
  that over PTP, including a release *inside* an open bulb window. **All six are discarded**, and the mechanism is
  visible rather than inferred: with MLU off `BulbStart` immediately emits `BulbExposureTime` ticks (0,1,2,3…);
  with MLU on it emits none at all, so the exposure never begins — the body is not starting-and-failing, it is
  refusing at the door. Each test was preceded by a 35 s settle, because a 450D drops a raised mirror by itself
  after ~30 s and without the gap one test's "first press" is really the previous one's second. **Every remote
  release path is firmware-discarded while C.Fn mirror lockup is armed on this body**; the viewer warns rather
  than pretending a second press will expose.
- **A silent command is not evidence until something mechanical is shown to work in the same minutes.** This body
  has now twice produced a whole session of confident wrong conclusions from ACKs alone. Live view start is the
  loudest cheap vitality probe (mirror flip + real frames); a control exposure either side of a negative result is
  better. Battery level in particular proves nothing on its own — level 0 streamed live view and delivered bulb
  exposures, and the level-0 MLU results reproduced exactly at level 2.

## Live view output is a bit mask, and its value at rest differs by body

`Evf_OutputDevice` (0xD1B0) reads **0 on a 6D at rest and 1 (`TFT`) on an R6**, so no fixed value is
right for both (issue #21, measured by its reporter on both bodies over WPD raw ioctl). Since 3.3:

- **`StartLiveViewAsync()` writes `current | PC`.** A 6D gets PC alone, as before. An R6 gets
  `TFT | PC`, because with PC alone it ignores its wired remote and its own dial and buttons, at no
  gain in frame rate. `StartLiveViewAsync(EdsEvfOutputDevice)` writes exactly what it is given.
- **`StopLiveViewAsync()` writes back what the start read.** It used to write `TFT` always, which
  left a 6D with live view running on its own screen. `TFT` remains the fallback for a body found
  already sending to the host (an earlier session's leftover), and a stop with no start behind it on
  a body not sending to the host writes nothing.
- **A 6D announces a change twice, `0x80000002` then `2`.** The top bit looks like a transition flag;
  `CanonEvfOutput` masks it off before using a reading. `PropertyChanged` still passes it through.

The arithmetic is in `CanonEvfOutput` and pinned by `EvfOutputTests`. **Measured on a 6D**
(2026-11-12, WPD raw ioctl, `FC.SDK.Diagnostics evfout`, every reading past the cache):

| 6D, at rest `0` | during | real frames in 3 s | after stop |
|---|---|---|---|
| `StartLiveViewAsync()` | `2` | 56 | `0` |
| `StartLiveViewAsync(PC)` | `2` | 60 | `0` |
| `StartLiveViewAsync(TFT \| PC)` | `3` | 58 | `0` |
| two starts, one stop | | | `0` |
| found on `2`, then start and stop | | | `1`, the `TFT` fallback |

So the stop restores, the body's display in the mask costs no frame rate here either, and a 6D
found on PC alone does end with live view on its own screen. Its allowed list for 0xD1B0 is every
value `0x0` to `0xB`, so the list cannot tell a body that rests at 0 from one that rests at 1.
**A 6D's shutter button is dead on PC alone too** (2026-11-12, one run of
`scripts/evf-output.camscript` in the viewer, operator at the body, lens at MF):

| 6D state | body shutter press | rear screen shows live view |
|---|---|---|
| live view off (control) | exposed, RAW+JPEG | |
| live view, `PC` | **nothing in 10 s** | no |
| live view, `TFT \| PC` | exposed, RAW+JPEG | yes |

So the R6 finding in issue #21 is not a mirrorless quirk: a body whose display is out of the mask
does not answer its own release. `StartLiveViewAsync()` still gives a 6D `PC` alone, because it
reads 0 at rest and the rule is "what it shows now, plus the host"; a caller who needs the body's
button during live view must ask for `TFT | PC`. That is n=1 with a control either side, and the
default has not been changed on it. An earlier run saw a stop fail to restore after a body press
at `TFT | PC`; it did not recur here (the stop put back 0) and the likeliest cause was a button
still held.

**An R6 answers the same way**, measured with the same script (firmware 1.7.0): on 2026-11-13 in
the viewer over WPD COM, once with the shutter button and once with the wired remote (issue #21),
and on 2026-11-18 from the console over WPD raw ioctl with the shutter button (issue #46). The
remote run and the 2026-11-18 run reworded only its prompts, for the remote and for a body whose own
screen shows the scene at rest:

| R6, at rest `1` | reads | shutter button (2 runs) | wired remote (1 run) | rear screen shows live view |
|---|---|---|---|---|
| live view off (control) | `1` | released | released | |
| live view, `PC` | `2` | **nothing in 10 s** | **nothing in 10 s** | no |
| live view, `TFT \| PC` | `3` | released | released | yes |

Every stop put back `1`, after a press at `TFT | PC` too. A default start writes the same `3` as
`TFT | PC`; no press was tried during one.

**Both outputs are reachable from every front end.** A script writes `start-liveview` for the
default or `start-liveview EvfOutputDevice.TFT | EvfOutputDevice.PC` (any mask) for an explicit one.
The viewer's Live view section has a "Keep camera screen + buttons" checkbox, off by default like
the SDK; it decides what the next Start live view asks for and does nothing to one already running,
since the mask is written at the start.

**The viewer must stop live view before it closes the session.** Closing its window during live view
used to stop only its own loop, and left a 6D on `PC` alone; the next session then read 2 as the
value at rest and its stop fell back to `TFT`. `TearDownAsync` now calls `StopLiveViewAsync` first,
bounded to 5 s. Written after it happened; the fix itself has not been re-run on a body.

**A camera pulled during live view comes back with another value at rest.** A 6D whose hub was pulled mid-stream
(2026-12-24, once) read 1 (`TFT`) in the next session, where that body rests at 0. The next start takes that for the value
at rest, so its stop puts 1 back. It needed no power cycle: 96 real frames in 5 s, and a write of 0 stayed.

`evfout` reads the property past the cache at rest, during and after each of three starts (default,
PC alone, `TFT | PC`), counts real frames, and covers two starts with one stop and a body found on PC
alone. With `--shoot` it also asks the operator to press the shutter button on the body in each
state, behind a live-view-off control, which costs four actuations. That press test is the open
question on a 6D: whether PC alone silences its controls as it does an R6's was never measured.

## EOS R6 over WPD, verified 2026-11-05/06

Measured with FC.SDK alone (EOS Utility and EDSDK closed), `ConnectWpdAutoAsync` → raw ioctl, by changing a setting on
the body and diffing `DumpPropertiesAsync` / `GetRawPropertyBytesAsync` before and after.

- **`OpenSessionAsync` is not optional after `ConnectWpdAutoAsync`.** Without it the body answers nothing useful and
  nothing fails: zero operations, empty model, empty properties. After it: 161 operations, "Canon EOS R6", 146
  properties.
- **A menu open on the body's screen shrinks the property set to four**, and the image-quality codes answer
  `DevicePropNotSupported` until it closes. A transient state, not a missing property; worth retrying rather than
  caching as absent.
- **The cache only grows.** After turning the dial M → Av → M, codes that appeared in Av (0xD146, and the allowed list
  of `ExposureCompensation` 0xD104) are still there in M. A property the body stops announcing keeps its last value.
- **Image quality is a structure** (0xD120–0xD122, same bytes in all three whatever the two card slots say), decoded
  by `CanonImageFormat` and pinned in `ImageFormatTests`. HEIF (with HDR PQ on) is type 8, which libgphoto2 does not
  list. Some readings carry trailing bytes after the last entry.
- **Battery**: 0x5001 is refused; `BatteryInfoEx` (0xD21C) carries the percentage of the body's last measurement,
  which matches its "Battery info" menu (8, 94 and 96 % checked, LP-E6N and LP-E6NH) when fresh. **It is not fresh
  for long**: the body measures when something reads `BatteryInfo` (0xD1A6) and not otherwise, so 0xD21C stood at 99 %
  for 65 minutes of live view while the battery went to 67, and a 0x9127 request, AF, a capture or a new session did
  not move it (issue #57, firmware 1.9.0). A read of 0xD1A6 is a read with a side effect, so only
  `ReadBatteryLevelPercentAsync` does it; `BatteryLevelPercent` stays the last known figure. And `BatteryPower` (0xD111) steps 2 → 4 → 1 → 5 → 0 as bars go
  from four to one and then low — libgphoto2's 100/75/50/25/low. That is why `CanonDeviceReport` no longer calls
  level 1 "nearly flat". See `CanonBattery`. **A 6D is the other way round**: no 0xD21C (nor 0xD1A6), and 0x5001
  answers a coarse 100 while the menu shows 88 %, so `BatteryLevelPercent` prefers 0xD21C when a body has both. A 6D's
  0x5001 asked for again mid-session is fresh (100 to 75 after 38 minutes of live view, #57), which is what
  `ReadBatteryLevelPercentAsync` does on a body without 0xD1A6.
- **Pulling the cable is invisible to the cache.** A property read still answers OK from it; the first real
  transaction (`GetEvent`, `DumpPropertiesAsync`) throws `IOException` "WPD ioctl failed with Win32 error 995", and
  the body leaves `EnumerateWpdCameras` within 5 s. The event pump now stops on that exception and raises
  `ConnectionLost` (it used to swallow it and keep failing). Raw ioctl, PTP/IP and USB throw `IOException` and so
  raise it; **WPD COM does not** (`ConnectWpd`, or an auto-connect that fell back): `PtpSession` turns the
  `COMException` into `GeneralError` and the pump keeps polling. Typed transport failures are #20. Plugging back in, a
  new connection and `OpenSessionAsync` work without power-cycling the body.
- **`PropertyChanged` named nothing.** It cast the record's PTP code to `EdsPropertyId`, so an ISO change arrived as
  `(EdsPropertyId)0xD103` and never matched `ISOSpeed`. It now carries `PtpCode` and the mapped id.
- **Re-checked on a 6D** with the same harness (2026-11-06): image quality decodes across fifteen settings including
  mRAW, sRAW and JPEG S3, `PropertyChanged` names `ISOSpeed` and `Tv`, 90 s of live view (1254 frames) with the pump
  running raised no `ConnectionLost`, and pulling the cable raised it once.
- Also confirmed here: `GetObjectFileNameAsync` answers `InternalError` (as on the 6D; read the kind off the bytes),
  `MirrorUpSetting` answers `DevicePropNotSupported` (a mirrorless body), live view gives ~75 KB frames with the 5×
  and 10× zoom and `DriveLens`, and a host-destination frame downloads through `ObjectAdded` in ~15 ms.

## WPD transport internals

The `WpdPtpTransport` uses three WPD MTP extension commands (by PID in the `{4d545058-...}` GUID):
- PID 12: Execute without data phase
- PID 13 → 15 → 17: Execute with data-to-read (initiate → read → end)
- PID 14 → 16 → 17: Execute with data-to-write (initiate → write → end)

COM objects created via `CoCreateInstance` P/Invoke + `StrategyBasedComWrappers`. All interfaces use `[GeneratedComInterface]` for AOT compatibility. No `dynamic`, no reflection.

### Critical WPD requirement: always include operation params

The WPD MTP driver **requires** `WPD_PROPERTY_MTP_EXT_OPERATION_PARAMS` (an `IPortableDevicePropVariantCollection`) to be present in the command property bag for ALL MTP extension commands, **even when there are no PTP parameters**. Without the empty collection, vendor data-READ commands (GetEvent 0x9116, GetObject 0x9104, etc.) fail with `ELEMENT_NOT_FOUND (0x80070490)`. Vendor no-data and data-WRITE are unaffected.

This was discovered by tracing `PortableDeviceApi.dll!SendCommand` and comparing EDSDK's property bags to ours. EDSDK always includes an empty `IPortableDevicePropVariantCollection` for the params property. No registry changes, no special drivers, no special client info needed — just the empty collection.

In `SetOperationParams`, the collection is always created and attached regardless of whether `params` is empty.

### Below the COM API: the raw ioctl path (`WpdIoctlPtpTransport`)

EDSDK does not use the WPD COM API at all — it opens the same device-interface path with
`CreateFileW` and drives the MTP driver with `DeviceIoControl`. **FC.SDK now does this too**, as a
sibling transport: `CanonCamera.ConnectWpdIoctl(deviceId)` next to `ConnectWpd(deviceId)`. Two docs
cover the reverse engineering behind it:

- **`docs/canon-windows-transports.md`** — how EDSDK reaches the body (measured), the two
  ioctl codes, the async I/O shape, and the six dead hypotheses behind the current per-frame
  device-object fix in `ExecuteViewfinderRead`.
- **`docs/wpd-ioctl-wire-format.md`** — the ioctl buffer format, decoded. It is *not* a Canon
  format: it is Microsoft's own undocumented WPD property-bag serialization (a recursive
  PROPVARIANT using real OLE VARTYPEs), confirmed by diffing our own COM traffic against EDSDK's
  ioctls for identical calls. Every PROPERTYKEY involved is already a constant in `WpdInterop.cs`.

How it is put together:

- **`WpdPropertyBag.cs`** — the encoder/decoder. `WpdBagWriter` builds a request into a caller-owned
  array (so the transport keeps one buffer per session rather than allocating per command);
  `WpdBagReader` is a ref struct that *seeks* one key rather than materialising a dictionary, so a
  frame's payload is copied exactly once out of the driver's own bytes. `WpdCommands` builds the six
  commands. `WpdPropertyBagTests` pins all of this **byte-exact against `rev/RawIoctlPoc`**, which was
  itself verified against captured EDSDK traffic — that reference is the only thing standing between
  this encoder and silent drift, since the driver's sole feedback is a failed command.
- **`WpdIoctlDevice.cs`** — the handle. Bound to the thread pool's I/O completion port, so a pending
  ioctl parks no thread; the COM path cannot do this, which is why `CommandGate` exists at all. Both
  ioctl codes are documented constants (`PortableDevice.h`), and which one a command takes is decided
  by the driver's own command-access map — that is why the client-info handshake uses the READ code
  and everything else uses READ/WRITE.
- **`IMtpExtTransport`** — the seam. `PtpSession` routes to the three phases through this interface
  instead of naming a concrete transport, so COM and ioctl are interchangeable and never mixed.

**Do not cross the streams.** A session commits to one transport for its whole life. Each opens the
device independently and the camera holds one PTP session, so these are alternatives, not layers.

`CanonCamera.ConnectWpdAutoAsync` picks between them, and picks **once** — before `OpenSession`, the
last moment at which the two are interchangeable. After that, state is spread across the transaction
counter, the camera's own session and remote-mode flags, and any open transfer context (which
belongs to the handle and dies with it), so failing over would reconnect into a body that still
believes it is mid-transfer with a client that has gone. That is a deliberate reconnect, not a
fallback, and it does not belong inside a transport.

The probe is a real `GetDeviceInfo` (0x1001) read, not the connect handshake — `ConnectAsync` only
opens a handle and introduces the client, exercising none of the property-bag encoding this
transport hand-rolls, so the failure most worth guarding against would sail straight past it. 0x1001
runs initiate → read → end and is legal outside a session, so a failed probe costs nothing.
**Verified on a 450D: it answers 0x1001 with no session open.** A fallback is logged at warning
level, left on `CanonCamera.TransportFallbackReason`, and printed in the device report — silence
would produce bug reports about live-view memory from people who do not know they are on COM.

What the ioctl path is actually worth, measured on a 450D, 300 frames each through the same sample:

| | COM | raw ioctl |
|---|---|---|
| Real frames | 300 (20.2 fps) | 300 (20.3 fps) |
| Private working set | 73–119 MiB | 38–47 MiB |

**Throughput is identical** — the body is the limiter, and roughly half of all polls answer
`ObjectNotReady` on both. An earlier note here claimed 11.4 fps against ~5; that did not survive
driving both paths through one harness, and the memory figure is the honest headline. It comes from
`ExecuteViewfinderRead` having to create, open, close and release a whole `IWpdDevice` **per frame**,
because an unfinished transfer poisons a COM device object while `END_DATA_TRANSFER` never returns.
Neither happens over raw ioctl — the same end phase completes in 0–22 ms — so the poisoning is a
COM-layer artifact, not a `wpdmtp.sys` one.

Not a superset: the WPD **Content API** (`EnumerateWpdObjects`, `DownloadWpdObjectAsync`,
`RegisterWpdObjectAddedCallback`) is COM interfaces rather than MTP extension commands and has no
equivalent below the COM layer. `CanonCamera.SupportsWpdContentApi` reports this; the PTP equivalents
(`DownloadAsync`, `GetObjectFileNameAsync`, `ObjectAdded`) work on every transport. Still untested:
whether any of this generalises beyond a DIGIC III 450D.

## Diagnostic viewer (`src/FC.SDK.Viewer`)

`dotnet run --project src/FC.SDK.Viewer [output-directory]` — an SDL3 + Vulkan GUI (sibling
`../SdlVulkan.Renderer` + `../DIR.Lib`) that exposes every mapped control, every action, and the raw
event-stream property cache side by side, and writes a timestamped log of every PTP exchange to
`<output-directory>/fc-viewer-*.log`. That log is what to ask a bug reporter for.

- **The capture preview decodes the real file, not the embedded thumbnail.** A camera thumbnail is a
  few hundred pixels and exists to prove the frame happened. After download, `QueueFullPreview`
  renders the CR2/CR3 through `FC.SDK.Raw` (bilinear — AHD's edge quality is invisible once
  subsampled to a pane, and costs 2–5× the time) and replaces it, subsampling to 1600 px.
  Deliberately **not** on the `Enqueue` gate: a 450D frame takes ~2.3 s to decode and that would
  stall live view and event draining behind work needing nothing from the camera. The pane label
  says which preview is showing, because "why is my capture soft" has one answer worth checking
  first.
- **A HEIF capture (`.hif`/`.heic`, Canon HDR PQ) stays float to the GPU.** `HeifPreview` decodes the
  file's own largest thumbnail item (1620x1080 on an R7) and nothing more: the pane has no zoom, and a
  full R7 decode is ~517 MB of floats to gain 1740x1160. The full image is the fallback only for a HEIF
  with no readable thumbnail item, box-averaged in linear light by a whole factor rounded down. Either
  is an `HdrRaster` (1.0 = 203 cd/m2, BT.2020 passed through) drawn with
  `DrawHdrImage`: scRGB on an HDR display, tone-mapped to the image's own measured peak on an SDR
  one. JPEG/CR2/CR3 and live view keep the 8-bit `Raster` path untouched. The context is created
  `hdr: true`, which costs an SDR display nothing (the context is then the plain SDR one);
  `FC_VIEWER_HDR=0` declines it. `--open <file>` shows any capture from disk with no camera, which is
  how this is checked. **The inspector's screenshot cannot show an HDR image**: on an scRGB window it
  reads the 8-bit layer, where the image's rectangle is a transparent hole (it looks white). Judge
  HDR on the panel; `FC_VIEWER_HDR=0` gives a capturable tone-mapped control.
- **The cameras on USB list themselves** (`WatchUsb`); a scan is for Wi-Fi, for macOS, and for what the
  watch does not list. Both change `ViewerState.Cameras` from threads of their own while
  the render thread draws it, so it is an immutable `CameraChoices` swapped whole. A camera on USB has a
  place, one that leaves empties its place, and the next to arrive takes it: unplugging a camera and
  plugging one in again moves no other row, while a second camera beside it adds one. The selection is a
  camera, not an index (`CameraChoicesTests`). When the connected camera leaves, its connection is
  closed, because over WPD COM the viewer went on showing it as connected.
- **An exposure is tracked separately from `BusyOperation`.** `TakePictureAsync` does not return
  until the body finishes the release — 2.1 s on a 450D — and the image arrives later still, via
  `ObjectAdded`. `ViewerState.Exposure` spans shutter-press to image-arrival and drives a ticking
  counter on the capture button, which is disabled and amber (not grey — see `Button`'s
  `disabledBackground`) throughout. It is started **before** awaiting the release, or the button
  would look idle and clickable for those first two seconds. It carries a deadline because a body
  that accepts a release and produces nothing is a real state, and the tick that refreshes the
  counter is also what enforces it — `CheckNeedsRedraw` only redraws on invalidation, and during an
  exposure nothing else invalidates.
- **A click during a camera operation is queued, not lost, and the status bar now says so.** This was
  chased as a "clicks swallowed during the exposure ticker" bug and the input path turned out to be
  innocent: SDL dispatches input and render on one thread, `BeginFrame` clears and re-registers click
  regions within a single render pass so a hit test never sees a half-built set, and `NeedsRedraw` is a
  volatile bool that is only ever set by invalidation and cleared immediately before a render, so no
  redraw can be lost. What actually happened is that every action serialises on one `SemaphoreSlim`
  (PTP is half-duplex; two commands in flight is not a thing), so a click during a multi-second
  operation waits — and with only `BusyOperation` displayed, nothing distinguished "accepted, queued"
  from "dropped". `ViewerState.QueuedOperations` is counted around the gate wait and rendered as
  `op (+N queued)`. The lesson generalises: a queue with no depth indicator reads as a lost input.
- Layout is **declarative only** — `Layout.Node` trees painted through `PixelWidgetBase.RenderLayout`,
  which binds each click region to the rect it drew. No hand-rolled hit rectangles. Row virtualization
  is delegated to `ListScrollController`; the only arithmetic in the widget is letterboxing an image,
  which depends on image dimensions rather than layout.
- **Input goes through DIR.Lib's `InputRouter`, and the widget does not dispatch.** `Program.cs` builds
  one router over the widget and hands it every pointer event and every key; it answers presses, the
  wheel, hover, drags and tooltips from what the last paint declared, and gives the widget's
  `HandleInput` only what nothing declared (the keys). So a control states its behaviour on its node:
  `.Clickable`, `.Disabled(reason)` for a button that does not apply (dimmed, press swallowed, the reason
  shown as its tooltip), `.BgHover`, `.WithTooltip`, `Builder.Checkbox`, `Builder.ButtonGroup`. A panel
  body is a `Fill` declared `.WithScroll(controller)` (so the wheel finds it) and `.Pressable` (so a
  press on empty space or the scrollbar thumb reaches the list as a drag capture). The keyboard was
  dead before this port: nothing set `OnKeyDown`, and the loop does not deliver keys through the
  pointer callback, so F5 / Space / Ctrl+L / Ctrl+D never reached the widget.
- **The global keys are host keys, not `.WithShortcut`.** A declared shortcut fires only while its node
  is PAINTED, and the buttons they belong to live in a virtualized list, so F5 would die whenever
  Diagnostics scrolled out of view. The tooltips name the keys instead. Toggles ignore `Repeat`.
- **A `.WithScroll` Fill's rect must BE the list's viewport.** The painter binds that rect and re-clamps
  the offset against it before `drawFill` runs. With the panel padding inside the Fill, the taller rect
  fitted one more row, clamped the maximum offset to 0, and snapped every wheel and thumb drag back to
  the top with no error. The padding is a stack around the Fill now, and `PaintScrolledRows` passes the
  Fill rect to `SetExtent` untouched.
- **`.Pad` on a text LEAF insets nothing.** Padding insets a node's children; on a leaf it only grows the
  measured box, and the text is still drawn from the rect's edge. `ViewerWidget.Padded` wraps the leaf
  in a one-child stack, and chrome (fill, hover, hit) goes on that stack.
- **Fonts are a trio, not one file** (`ViewerFonts`, same shape as `drawboard/pdf-viewer`): a platform
  text face, a symbol face, an emoji face. A platform UI face is narrower than it looks — Segoe UI
  carries `→ — ·` but *none* of `◀ ▶ ☑ ☐ ✓ ✗ ⟵ ⟶ ⏳ 📷`, all of which live in Segoe UI Symbol.
  Coverage is read from each candidate's cmap via `OpenTypeFont.GetGlyphId`, so `ViewerGlyphs` returns
  the real glyph when something can draw it and an ASCII stand-in otherwise — never a blank box.
- **`FontResolver.ResolveInstalledFont` cannot find these faces by family.** It consults a hard-coded
  standard-family table and otherwise probes only `<family>.ttf`, so it resolves `Segoe UI` but never
  `Segoe UI Symbol` (the file is `seguisym.ttf`). `ViewerFonts` therefore falls back to matching *file
  names* against `FontResolver.EnumerateInstalledFonts()`. Same class of gap as pdf-viewer's issue #111
  for macOS `.ttc` collections.
- **Symbol glyphs are ordinary `Text` leaves.** The painter splits every text leaf into per-font runs
  through `PixelWidgetBase.FontFallback`, which the widget sets to `ViewerFonts.Fallback`, built with
  `FontFallbackResolver.FromRoles`. That retired the old `Glyph(...)` `Fill`-leaf workaround, which
  existed because `PaintLayout` once drew a whole leaf with one font. Declaring the emoji role matters:
  a codepoint whose Unicode default presentation is emoji (⏳, 📷) is drawn from the emoji face even
  where the symbol face also covers it. Marks the icon family has (the step arrows, the tick, the
  checkbox) are `Builder.Icon` / `Builder.Checkbox` and need no face at all; `ViewerGlyphs` keeps only
  what it has no member for.
- **Preview textures go through `VulkanContext.QueueTextureUpload`.** `DeferredTexture` creates the
  texture on the render thread, queues its upload (recorded before the next frame's render pass, and
  re-recorded by the renderer if that frame is dropped), and switches to it once `IsUploaded`; the
  host asks for that frame through `ViewerWidget.IsUploading`. The outgoing texture is a plain
  `Dispose`, which `VkTexture` defers until every frame that could have bound it has retired.
- **A nested `RenderLayout` must forward `drawFill`.** Without it a `Fill` leaf still arranges and
  reserves its space, then nothing paints it — a silent blank, no error. This bit the panel rows once.
- `DebugInspector.Attach` is wired under `#if SIBLING_DEBUG_INSPECTORS` — **not** plain `DEBUG`. The
  type is `#if DEBUG` upstream, so it exists only in a Debug-compiled sibling; the published package is
  Release and does not contain it. See `src/Directory.Build.props`. It lets the app answer `screenshot` /
  `describe_ui` / synthesized clicks over loopback, which is how the UI gets verified without a camera.

## Camera scripts (`src/FC.SDK.Scripting`, `scripts/*.camscript`)

A script is a measurement with an operator in the loop: a fixed sequence of camera operations,
checks on what the body reports, and prompts for what only a person at the camera can do. The viewer
runs one from the **Scripts** section of the left panel and shows each prompt as a bar under the top
bar (Done / Skip / Abort, or Yes / No / Abort); every step and every answer goes to the log and to
`script-<name>-<timestamp>.txt` in the output directory. That transcript is what to ask a reporter
for when the question needs their hands on the body.

```
let rest = read Evf_OutputDevice
for output in [EvfOutputDevice.PC, EvfOutputDevice.TFT | EvfOutputDevice.PC] {
    start-liveview output
    expect read Evf_OutputDevice == output
    frames 3s min 5
    confirm "Press the shutter button on the body, let go, then click Done"
    wait-object 10s
    stop-liveview
    expect read Evf_OutputDevice == rest
}
```

- **Statements**: `let`, `set <code> = <value>`, `expect`, `log`, `start-liveview [output]`,
  `stop-liveview`, `frames <duration> [min <n>]`, `release`, `wait-object <duration>`, `confirm`,
  `sleep`, `for x in [...] { }`. Each starts with its keyword and needs no terminator; `#` comments.
- **Expressions**: `read <code>` (past the cache), `ask "question"` (1 or 0), `== != < > <= >=`,
  `| & ~`, brackets, hex and decimal numbers, strings. Comparison binds loosest, so
  `read 0xD1B0 == rest | EvfOutputDevice.PC` needs no brackets.
- **Constants**: every member of the SDK's value enums as `Type.Member`, with or without the
  `Eds`/`Canon` prefix. A property name (`Evf_OutputDevice`, `PropertyId.ISOSpeed`) is its **PTP
  code**, taken from `CanonPropertyMap`, so only verified ids exist; a raw code always works.
- **A script is checked before it runs.** A syntax error or an undefined name is refused with its
  line, before the camera is touched. The old diagnostics dispatch ran its default experiment on a
  mistyped mode name, and that is the failure this exists to rule out.
- **A failed check does not stop a run**; the rows after it usually explain it. The operator
  (Abort), an unanswered `read`, or a dropped link does, and live view the script started is stopped
  for it either way.
- **In the viewer each step takes the action gate for itself.** A script is not one queued action:
  the live-view loop and the auto-download need the camera between its steps. `frames` counts the
  viewer's own decoded frames (about 4 a second on a 6D there, against 20 headless), so keep `min`
  low; it asks "is live view delivering", not "how fast".
- **From a console**: `dotnet run --project src/FC.SDK.Diagnostics -- script <file>` runs the same
  script with `CanonScriptCamera` (about 20 frames a second, no viewer loop in the way), prompts at
  the terminal with a beep (Enter / s / a, or y / n / a), and writes the transcript beside its other
  artefacts. `--check` parses only and needs no camera. Exit code 0 passed, 1 failed or stopped,
  2 the script did not parse. A camera that goes away during a run stops it like any failure, and the
  transcript is still written (`CameraExit`, `src/Shared`; until 2026-12-24 closing the dead session
  ended the program first). With stdin redirected nobody can answer: a `confirm` is recorded as
  skipped and an `ask` stops the run, since an answer nobody gave must not be written down as "no".
  Unlike the experiments it sets nothing up: no capture destination, no drive mode.
- The grammar is `ScriptGrammar.lalr.yaml`, compiled by LALR.CC's source generator at build time
  (tables, AST records, visitor). `SharpAstro.LALR.CC` is a dependency of `FC.SDK.Scripting` and so
  of the viewer, and **not of `FC.SDK`**. The project is internal (not packed) while the language
  is young. `IScriptCamera` and `IScriptHost` are the seams: the viewer implements both over its own
  state, `CanonScriptCamera` is the plain one for a console host, and the tests use fakes.

**Verified on a 6D through the viewer (2026-11-12)**: an operator-free script of 21 checks passed,
covering PC and `TFT | PC` starts, the default start, a PTP release with both RAW+JPEG objects
arriving, and two starts with one stop. An operator then ran `scripts/evf-output.camscript` through
the prompt bar (three confirms, two questions); its findings are under "Live view output" above. The
console runner ran the operator-free script on the same body, at 61 to 68 frames in 3 s.

## Sibling working copies

`src/Directory.Build.props` owns one `UseLocalSiblings` switch for the whole repo: when the Codecs,
SdlVulkan.Renderer and DIR.Lib working copies all exist next to this one, every project uses
`ProjectReference`; otherwise all of them use `PackageReference`. All-or-nothing on purpose — a half-local
graph resolves the same assembly from both a project and a package. Override with
`-p:UseLocalSiblings=false`, and check that override builds in **Debug** too, since that is the
combination the `SIBLING_DEBUG_INSPECTORS` guard exists for.

**`USB.Lib` has a switch of its own, `UseLocalUsbLib`**, which `-p:UseLocalSiblings=false` turns off too. It
is not in the list above because that list must stay within tianwen's own (`src/Directory.Build.props`
there), which has no USB.Lib: a tianwen build beside no USB.Lib clone would then take this repo's codecs
from packages and its own from source. USB.Lib shares no assembly with the others, so it cannot make the
graph half-local.

`SIBLING_DEBUG_INSPECTORS` is defined in `src/Directory.Build.targets`, **not** `.props`:
`Directory.Build.props` is imported before the SDK assigns `$(Configuration)` its default, so a
`'$(Configuration)' == 'Debug'` test there reads empty on any build that did not pass `-c` explicitly —
and the constant silently goes missing on a plain `dotnet build`. Any other Configuration-dependent
property in this repo belongs in `.targets` for the same reason.

## The decoded raw frame is bigger than the photograph

Every Canon body records a sensor raster with a shielded margin down the left and across the top, a
narrow partly-shielded transition after it, and a few spare columns and rows at the right and bottom.
`CanonRawFile.Width`/`Height` are that whole raster; **`CanonRawFile.ActiveArea` is the picture**, read
from the MakerNote `SensorInfo` tag (`0x00E0`, indices 5..8) by `CanonSensorInfo`. Measured:

| body | decoded | active | right/bottom spare |
|---|---|---|---|
| 5D Mark IV | 6888x4546 | (156, 58) 6720x4480 | 12, 8 |
| EOS M50 | 6288x4056 | (276, 48) 6000x4000 | 12, 8 |
| EOS R5 | 5248x3510 | (144, 108) 5088x3392 | 16, 10 |
| CR2 (6D)       | 5568x3708 | (84, 50) 5472x3648 | 12, 10 |

Four things to know before touching it:

- **`BayerMosaic` is never cropped by this library, and must not become so.** The CR3 decoder is
  byte-exact against LibRaw's `unprocessed_raw`, which is uncropped, and that comparison is the only
  reason to believe the decoder; cropping inside it retires the oracle silently. The crop is metadata
  the consumer applies.
- **`ActiveArea` is a computed property on `CanonRawFile`, reading `MakerNote.RawSubtags`,
  deliberately.** CR2 and CR3 parse their MakerNotes in separate code that has drifted before, and a
  crop one format applies and the other does not is a geometry-and-colour bug visible on half the
  files. Computing it in one place means neither decoder can forget.
- **An odd crop offset re-phases the CFA**, so use `ActiveArea.CfaPattern`, not `CanonRawFile.CfaPattern`,
  after cropping. Every body above offsets by an even number, which is exactly why `ShiftCfa` is unit
  tested rather than assumed.
- **The masked region and the discarded margin are different rectangles.** On the 5D Mark IV the
  optically black columns stop at 143 while `SensorLeftBorder` is 156 — the twelve between are lit but
  only partly shielded. Anything mining the margin for a black reference must measure where the flat
  part ends; `BlackMaskLeftBorder` and friends read 0 on all four files, so they cannot be asked.

## Versioning and releasing

Two schemes, because they answer to different audiences:

- **Libraries** (NuGet) are `major.minor.<run_number>` — every push to main publishes a distinct
  version, so the run number rides along as the revision.
- **The viewer, the release tag, and anything quoted to a user** are *only* `major.minor`: `1.5`, then
  `1.6`. `VERSION_LINE` in the workflow is the one number a human picks.

To release: run the workflow manually (`gh workflow run dotnet.yml`, or the Actions UI). That triggers
`publish-viewer` (NativeAOT, six RIDs) and `release`, which attaches `.zip` for Windows RIDs and
`.tar.gz` for the rest, and creates or **updates** the `v$VERSION_LINE` release. Updating in place is
deliberate: the download URLs get quoted in issues, so re-publishing binaries into `1.5` has to keep
the same links working.

Do **not** push a release tag by hand — the tag comes from `VERSION_LINE`, so a hand-pushed `v1.6`
against a `VERSION_LINE` of `1.5` would trigger a run that creates a release called `v1.5`. Bump the
number instead, and note that **`VERSION_LINE` is no longer a thing anyone edits**: each job reads it
back out of `<VersionMajorMinor>` in `src/Directory.Build.props`, which is the one place the release
line is written (that is also what makes a local `dotnet pack` stamp the same number CI does).

The NuGet `publish` job is gated to `push` on `main` only. It used to have no condition at all, so every
pull request published a package from unreviewed code and consumed the version number the merge would
have used — that cost `1.5.531`. NuGet versions can be unlisted but never replaced, so keep that gate.

Two things to know about the AOT build:

- **`LibUsbDotNet` 2.2.75 is not trim/AOT annotated** and emits IL2104 + IL3053 on every publish. The
  warnings are left visible because the risk is real: the cross-platform USB transport may fail at
  runtime in an AOT binary. WPD (Windows) and PTP/IP (WiFi) go through `[GeneratedComInterface]` and
  sockets respectively and are AOT-clean. Verify USB against a real body before claiming it works.
- **No `Enum.GetValues(Type)`** in viewer code — it is `RequiresDynamicCode` (IL3050). Use
  `Enum.GetValuesAsUnderlyingType(Type)`, which is what `CameraControl.CycleValues` does.

## Testing

Automated tests cover `FC.SDK.Raw`, the command gate, and the ioctl wire format; everything else in
the device layer needs a physical Canon body.

**Every wait in the library and the script runner runs on a `TimeProvider`**, as in tianwen: retries,
settle waits, the event pump's interval, the PTP/IP handshake bounds and silence limits, a script's
`sleep`. `CanonCameraFactory(logger, timeProvider)` hands it to the camera and its transport,
`CanonCamera.TimeProvider` exposes it so a host waits on the same clock, and
`ScriptRunner(camera, host, timeProvider)` takes it for `sleep`. So a wait is
`Task.Delay(delay, _time, ct)`, a deadline is `new CancellationTokenSource(delay, _time)` linked with
the caller's token (`CancelAfter` is always the system clock), and elapsed time is
`_time.GetTimestamp()` / `GetElapsedTime`. `NoWallClockTests` reads the sources of `FC.SDK` and
`FC.SDK.Scripting` and fails on `DateTime.UtcNow`, `Stopwatch`, `CancelAfter`, `Thread.Sleep` and a
`Task.Delay` that names no clock. A test passes a `FakeTimeProvider` and moves it with
`FakeClock.Pump`, which stops at a budget of fake time rather than spinning; it is only for work whose
awaits are all either complete or waits on that clock (a scripted transport, a fake camera). The
script tests went from 12 s to about 0.1 s that way. **The hosts are on it too** (viewer, diagnostics,
sample): each takes one clock, hands it to `CanonCameraFactory` (the sample reads it back off
`camera.TimeProvider`), and uses it for its own pauses, deadlines, timings and file-name dates, with
`ClockWatch` (`src/Shared`, compiled into all three) standing in for `Stopwatch`. They still run on the
system clock, against a real body; the point is one clock per run, and `NoWallClockTests` covers them.
Not on a fake clock: the socket and pump-stop tests, whose I/O is real. The connect retry is on
one, over a scripted network (`PtpIpTransport.Dial`, `PtpIpConnectTests`): Windows sends a refused SYN
again for 2 s by itself, so a test of it on real sockets passed there with no retry at all.

**`src/FC.SDK.Sample` is the fastest way to exercise a body** — no GUI, one command, and it writes a
`CanonDeviceReport` every run:

```
dotnet run --project src/FC.SDK.Sample -- [--ioctl] [--frames N] [--no-capture]
```

`--ioctl` selects `WpdIoctlPtpTransport`; without it you get the COM transport, which makes the two
directly comparable on the same body in the same harness. Run it from a scratch directory — it writes
the report, the last live-view frame, and any capture into the working directory.

**`src/FC.SDK.Diagnostics` is for questions the sample cannot answer** — sequencing a body through an
experiment and judging it on delivered bytes. It lives in `src/`, not `rev/`, because the experiments
outlive the sessions that prompted them and get re-run whenever a claim is challenged:

```
dotnet run --project src/FC.SDK.Diagnostics -- --help     # every experiment, with its options
dotnet run --project src/FC.SDK.Diagnostics -- evf [--host]
```

**`--transport wifi:<host>` runs any of them over PTP/IP** instead of the first camera on USB, which is
the default (`wpd`). It pairs under the viewer's own client GUID and name
(`%LOCALAPPDATA%\FC.SDK\viewer-ptpip-client.guid`), so one pairing on the body serves both programs,
and a value it does not know is a parse error rather than a quiet fall back to WPD. Run against a 6D
(`pan`, 12 of 12 checks) and an R6 (`lens`, `script`) by the reporter of issue #29. A host with nothing
listening fails after the 30 s connect budget, with the transport's message.

Each experiment is a **System.CommandLine subcommand** (`matrix`, `diag`, `mlucheck`, `mluself`,
`clack`, `evf`, `evfout`, `zoom`, `zoompix`, `pan`, `lens`, `usb`), so `--help` is the list and a typo is an error. That last
part is not cosmetic: the old `args.Contains("--evf")` dispatch treated an unrecognised argument as
"no mode given" and therefore ran the **default** one, so a mistyped `--evff` fired the mirror-lockup
matrix — minutes of shutter actuations — instead of reading a few properties.

Every mode brackets its result with controls and prints per-command timings, because on these bodies
the response code is the least informative thing available. Three of its habits are worth copying
into any new mode:

- **A control either side of a negative result.** A run whose controls did not expose proves nothing,
  and the harness says so rather than reporting six tidy failures.
- **A settle between mirror-lockup tests** (default 35 s): a 450D drops a raised mirror by itself
  after ~30 s, so without the gap one test's first press is really the previous test's second.
- **`--release <handles>`** hands back frames a crashed run left the body holding — the recovery path
  for the `DeviceBusy` wedge described under capture destinations above.

Manual sequence (all of it also available as buttons in the viewer):
1. Connect camera (WPD COM, WPD ioctl, USB or WiFi)
2. Open session — check the operation-support list; note that 0x1015 being *present* does not mean
   property reads work (see "Reading and writing EOS properties")
3. Read all properties and confirm the event cache is populated
4. Take picture: `TakePictureAsync()`
5. Live view: `StartLiveViewAsync()` → `GetLiveViewFrameAsync()` → verify JPEG
6. Bulb: `BulbStartAsync()` → delay → `BulbEndAsync()`

**Check mirror lockup first, then the battery.** A dead capture on a 450D has two candidate
explanations and the tempting one is wrong more often than not:

- **MLU enabled is the usual cause.** The body answers OK to `RemoteRelease` and then does nothing —
  no mirror, no event, no image. `TakePictureAsync` cannot tell this apart from a fault, so check
  `Mirror lockup` in the viewer or the C.Fn table in a device report before anything else. This was
  once written up here as a battery symptom for a whole session, because the property that would
  have answered the question (`0xD1BF`) does not exist on this body and the old
  `GetMirrorLockupStateAsync` returned a default instead of consulting the C.Fn block.
- **Low battery is real but narrower than previously claimed.** Capture at `0xD111` level 1 works
  fine with MLU off — verified repeatedly, 11.2 MB CR2s delivered in ~4 s. What *has* been observed
  at level 1 is phantom `PropValueChanged` records for Tv that no one caused, and one session where
  live view stopped producing frames while still answering every read. `CanonDeviceReport` warns
  loudly only at level 0 and adds a milder note at level 1 (libgphoto2 reads 1 as half charged, see
  "EOS R6 over WPD"), and that note is still worth heeding — just do not let it end the investigation.

Test targets so far: Canon EOS 6D (USB VID=0x04A9, PID=0x3250, WiFi AP at 192.168.0.1) and
EOS 450D (USB PID=0x3145) — the 450D is the body most of the WPD, live-view, C.Fn and raw-ioctl
findings were verified on, and being DIGIC III it is the strictest of the three. EOS R6 (DIGIC X,
USB PID=0x32F5) is verified over WPD raw ioctl: see "EOS R6 over WPD" above. It is also verified over
WiFi, on a home network (2026-11-06/07): pairing, `OpenSession`,
live view (~150 KB frames), lens drive and full-size downloads (a 25 MB CR3 in ~13 s). **Its WiFi
live view needs the body off its "Wi-Fi on" screen** (the one offering Disconnect / Confirm settings /
Error details): while that screen shows, every `GetViewfinderData` answers `ObjectNotReady` (0xA102)
with an empty payload. Leave the screen on the camera, then start live view (measured 2026-11-07). A
body left on `Evf_OutputDevice=PC` with no frames also ignored every button until power-cycled, which
is why the viewer's live-view give-up now stops live view on the camera too. A release whose autofocus
cannot lock hunts ~1.8 s and answers `DeviceBusy` (twice, 2026-11-07); no event distinguished it.
Reported working under EDSDK but previously failing here: EOS 200D II / 250D / Rebel SL3 (DIGIC 8) —
see the property-read and property-write notes above; both symptoms in issue #1 trace back to them.

**A device-layer result measured against an idle camera is worthless.** Two separate times this
session a change looked confirmed over hundreds of iterations that were all no-ops — an empty
parameter list made `GetViewfinderData` answer OK forever with zero-length frames, and
`InitiateViewfinder` without `Evf_OutputDevice=PC` left the mirror down while every read "succeeded".
Assert on real bytes (a JPEG SOI, a non-zero length, a plausible frame rate), never on a response
code or an iteration count.

## Reverse-engineering material (`rev/`, git-ignored)

`rev/` holds decompiles, API-tracing probes, raw captures and throwaway test projects. A probe that
starts answering the same question more than once belongs in `src/FC.SDK.Diagnostics` instead — that
is where the mirror-lockup matrix went, having been re-derived from scratch twice. It is in
`.gitignore` on purpose — the *conclusions* belong in `docs/`, the raw material stays local. Notable
tooling, all of which expects the camera to be present and not held by another app:

- `extract_propid_map.py` — pulls EDSDK's PTP-code ↔ `EdsPropertyId` table out of `.rdata`
  (234 pairs; corroborates `CanonPropertyMap`, 0 conflicts). Needs a local `EDSDK.dll`.
- `edsdk_ioctl_bytes_probe.js` + `decode_wpd_ioctl.py` — capture and decode raw ioctl buffers.
- `wpd_raw_ioctl_poc.py` / `RawIoctlPoc/` — the working raw-ioctl transport proof (see the WPD
  section above). The C# one is the maintained one.
