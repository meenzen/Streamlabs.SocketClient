namespace Streamlabs.SocketClient.InternalExtensions;

internal static class CancellationTokenSourceExtensions
{
    /// <summary>
    /// Uses <c>CancelAsync</c> where available, so cancellation callbacks don't run synchronously on the caller.
    /// </summary>
    public static Task CancelCompatAsync(this CancellationTokenSource source)
    {
#if NET8_0_OR_GREATER
        return source.CancelAsync();
#else
        source.Cancel();
        return Task.CompletedTask;
#endif
    }
}
