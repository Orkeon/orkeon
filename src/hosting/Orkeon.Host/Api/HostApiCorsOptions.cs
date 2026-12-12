using Orkeon.Infrastructure.AgentCommunication;

namespace Orkeon.Host.Api;

/// <summary>
/// The cross-origin access of the host API (issue #547), bound from <c>Orkeon:Host:Api:Cors</c>. Closed by default: with no
/// origin listed the API writes no <c>Access-Control-*</c> header and answers no preflight, exactly as before the section
/// existed. The A2A listener is not concerned: it is not a browser API.
/// </summary>
internal sealed record HostApiCorsOptions
{
    /// <summary>Configuration section this binds to.</summary>
    public const string SectionName = HostApiOptions.SectionName + ":Cors";

    /// <summary>
    /// The origins a web page may call the API from: each one exact (<c>https://mobile.example.org</c>, a scheme <c>http</c>
    /// or <c>https</c>, a host, an optional port), never a path, a trailing slash or <c>*</c>. Empty: no cross-origin access.
    /// </summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    /// <summary>
    /// Answers a Private Network Access preflight (<c>Access-Control-Request-Private-Network: true</c>) from an allowed origin
    /// with <c>Access-Control-Allow-Private-Network: true</c>: a page served from the internet calling a host on a private
    /// address. Off by default.
    /// </summary>
    public bool AllowPrivateNetwork { get; init; }

    /// <summary>Whether a cross-origin caller is allowed at all.</summary>
    public bool Enabled => AllowedOrigins.Count > 0;

    /// <summary>Refuses a list the API must not honour.</summary>
    /// <param name="security">The API's own security section: CORS needs a header credential.</param>
    /// <exception cref="HostConfigurationException">An entry is not an origin, is <c>*</c>, or no header scheme is declared.</exception>
    public void Validate(HttpSecurityOptions security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (!Enabled)
            return;

        foreach (var entry in AllowedOrigins)
        {
            if (string.Equals(entry?.Trim(), "*", StringComparison.Ordinal))
            {
                throw new HostConfigurationException(
                    $"{SectionName}:AllowedOrigins holds '*': an API that starts crews does not open to every origin. List each origin (https://app.example.org).");
            }

            if (!CorsOrigin.TryParse(entry, out _))
            {
                throw new HostConfigurationException(
                    $"{SectionName}:AllowedOrigins holds '{entry}', which is not an origin: write a scheme (http or https), a host and an optional port, "
                    + "with no path, no trailing slash, no query (https://app.example.org, http://localhost:5173).");
            }
        }

        // Without a header credential the API relies on the browser guard so that no page can drive it: an allowed origin
        // would hand that origin's pages the daemon. A client certificate does not count: a browser presents it on its own.
        var headerScheme = security.AllowedAuthSchemes.Any(scheme =>
            string.Equals(scheme, "ApiKey", StringComparison.OrdinalIgnoreCase) || string.Equals(scheme, "Bearer", StringComparison.OrdinalIgnoreCase));
        if (!headerScheme)
        {
            throw new HostConfigurationException(
                $"{SectionName}:AllowedOrigins is set but {HostApiOptions.SectionName}:Security:AllowedAuthSchemes declares neither ApiKey nor Bearer: "
                + "a cross-origin caller must present a header credential (RequireMutualTls alone does not count, a browser presents its certificate on its own).");
        }
    }
}
