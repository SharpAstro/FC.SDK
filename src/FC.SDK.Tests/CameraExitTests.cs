using System.Runtime.InteropServices;
using FC.SDK.Hosts;
using FC.SDK.Protocol;
using FC.SDK.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace FC.SDK.Tests;

/// <summary>
/// How a console run ends. A 6D whose hub was pulled during a script's live view ended the program with an unhandled
/// <see cref="IOException"/> from CloseSession (2026-12-24), before the transcript was written.
/// </summary>
public class CameraExitTests
{
    /// <summary>
    /// A camera behind Windows' MTP driver, as both WPD transports reach it. It answers OK to everything, or throws what one
    /// that is gone does.
    /// </summary>
    private sealed class Driver(Exception? gone) : IMtpExtTransport
    {
        public List<ushort> Sent { get; } = [];
        public bool Disposed { get; private set; }
        public bool IsConnected => true;
        public string DeviceId => "fake";
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<(ushort ResponseCode, uint[] ResponseParams)> ExecuteCommandAsync(
            ushort opCode, uint[] @params, CancellationToken ct = default)
        {
            if (gone is not null) throw gone;
            Sent.Add(opCode);
            return Task.FromResult<(ushort, uint[])>(((ushort)PtpResponseCode.OK, []));
        }

        public async Task<(ushort ResponseCode, uint[] ResponseParams, byte[] Data)> ExecuteCommandReadDataAsync(
            ushort opCode, uint[] @params, CancellationToken ct = default)
        {
            var (code, answer) = await ExecuteCommandAsync(opCode, @params, ct);
            return (code, answer, []);
        }

        public Task<(ushort ResponseCode, uint[] ResponseParams)> ExecuteCommandWriteDataAsync(
            ushort opCode, uint[] @params, byte[] data, CancellationToken ct = default) => ExecuteCommandAsync(opCode, @params, ct);

        public ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReceiveEventAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The raw ioctl path's error was read off a pulled 6D. The COM path's was not (issue #20): only its type counts here.</summary>
    [Theory]
    [InlineData("raw ioctl")]
    [InlineData("COM")]
    public async Task A_camera_that_is_gone_is_let_go_of_without_throwing(string route)
    {
        Exception gone = route is "COM"
            ? new COMException("WPD command failed.")
            : new IOException("WPD ioctl failed with Win32 error 995.");
        var driver = new Driver(gone);
        var log = new List<string>();

        await new CanonCamera(driver, NullLogger<CanonCamera>.Instance).LetGoAsync(log.Add);

        log.ShouldHaveSingleItem().ShouldContain(gone.Message);
        driver.Disposed.ShouldBeTrue("the handle must not outlive the camera");
    }

    [Fact]
    public async Task A_camera_that_is_there_has_its_session_closed()
    {
        var driver = new Driver(gone: null);
        var log = new List<string>();

        await new CanonCamera(driver, NullLogger<CanonCamera>.Instance).LetGoAsync(log.Add);

        log.ShouldBe(["CloseSession = OK"]);
        driver.Sent.ShouldContain((ushort)PtpOperationCode.CloseSession);
        driver.Disposed.ShouldBeTrue();
    }
}
