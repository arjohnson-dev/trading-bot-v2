/// <summary>
/// Defines asynchronous connection setup, message reception, and resource cleanup.
/// </summary>
public abstract class ConnectionManager : IDisposable
{
    /// <summary>
    /// Establishes the connection and performs the implementation's connection setup.
    /// </summary>
    /// <param name="cancellationToken">A token used to cancel connection setup.</param>
    /// <returns>A task that completes when connection setup has finished.</returns>
    /// <exception cref="OperationCanceledException">
    /// The operation is canceled through <paramref name="cancellationToken"/>.
    /// </exception>
    public abstract Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Receives the next complete message from the connection.
    /// </summary>
    /// <param name="cancellationToken">A token used to cancel message reception.</param>
    /// <returns>A task whose result contains the received message.</returns>
    /// <exception cref="OperationCanceledException">
    /// The operation is canceled through <paramref name="cancellationToken"/>.
    /// </exception>
    public abstract Task<string> ReceiveMessageAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the resources owned by the connection manager.
    /// </summary>
    public abstract void Dispose();
}
