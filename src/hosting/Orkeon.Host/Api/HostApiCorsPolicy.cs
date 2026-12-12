using System.Collections.Frozen;
using System.Collections.Specialized;

namespace Orkeon.Host.Api;

/// <summary>
/// What the host API answers a browser (issue #547), decided from the request headers alone so it is testable without a
/// listener. Disabled (no origin listed), it decides nothing: no header, no preflight. Enabled, it never echoes an origin
/// the list does not hold, never writes <c>Access-Control-Allow-Credentials</c>, and adds <c>Vary: Origin</c> to every
/// answer to a request that carries an <c>Origin</c>.
/// </summary>
internal sealed class HostApiCorsPolicy
{
    /// <summary>How long a browser may reuse a preflight answer, in seconds.</summary>
    public const int MaxAgeSeconds = 600;

    internal const string AllowMethods = "GET, POST";
    internal const string AllowHeaders = "Authorization, Content-Type, Last-Event-ID, Accept";
    internal const string ExposeHeaders = "Retry-After";

    private readonly FrozenSet<string> _origins;
    private readonly bool _allowPrivateNetwork;

    public HostApiCorsPolicy(HostApiCorsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _origins = options.AllowedOrigins
            .Select(entry => CorsOrigin.TryParse(entry, out var origin) ? origin.Value.Serialized : null)
            .OfType<string>()
            .ToFrozenSet(StringComparer.Ordinal);
        _allowPrivateNetwork = options.AllowPrivateNetwork;
    }

    /// <summary>Whether any origin is allowed.</summary>
    public bool Enabled => _origins.Count > 0;

    /// <summary>
    /// Whether the request is a CORS preflight the API answers itself: CORS on, <c>OPTIONS</c>, an <c>Origin</c> and an
    /// <c>Access-Control-Request-Method</c>. A plain <c>OPTIONS</c> goes through the routes as before.
    /// </summary>
    public bool IsPreflight(string method, NameValueCollection headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        return Enabled
            && string.Equals(method, "OPTIONS", StringComparison.Ordinal)
            && headers["Origin"] is not null
            && headers["Access-Control-Request-Method"] is not null;
    }

    /// <summary>
    /// The configured origin the request's <c>Origin</c> names, in its serialised form, or <see langword="null"/>: the value
    /// echoed is always the list's, never the request's text.
    /// </summary>
    public string? Match(string? originHeader)
    {
        if (!Enabled || originHeader is null || originHeader.Contains(',', StringComparison.Ordinal))
            return null;

        return CorsOrigin.TryParse(originHeader, out var origin) && _origins.TryGetValue(origin.Value.Serialized, out var allowed)
            ? allowed
            : null;
    }

    /// <summary>The headers of any non-preflight answer. Empty when CORS is off or the request carries no <c>Origin</c>.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ResponseHeaders(NameValueCollection requestHeaders)
    {
        ArgumentNullException.ThrowIfNull(requestHeaders);
        var originHeader = requestHeaders["Origin"];
        if (!Enabled || originHeader is null)
            return [];

        var allowed = Match(originHeader);
        return allowed is null
            ? [new("Vary", "Origin")]
            :
            [
                new("Access-Control-Allow-Origin", allowed),
                new("Access-Control-Expose-Headers", ExposeHeaders),
                new("Vary", "Origin"),
            ];
    }

    /// <summary>The headers of a preflight answer (<see cref="IsPreflight"/>): only <c>Vary</c> for an origin not listed.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> PreflightHeaders(NameValueCollection requestHeaders)
    {
        ArgumentNullException.ThrowIfNull(requestHeaders);
        var allowed = Match(requestHeaders["Origin"]);
        if (allowed is null)
            return [new("Vary", "Origin")];

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Access-Control-Allow-Origin", allowed),
            new("Access-Control-Allow-Methods", AllowMethods),
            new("Access-Control-Allow-Headers", AllowHeaders),
            new("Access-Control-Max-Age", MaxAgeSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("Vary", "Origin"),
        };
        if (_allowPrivateNetwork
            && string.Equals(requestHeaders["Access-Control-Request-Private-Network"], "true", StringComparison.OrdinalIgnoreCase))
        {
            headers.Add(new("Access-Control-Allow-Private-Network", "true"));
        }

        return headers;
    }
}
