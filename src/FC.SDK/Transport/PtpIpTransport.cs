using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FC.SDK.Protocol;

namespace FC.SDK.Transport;

internal sealed class PtpIpTransport : IPtpTransport, IPtpDataInTransport
{
    public const int PtpIpPort = 15740;
    private const int PtpIpHeaderSize = 8;

    private readonly string _host;
    private readonly int _port;
    private readonly Guid _clientGuid;
    private readonly string _clientName;

    // Every deadline here runs on this clock: the handshake's bounds, the reply's silence limit, the
    // wait for a reply nobody waits for. The socket I/O itself is real either way.
    private readonly TimeProvider _time;

    private TcpClient? _commandClient;
    private TcpClient? _eventClient;
    private NetworkStream? _commandStream;
    private NetworkStream? _eventStream;
    private bool _connected;

    /// <summary>
    /// How long a reply may go silent before the link counts as lost. Longer than the R6's longest
    /// timed exposure (30 s) plus its processing, since a release is answered only after it.
    /// </summary>
    internal TimeSpan ReplyIdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    // Replies are read through this so a camera that stops answering fails the call instead of
    // hanging it; it happened on an R6 mid live view. After that the stream is out of step with the
    // camera (a late reply would answer the wrong command), so the link stays refused.
    private IdleTimeoutStream? _replies;
    private IOException? _lost;

    /// <summary>
    /// How long the event connection's TCP connect and its Init_Event_Ack may take. Nobody is in the
    /// way of either: they follow the command connection within milliseconds, and the ack came back
    /// within 17 ms on 29 connections to an EOS 6D and an EOS R6 (issue #29).
    /// </summary>
    internal TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the command connection's TCP connect is retried for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A Canon body is off the network for a while after every session, and now and then while
    /// it waits for one.</b> Measured on a home network (issue #29, 2026-11-15, a ping every second):
    /// an EOS 6D drops its Wi-Fi link 0.7 to 1.5 s after a session closes and is back about 10.5 s
    /// later; an EOS R6 after 1.2 to 1.8 s, for about 19.5 s. While waiting, each then does it again
    /// every 70.7 s (6D) and 80.0 s (R6), on its own clock: about 15 % and 24 % of idle time. The
    /// body stays on; only its link is redone. None was seen during a session.
    /// </para>
    /// <para>
    /// One connect bounded to 5 s, which is what 4.0 did, therefore failed every reconnect started
    /// within a few seconds of a close: 0 of 9 on the two bodies. Retried inside this budget, 24 of
    /// 24 connects started inside an outage went through, the slowest in 18.3 s. With nothing
    /// listening at all a connect now fails after the budget and no longer after 2 to 5 s; the
    /// caller's token still ends it sooner.
    /// </para>
    /// </remarks>
    internal TimeSpan ConnectBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one attempt of that connect may take. Short, so that the first attempt after the
    /// body is back is not still waiting on a SYN sent while it was away: with 2 s attempts an R6
    /// was connected at most 0.8 s after it answered ping again, against 2.3 s with 5 s attempts.
    /// </summary>
    internal TimeSpan ConnectAttempt { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The least time from one attempt's start to the next. A refusal can come back at once (it
    /// takes about 2.1 s on Windows, which retries the SYN itself, but not everywhere), and a body
    /// that refuses must not be asked in a loop.
    /// </summary>
    private static readonly TimeSpan ConnectSpacing = TimeSpan.FromSeconds(1);

    /// <summary>
    /// One TCP connect to the camera, for either connection. A seam so that the tests can say what the
    /// network answers: a real refusal comes back at once on Linux and after 2 s on Windows, and no
    /// loopback host can be off the network.
    /// </summary>
    internal Func<string, int, CancellationToken, Task<TcpClient>> Dial { get; init; } = DialAsync;

    // Cancelled when the transport is disposed, which ends a connect in progress. It holds no timer,
    // so there is nothing in it to dispose.
    private readonly CancellationTokenSource _disposing = new();

    /// <summary>
    /// How long the Init_Command_Ack may take. On a first connection the body shows a pairing prompt
    /// and answers only once the operator presses OK, so this bounds a person: the slowest pairings
    /// measured took 64.2 s on a 6D and 63.8 s on an R6, with OK pressed a minute late on purpose,
    /// and an already paired 6D took 4.26 s on its first connection of a day (issue #29). The
    /// caller's token still ends the wait sooner. Neither body takes its prompt down when this runs
    /// out: see the message.
    /// </summary>
    internal TimeSpan PairingTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// How long a reply nobody waits for any more may go silent before the link counts as lost. Much
    /// shorter than <see cref="ReplyIdleTimeout"/>: that one has to outlast a 30 s exposure, while
    /// this one only makes the next command wait, and on a body that has gone silent a short wait
    /// and a refused link is what lets the caller reconnect.
    /// </summary>
    internal TimeSpan AbandonedReplyIdleTimeout { get; init; } = TimeSpan.FromSeconds(5);

    // Once a request is on the wire its reply is read to the end, whoever stopped waiting for it.
    // A cancelled caller used to leave the reply in the stream, and the next command read it as its
    // own: CloseSession failed with "Expected PTP/IP Operation_Response, got StartDataPacket" after
    // a cancelled GetEvent, 2 runs in 10 on an EOS 6D (issue #29). So the read runs on its own, the
    // caller only waits for it, and a read the caller walked away from is kept here until the next
    // command, which waits for it before it writes anything.
    private Task? _abandoned;
    private long _abandonedAt;

    // True from the moment a request is written until its reply has been read.
    private bool _replyOwed;

    // The response container of the exchange in flight. Not the caller's buffer: that one is rented
    // and goes back to its pool when a cancelled caller returns, while the read may still be writing.
    private byte[] _response = new byte[512];

    // A PTP command is held until the next call says whether a data-out phase follows: PTP/IP
    // announces that in the request itself, while PtpSession sends the data container separately.
    private byte[]? _pendingCommand;

    public bool IsConnected => _commandClient?.Connected is true;

    /// <summary>
    /// The responder GUID from the PTP/IP InitCommandAck handshake.
    /// Typically derived from the camera's MAC address — stable across reboots.
    /// Available after <see cref="ConnectAsync"/>.
    /// </summary>
    public Guid ResponderGuid { get; private set; }

    public string DeviceId => ResponderGuid != Guid.Empty ? ResponderGuid.ToString("N") : _host;

    /// <param name="clientGuid">
    /// The identity a Canon body pairs with. It answers InitFail to any other GUID afterwards, so a
    /// caller that reconnects must pass the same one every time; null draws a fresh one.
    /// </param>
    internal PtpIpTransport(
        string host, int port = PtpIpPort, string? clientName = null, Guid? clientGuid = null, TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _host = host;
        _port = port;
        _clientGuid = clientGuid ?? Guid.NewGuid();
        _clientName = clientName ?? "FC.SDK";
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        // Idempotent, like both WPD transports: the viewer connects the transport, then
        // CanonCamera.OpenSessionAsync connects it again. A second handshake opened a second command
        // connection the body never answered, and it dropped both a minute later.
        if (_connected) return;
        ObjectDisposedException.ThrowIf(_disposing.IsCancellationRequested, this);

        // Through a token, because a connection still being opened is in no field yet that a dispose
        // could close: the connect went on after it, and a body that came back within the budget got a
        // connection request from a transport nobody had any more.
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposing.Token);
        try
        {
            await HandshakeAsync(ending.Token);
            ending.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            // Close whatever the handshake opened before it failed, or the next attempt opens new
            // connections over it and the old ones live until finalized.
            try
            {
                await CloseAsync();
            }
            catch
            {
                // The handshake's own failure is the one to report, not a failure to tidy up after it.
            }

            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposing.IsCancellationRequested, this);
            throw;
        }

        _connected = true;
    }

    private async Task HandshakeAsync(CancellationToken ct)
    {
        // Every step is bounded through a token. TcpClient.ReceiveTimeout and SendTimeout, which this
        // used to set, only apply to synchronous calls: with them a host that accepted the connection
        // and never answered kept OpenSession waiting for good (issue #29).

        // Each connection is used through a local: a dispose meanwhile closes it and clears the field.

        // Step 1: Command connection, retried: the body may be off the network for some seconds.
        var commandClient = await ConnectCommandAsync(ct);
        _commandClient = commandClient;
        var commandStream = commandClient.GetStream();
        _commandStream = commandStream;

        // Step 2: Send Init_Command_Request, receive Init_Command_ACK
        var ackBuf = new byte[512];
        int ackLen = await BoundedAsync("the connection request", async token =>
            {
                await commandStream.WriteAsync(BuildInitCommandRequest(), token);
                return await ReadAnswerAsync(commandStream, ackBuf, token);
            }, PairingTimeout,
            $"PTP/IP {_host} did not answer the connection request within {Seconds(PairingTimeout)}. " +
            "If the camera still shows its pairing prompt, press OK there, start the camera's connection " +
            "again and connect again. If it shows none, it may have left the network just after it took " +
            "the connection, as a Canon body does after a session: connect again.", ct);
        var ackType = (PtpIpPacketType)BinaryPrimitives.ReadUInt32LittleEndian(ackBuf.AsSpan(4));
        if (ackType is PtpIpPacketType.InitFail)
            throw InitFailed(ackBuf, ackLen);
        if (ackType is not PtpIpPacketType.InitCommandAck)
            throw new IOException($"Expected InitCommandAck, got {ackType}");

        uint connectionNumber = BinaryPrimitives.ReadUInt32LittleEndian(ackBuf.AsSpan(8));

        // Parse responder GUID (bytes 12–27) — typically MAC-derived, stable across reboots
        if (ackLen >= 28)
        {
            ResponderGuid = new Guid(ackBuf.AsSpan(12, 16));
        }

        // Step 3: Event connection
        var eventClient = await BoundedAsync("opening the event connection",
            token => Dial(_host, _port, token), ConnectTimeout,
            $"PTP/IP {_host}:{_port} did not accept the event connection within {Seconds(ConnectTimeout)}.", ct);
        _eventClient = eventClient;
        var eventStream = eventClient.GetStream();
        _eventStream = eventStream;

        // Step 4: Send Init_Event_Request with ConnectionNumber
        var eventRequest = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(eventRequest, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(eventRequest.AsSpan(4), (uint)PtpIpPacketType.InitEventRequest);
        BinaryPrimitives.WriteUInt32LittleEndian(eventRequest.AsSpan(8), connectionNumber);

        // Step 5: Receive Init_Event_ACK
        var eventAckBuf = new byte[64];
        int eventAckLen = await BoundedAsync("the event connection's request", async token =>
            {
                await eventStream.WriteAsync(eventRequest, token);
                return await ReadAnswerAsync(eventStream, eventAckBuf, token);
            }, ConnectTimeout,
            $"PTP/IP {_host} did not acknowledge the event connection within {Seconds(ConnectTimeout)}.", ct);
        var eventAckType = (PtpIpPacketType)BinaryPrimitives.ReadUInt32LittleEndian(eventAckBuf.AsSpan(4));
        if (eventAckType is PtpIpPacketType.InitFail)
            throw InitFailed(eventAckBuf, eventAckLen);
        if (eventAckType is not PtpIpPacketType.InitEventAck)
            throw new IOException($"Expected InitEventAck, got {eventAckType}");
    }

    private static string Seconds(TimeSpan span) => $"{span.TotalSeconds:0.#} s";

    /// <summary>
    /// Opens the command connection, trying again until <see cref="ConnectBudget"/> is spent: an
    /// attempt that gets no answer within <see cref="ConnectAttempt"/>, and one the host refuses or
    /// cannot be reached for. See <see cref="ConnectBudget"/> for why a body is often not there.
    /// </summary>
    internal async Task<TcpClient> ConnectCommandAsync(CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        var left = ConnectBudget;
        Exception? last = null;

        for (int attempts = 1; ; attempts++)
        {
            ct.ThrowIfCancellationRequested();

            var attemptStarted = _time.GetTimestamp();
            try
            {
                using var expiry = new CancellationTokenSource(left < ConnectAttempt ? left : ConnectAttempt, _time);
                using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
                return await Dial(_host, _port, bound.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // No answer within the attempt: the body is away, or the host is not there at all.
            }
            catch (SocketException ex) when (NobodyThere(ex.SocketErrorCode))
            {
                last = ex;
            }
            catch (SocketException ex)
            {
                // Asking again would not change this one: a host name nobody knows, say.
                throw Failed("opening the command connection", ex);
            }

            left = ConnectBudget - _time.GetElapsedTime(started);
            var pause = ConnectSpacing - _time.GetElapsedTime(attemptStarted);
            if (pause > TimeSpan.Zero && left > TimeSpan.Zero)
                await Task.Delay(pause < left ? pause : left, _time, ct);

            // After the pause, which may use the budget up, and a little more: a timer fires late. The
            // next attempt's bound is what is left, so it must not start with nothing.
            left = ConnectBudget - _time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                throw new IOException(
                    $"PTP/IP {_host}:{_port} did not accept a connection within {Seconds(ConnectBudget)} " +
                    $"({attempts} attempts). The camera is off the network, or on it but not waiting for a " +
                    "connection. A Canon body leaves the network for 10 to 20 s after a session closes, which " +
                    "this waits out; if it now shows that its target was not found, press OK there, pick this " +
                    "client again and connect again. Otherwise check the host, and that the camera's Wi-Fi is on.",
                    last);
            }
        }
    }

    /// <summary>
    /// What a connect fails with while the body is away or not waiting, so what is worth another try.
    /// Refused: an R6 does that on its "target not found" screen. The rest say that the host or the
    /// link to it is down, each system in its own way. HostDown is macOS's for a host on the local
    /// network that does not answer, as far as we know: no Mac was at hand to see it. Linux says
    /// HostUnreachable there, and on Windows the attempt runs into its bound.
    /// </summary>
    private static bool NobodyThere(SocketError error) => error is SocketError.ConnectionRefused or SocketError.TimedOut
        or SocketError.HostUnreachable or SocketError.HostDown or SocketError.NetworkUnreachable or SocketError.NetworkDown;

    /// <summary>What <see cref="Dial"/> does unless a test says otherwise.</summary>
    internal static async Task<TcpClient> DialAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs one handshake step under <paramref name="limit"/>. However it fails, it is an
    /// <see cref="IOException"/> that says which step it was, as ConnectWifi promises: a refused
    /// connect used to leave as the socket's own exception, which a caller catching IOException
    /// missed. The caller's own cancellation stays a cancellation.
    /// </summary>
    private async Task<T> BoundedAsync<T>(
        string step, Func<CancellationToken, Task<T>> run, TimeSpan limit, string timedOut, CancellationToken ct)
    {
        using var expiry = new CancellationTokenSource(limit, _time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        try
        {
            return await run(bound.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException(timedOut, ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            throw Failed(step, ex);
        }
    }

    private IOException Failed(string step, Exception ex) => new($"PTP/IP {_host}:{_port}: {step} failed: {ex.Message}", ex);

    /// <summary>Reads the camera's answer to a handshake request. A connection closed instead is a failure.</summary>
    private static async Task<int> ReadAnswerAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int length = await ReadPtpIpPacketAsync(stream, buffer, ct);
        bool whole = length >= PtpIpHeaderSize && length == BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        return whole ? length : throw new IOException("the camera closed the connection.");
    }

    /// <summary>
    /// A Canon body pairs with the client GUID of its first connection and answers Init_Fail to any other
    /// afterwards, so say that rather than only naming the packet type.
    /// </summary>
    private IOException InitFailed(byte[] packet, int length)
    {
        var reason = length >= PtpIpHeaderSize + 4
            ? $" (reason 0x{BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(PtpIpHeaderSize)):X})"
            : "";
        return new IOException(
            $"PTP/IP {_host} refused the connection with Init_Fail{reason}. A Canon body pairs with one client GUID " +
            "and refuses any other: reconnect with the GUID it was paired under, or clear the pairing on the camera.");
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (_commandStream is null) throw new InvalidOperationException("Transport not connected.");
        if (_lost is not null) throw _lost;

        var containerType = (PtpContainerType)BinaryPrimitives.ReadUInt16LittleEndian(packet.Span[4..]);
        switch (containerType)
        {
            case PtpContainerType.Command:
                // A command still held here belongs to an exchange its caller gave up before anything
                // was written. It is dropped, not sent: nobody is waiting for its reply.
                _pendingCommand = null;
                ct.ThrowIfCancellationRequested();
                await SettleAbandonedReplyAsync(ct);
                _pendingCommand = packet.ToArray();
                break;

            case PtpContainerType.Data:
                ThrowIfCancelledBeforeTheRequest(ct);
                await FlushPendingCommandAsync(dataOut: true);
                await WriteAsync(PtpIpFraming.DataOutPackets(packet.Span));
                break;

            default:
                throw new ArgumentException($"Cannot send a PTP {containerType} container.", nameof(packet));
        }
    }

    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_commandStream is null) throw new InvalidOperationException("Transport not connected.");

        if (_lost is not null) throw _lost;

        ThrowIfCancelledBeforeTheRequest(ct);
        await FlushPendingCommandAsync(dataOut: false);

        var response = ResponseBuffer(buffer.Length);
        int length = await ReplyAsync(PtpIpFraming.ReadResponseAsync(Replies, response, CancellationToken.None), ct);
        response.AsSpan(0, length).CopyTo(buffer.Span);
        return length;
    }

    public async ValueTask<(byte[] Data, int ResponseLength)> ReceiveDataAsync(Memory<byte> responseBuffer, CancellationToken ct = default)
    {
        if (_commandStream is null) throw new InvalidOperationException("Transport not connected.");

        if (_lost is not null) throw _lost;

        ThrowIfCancelledBeforeTheRequest(ct);
        await FlushPendingCommandAsync(dataOut: false);

        var response = ResponseBuffer(responseBuffer.Length);
        var (data, length) = await ReplyAsync(
            PtpIpFraming.ReadDataAndResponseAsync(Replies, response, CancellationToken.None), ct);
        response.AsSpan(0, length).CopyTo(responseBuffer.Span);
        return (data, length);
    }

    private IdleTimeoutStream Replies => _replies ??= new IdleTimeoutStream(_commandStream!, ReplyIdleTimeout, _time);

    private byte[] ResponseBuffer(int size) => _response.Length >= size ? _response : _response = new byte[size];

    private IOException Lose(Exception cause) =>
        _lost = new IOException($"PTP/IP {_host}: the camera stopped answering ({cause.Message}); reconnect.", cause);

    /// <summary>
    /// A caller cancelled before its request was written has sent nothing, so it can simply stop: the
    /// command is dropped and no reply is owed. Once the request is out, cancelling only stops the wait.
    /// </summary>
    private void ThrowIfCancelledBeforeTheRequest(CancellationToken ct)
    {
        if (_pendingCommand is null || !ct.IsCancellationRequested) return;
        _pendingCommand = null;
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Waits for a reply that is already being read. The read does not see the caller's token: a
    /// cancelled caller returns at once and the read is left for <see cref="SettleAbandonedReplyAsync"/>.
    /// Any other failure of the read leaves the stream out of step with the camera, so the link is lost.
    /// </summary>
    private async ValueTask<T> ReplyAsync<T>(Task<T> reading, CancellationToken ct)
    {
        try
        {
            var reply = await reading.WaitAsync(ct);
            _replyOwed = false;
            return reply;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _abandoned = reading;
            _abandonedAt = _time.GetTimestamp();
            // Observed here in case nothing ever settles it (the transport is disposed next).
            _ = reading.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
        catch (TimeoutException ex)
        {
            throw Lose(ex);
        }
        catch (IOException ex)
        {
            throw _lost = ex;
        }
    }

    /// <summary>
    /// Before a new command is written: the reply a cancelled caller left behind is read to its end.
    /// It may go silent for <see cref="AbandonedReplyIdleTimeout"/>, counted from the cancel or from
    /// its last byte, so a download that is still arriving is not cut; past that the link is lost.
    /// </summary>
    private async ValueTask SettleAbandonedReplyAsync(CancellationToken ct)
    {
        if (_abandoned is null)
        {
            if (!_replyOwed) return;

            // A request went out and nothing started reading its reply. Read it as either shape.
            _abandoned = PtpIpFraming.ReadDataAndResponseAsync(Replies, ResponseBuffer(_response.Length), CancellationToken.None);
            _abandonedAt = _time.GetTimestamp();
        }

        var reading = _abandoned;
        while (!reading.IsCompleted)
        {
            var since = Math.Max(_abandonedAt, Replies.LastReadTimestamp);
            var left = AbandonedReplyIdleTimeout - _time.GetElapsedTime(since);
            if (left <= TimeSpan.Zero)
            {
                throw Lose(new TimeoutException(
                    $"the reply to a cancelled command went silent for {Seconds(AbandonedReplyIdleTimeout)}"));
            }

            using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(reading, Task.Delay(left, _time, wake.Token));
            await wake.CancelAsync();
            ct.ThrowIfCancellationRequested();
        }

        _abandoned = null;
        if (reading.IsCompletedSuccessfully)
        {
            _replyOwed = false;
            return;
        }

        var failure = reading.Exception?.InnerException;
        throw failure switch
        {
            IOException io => _lost = io,
            null => Lose(new TimeoutException("the reply to a cancelled command was never read")),
            _ => Lose(failure),
        };
    }

    private async ValueTask FlushPendingCommandAsync(bool dataOut)
    {
        if (_pendingCommand is not { } command) return;
        _pendingCommand = null;
        await WriteAsync(PtpIpFraming.OperationRequest(command, dataOut));
    }

    /// <summary>
    /// Writes a whole request. Not cancellable: half a request on the wire is a stream nothing can
    /// recover, where a whole one only owes a reply. A write that cannot finish within the reply's
    /// own silence limit is a lost link.
    /// </summary>
    private async ValueTask WriteAsync(byte[] packets)
    {
        _replyOwed = true;
        try
        {
            await _commandStream!.WriteAsync(packets, CancellationToken.None).AsTask().WaitAsync(ReplyIdleTimeout, _time);
        }
        catch (TimeoutException ex)
        {
            throw Lose(ex);
        }
        catch (IOException ex)
        {
            throw _lost = ex;
        }
    }

    public async ValueTask<int> ReceiveEventAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_eventStream is null) throw new InvalidOperationException("Transport not connected.");

        if (!_eventStream.DataAvailable)
            return 0;

        var buf = new byte[buffer.Length + PtpIpHeaderSize];
        int read = await ReadPtpIpPacketAsync(_eventStream, buf, ct);
        if (read <= PtpIpHeaderSize) return 0;

        int payloadLen = read - PtpIpHeaderSize;
        buf.AsSpan(PtpIpHeaderSize, payloadLen).CopyTo(buffer.Span);
        return payloadLen;
    }

    private static async Task<int> ReadPtpIpPacketAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        // Read 4-byte length header first
        int headerRead = 0;
        while (headerRead < 4)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(headerRead, 4 - headerRead), ct);
            if (n == 0) return 0;
            headerRead += n;
        }

        uint packetLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if (packetLength > (uint)buffer.Length)
            throw new IOException($"PTP/IP packet too large: {packetLength} bytes");

        // Read remaining bytes
        int totalRead = 4;
        while (totalRead < (int)packetLength)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(totalRead, (int)packetLength - totalRead), ct);
            if (n == 0) break;
            totalRead += n;
        }

        return totalRead;
    }

    private byte[] BuildInitCommandRequest()
    {
        var nameBytes = Encoding.Unicode.GetBytes(_clientName + '\0');
        int length = PtpIpHeaderSize + 16 + nameBytes.Length + 4; // header + GUID + name + version
        var buf = new byte[length];

        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)PtpIpPacketType.InitCommandRequest);
        _clientGuid.ToByteArray().CopyTo(buf.AsSpan(8));
        nameBytes.CopyTo(buf.AsSpan(24));
        // PTP/IP version 1.0 (minor=0, major=1 as uint32 LE → 0x00010000)
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24 + nameBytes.Length), 0x00010000);

        return buf;
    }

    public async ValueTask DisposeAsync()
    {
        await _disposing.CancelAsync();
        await CloseAsync();
    }

    // Each field is taken out before it is closed: a dispose and the connect it ends both come here.
    private async ValueTask CloseAsync()
    {
        if (Interlocked.Exchange(ref _commandStream, null) is { } commandStream) await commandStream.DisposeAsync();
        if (Interlocked.Exchange(ref _eventStream, null) is { } eventStream) await eventStream.DisposeAsync();
        Interlocked.Exchange(ref _commandClient, null)?.Dispose();
        Interlocked.Exchange(ref _eventClient, null)?.Dispose();
        _replies = null;
        _pendingCommand = null;
        _abandoned = null;
        _replyOwed = false;
    }
}
