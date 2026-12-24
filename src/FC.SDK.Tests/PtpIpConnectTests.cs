using System.Net.Sockets;
using FC.SDK.Transport;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace FC.SDK.Tests;

/// <summary>
/// How <see cref="PtpIpTransport"/> opens the command connection to a body that is off the network for
/// 10 to 20 s (issue #29), on a scripted network and a fake clock. What real sockets answer depends on
/// the system: Windows sends a refused SYN again for 2 s by itself, so there one plain connect outlives
/// a short absence, and a test of the retry on real sockets passed with no retry at all.
/// </summary>
public class PtpIpConnectTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(50);

    private readonly FakeTimeProvider _time = new();
    private readonly List<TimeSpan> _dialled = [];

    /// <summary>A transport whose every connect gets the answer <paramref name="answer"/> has for its number, from 1.</summary>
    private PtpIpTransport Transport(Func<int, CancellationToken, Task<TcpClient>> answer)
    {
        var start = _time.GetTimestamp();
        return new PtpIpTransport("camera", timeProvider: _time)
        {
            Dial = (_, _, ct) =>
            {
                _dialled.Add(_time.GetElapsedTime(start));
                return answer(_dialled.Count, ct);
            },
        };
    }

    private static Task<TcpClient> Fails(SocketError error) => Task.FromException<TcpClient>(new SocketException((int)error));

    /// <summary>Nobody there: nothing comes back until the attempt is cut.</summary>
    private static Task<TcpClient> Silence(CancellationToken ct)
    {
        var never = new TaskCompletionSource<TcpClient>();
        ct.Register(() => never.TrySetCanceled(ct));
        return never.Task;
    }

    private static double[] Seconds(IEnumerable<TimeSpan> times) => [.. times.Select(t => t.TotalSeconds)];

    /// <summary>Moves the clock until the connect is over, one way or the other, and answers how long that took.</summary>
    private TimeSpan RunToItsEnd(Task connecting, TimeSpan step)
    {
        var took = _time.Pump(connecting, step, budget: TimeSpan.FromSeconds(60));
        connecting.IsCompleted.ShouldBeTrue("the connect was still waiting after 60 s of its own clock");
        return took;
    }

    /// <summary>
    /// A connect that something else ended, with the clock standing still. The bound is real time and
    /// only for the connect that was not ended: it fails the test instead of hanging it.
    /// </summary>
    private static Task Ended(Task connecting) => connecting.WaitAsync(TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData(SocketError.ConnectionRefused)]
    [InlineData(SocketError.TimedOut)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.HostDown)]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.NetworkDown)]
    public async Task AFailureThatMeansNobodyIsThereIsTriedAgainOnceASecond(SocketError error)
    {
        using var back = new TcpClient();
        await using var transport = Transport((attempt, _) => attempt < 4 ? Fails(error) : Task.FromResult(back));

        var connecting = transport.ConnectCommandAsync(TestContext.Current.CancellationToken);
        RunToItsEnd(connecting, Step);

        (await connecting).ShouldBeSameAs(back);
        Seconds(_dialled).ShouldBe([0, 1, 2, 3]);
    }

    /// <summary>The case of a body off the network, on Windows and Linux: no answer at all.</summary>
    [Fact]
    public async Task AnAttemptNobodyAnswersIsCutAfterTwoSecondsAndTriedAgain()
    {
        using var back = new TcpClient();
        await using var transport = Transport((attempt, ct) => attempt < 4 ? Silence(ct) : Task.FromResult(back));

        var connecting = transport.ConnectCommandAsync(TestContext.Current.CancellationToken);
        RunToItsEnd(connecting, Step);

        (await connecting).ShouldBeSameAs(back);
        Seconds(_dialled).ShouldBe([0, 2, 4, 6]);
    }

    /// <summary>
    /// With nobody there for the whole budget the connect fails as an <see cref="IOException"/> that says
    /// how often it tried and what to do, never as the socket's own exception.
    /// </summary>
    [Theory]
    [InlineData(false, 15)]
    [InlineData(true, 30)]
    public async Task AConnectNobodyAcceptsFailsAtItsBudgetAsAnIOException(bool refused, int attempts)
    {
        await using var transport = Transport((_, ct) => refused ? Fails(SocketError.ConnectionRefused) : Silence(ct));

        var connecting = transport.ConnectAsync(TestContext.Current.CancellationToken);
        var took = RunToItsEnd(connecting, Step);

        var failed = await Should.ThrowAsync<IOException>(() => connecting);
        took.ShouldBe(TimeSpan.FromSeconds(30));
        failed.Message.ShouldContain($"({attempts} attempts)");
        failed.Message.ShouldContain("off the network");
        transport.IsConnected.ShouldBeFalse();
    }

    /// <summary>
    /// The budget may run out during the pause between two attempts, and a timer always fires a little
    /// late, so the time left is then below zero. That is the end of the budget like any other: it used
    /// to reach the next attempt as its timeout, which a <see cref="CancellationTokenSource"/> refuses
    /// (or, at one millisecond, takes for "never").
    /// </summary>
    [Fact]
    public async Task ABudgetThatRunsOutBetweenTwoAttemptsIsTheSameFailure()
    {
        // The clock moves 70 ms at a time, so every timer is up to 70 ms late: the pause after the
        // second attempt is due at 1.5 s, the end of the budget, and ends at 1.54 s.
        await using var transport = new PtpIpTransport("camera", timeProvider: _time)
        {
            Dial = (_, _, ct) => Silence(ct),
            ConnectAttempt = TimeSpan.FromMilliseconds(100),
            ConnectBudget = TimeSpan.FromSeconds(1.5),
        };

        var connecting = transport.ConnectAsync(TestContext.Current.CancellationToken);
        RunToItsEnd(connecting, step: TimeSpan.FromMilliseconds(70));

        var failed = await Should.ThrowAsync<IOException>(() => connecting);
        failed.Message.ShouldContain("(2 attempts)");
    }

    /// <summary>Asking again does not help with a host name nobody knows, so that fails at once and says at which step.</summary>
    [Fact]
    public async Task AHostNameNobodyKnowsFailsAtOnceAndNamesTheStep()
    {
        await using var transport = Transport((_, _) => Fails(SocketError.HostNotFound));

        var failed = await Should.ThrowAsync<IOException>(() => transport.ConnectAsync(TestContext.Current.CancellationToken));

        failed.Message.ShouldContain("opening the command connection");
        failed.InnerException.ShouldBeOfType<SocketException>();
        _dialled.Count.ShouldBe(1);
    }

    /// <summary>The caller's token ends the retrying at once, as a cancellation: in the pause, or in an attempt.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task TheCallersTokenEndsTheConnectRetries(bool inThePause, int attempts)
    {
        using var gaveUp = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var transport = Transport((_, ct) => inThePause ? Fails(SocketError.ConnectionRefused) : Silence(ct));

        // At 0.5 s of the pause that follows a refusal, or at 0.5 s of the second attempt.
        var connecting = transport.ConnectAsync(gaveUp.Token);
        _time.Pump(connecting, Step, budget: TimeSpan.FromSeconds(inThePause ? 0.5 : 2.5));
        connecting.IsCompleted.ShouldBeFalse();
        await gaveUp.CancelAsync();

        var ended = await Should.ThrowAsync<OperationCanceledException>(() => Ended(connecting));
        ended.CancellationToken.ShouldBe(gaveUp.Token);
        _time.Advance(TimeSpan.FromSeconds(60));
        _dialled.Count.ShouldBe(attempts, "nothing may dial after the caller gave up");
    }

    /// <summary>
    /// Disposing the transport ends a connect in progress. It used to go on trying: a body that came back
    /// within the budget then got a connection request from a transport nobody had any more, on a
    /// connection nothing would close (review of #69).
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task DisposingTheTransportEndsTheConnect(bool inThePause, int attempts)
    {
        var transport = Transport((_, ct) => inThePause ? Fails(SocketError.ConnectionRefused) : Silence(ct));

        var connecting = transport.ConnectAsync(TestContext.Current.CancellationToken);
        _time.Pump(connecting, Step, budget: TimeSpan.FromSeconds(inThePause ? 0.5 : 2.5));
        connecting.IsCompleted.ShouldBeFalse();
        await transport.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(() => Ended(connecting));
        _time.Advance(TimeSpan.FromSeconds(60));
        _dialled.Count.ShouldBe(attempts, "nothing may dial after the transport was disposed");
        await Should.ThrowAsync<ObjectDisposedException>(() => transport.ConnectAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A connection that comes through just as the transport is disposed is closed, not kept.</summary>
    [Fact]
    public async Task AConnectionThatArrivesAfterTheDisposeIsClosed()
    {
        using var late = new TcpClient();
        var arrives = new TaskCompletionSource<TcpClient>();
        var transport = Transport((_, _) => arrives.Task);

        var connecting = transport.ConnectAsync(TestContext.Current.CancellationToken);
        await transport.DisposeAsync();
        arrives.SetResult(late);

        await Should.ThrowAsync<ObjectDisposedException>(() => Ended(connecting));
        late.Client.ShouldBeNull("the connection was left open");
    }
}
