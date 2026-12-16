namespace Streamlabs.SocketClient.Transport;

/// <summary>
/// Exponential backoff with jitter, so many clients don't reconnect in lockstep after an outage.
/// </summary>
internal static class ReconnectBackoff
{
    private const int MaxExponent = 30;

    /// <summary>
    /// The largest delay supported by <see cref="Task.Delay(TimeSpan)"/> and timers on every target framework.
    /// </summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(int.MaxValue);

    /// <summary>
    /// Clamps a delay to the range supported by <see cref="Task.Delay(TimeSpan)"/>.
    /// </summary>
    public static TimeSpan Clamp(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return delay > MaxDelay ? MaxDelay : delay;
    }

    /// <summary>
    /// Computes the delay before the next connection attempt.
    /// </summary>
    /// <param name="attempt">Zero based number of consecutive failed attempts.</param>
    /// <param name="min">The base delay.</param>
    /// <param name="max">The maximum delay.</param>
    /// <param name="random">A random value in the range [0, 1).</param>
    public static TimeSpan Compute(int attempt, TimeSpan min, TimeSpan max, double random)
    {
        var exponent = Math.Min(Math.Max(attempt, 0), MaxExponent);
        var baseMs = Math.Min(max.TotalMilliseconds, min.TotalMilliseconds * Math.Pow(2, exponent));

        // +/- 50% jitter
        var jittered = baseMs * (0.5 + random);
        var result = Math.Min(Math.Min(max.TotalMilliseconds, MaxDelay.TotalMilliseconds), Math.Max(0, jittered));
        return TimeSpan.FromMilliseconds(result);
    }
}
