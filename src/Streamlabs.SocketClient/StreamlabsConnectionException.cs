namespace Streamlabs.SocketClient;

/// <summary>
/// Thrown when the connection to the Streamlabs socket API fails or is lost.
/// </summary>
public sealed class StreamlabsConnectionException : Exception
{
    public StreamlabsConnectionException() { }

    public StreamlabsConnectionException(string message)
        : base(message) { }

    public StreamlabsConnectionException(string message, Exception innerException)
        : base(message, innerException) { }
}
