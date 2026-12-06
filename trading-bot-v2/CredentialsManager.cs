using Microsoft.Extensions.Configuration;

/// <summary>
/// Provides the Alpaca API credentials stored in this application's user secrets.
/// </summary>
/// <remarks>
/// Credentials are loaded once when the shared instance is initialized. The user secrets
/// associated with <c>Program</c> must contain <c>Alpaca:Key</c> and <c>Alpaca:Secret</c>.
/// </remarks>
public sealed class CredentialsManager
{
    private static readonly Lazy<CredentialsManager> instance = new(() => new CredentialsManager());
    /// <summary>
    /// Gets the shared instance containing the loaded Alpaca credentials.
    /// </summary>
    public static CredentialsManager Instance => instance.Value;

    /// <summary>
    /// Gets the Alpaca API key identifier from the <c>Alpaca:Key</c> user secret.
    /// </summary>
    public string KeyId { get; }

    /// <summary>
    /// Gets the Alpaca API secret from the <c>Alpaca:Secret</c> user secret.
    /// </summary>
    public string Secret { get; }

    /// <summary>
    /// Loads the required Alpaca credentials from this application's user secrets.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The <c>Alpaca:Key</c> or <c>Alpaca:Secret</c> user secret is missing.
    /// </exception>
    private CredentialsManager()
    {
        var configuration = new ConfigurationBuilder()
            .AddUserSecrets<Program>()
            .Build();

        KeyId = configuration["Alpaca:Key"]
            ?? throw new InvalidOperationException("Missing Alpaca:Key user secret.");

        Secret = configuration["Alpaca:Secret"]
            ?? throw new InvalidOperationException("Missing Alpaca:Secret user secret.");

        if (string.IsNullOrWhiteSpace(KeyId) || string.IsNullOrWhiteSpace(Secret))
            throw new InvalidOperationException("Alpaca:Key and Alpaca:Secret must not be blank.");
    }
}
