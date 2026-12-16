namespace Streamlabs.SocketClient.InternalExtensions;

internal static class SafeLog
{
    /// <summary>
    /// Runs a logging call and swallows any exception from it.
    /// A broken logging provider must never break the connection handling.
    /// </summary>
    public static void Try(Action log)
    {
        try
        {
            log();
        }
#pragma warning disable RCS1075 // Intentional: there is nowhere left to report a failing logger.
        catch (Exception)
        {
            // Nothing sensible left to do, the logger itself is failing.
        }
#pragma warning restore RCS1075
    }
}
