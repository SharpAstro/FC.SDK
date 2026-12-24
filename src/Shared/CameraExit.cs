namespace FC.SDK.Hosts;

/// <summary>
/// The end of a console run, for a camera that may be gone by then. Compiled into the diagnostics, and into the tests.
/// </summary>
internal static class CameraExit
{
    /// <summary>
    /// Stops the event pump, closes the session and disposes the camera. A camera that is gone (its cable or its hub pulled,
    /// its battery flat) has no session left to close, and closing it throws. That is logged here and no more, so that what a
    /// run still has to do is done, writing its transcript above all.
    /// </summary>
    public static async Task LetGoAsync(this CanonCamera camera, Action<string> log)
    {
        try
        {
            await camera.StopEventPollingAsync();
            log($"CloseSession = {await camera.CloseSessionAsync()}");
        }
        catch (Exception ex)
        {
            // Of any kind: each transport throws its own for a camera that is gone, and nothing here depends on which.
            log($"CloseSession failed, the camera may be gone ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            await camera.DisposeAsync();
        }
    }
}
