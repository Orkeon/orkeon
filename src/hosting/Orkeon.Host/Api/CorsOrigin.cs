using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Orkeon.Host.Api;

/// <summary>
/// A web origin (RFC 6454): a scheme <c>http</c> or <c>https</c>, a host and a port, parsed strictly from the text an
/// <c>Origin</c> header or a configuration entry carries. Scheme and host compare case-insensitively (their serialisation
/// is lowercase), the port numerically with the scheme's default left out. No normalisation beyond that: no trailing dot
/// dropped, no IP form rewritten, no Unicode host accepted (a browser sends the punycode form).
/// </summary>
internal readonly record struct CorsOrigin
{
    private const int MaxLength = 2048;

    private CorsOrigin(string serialized) => Serialized = serialized;

    /// <summary>The origin as a browser serialises it: lowercase scheme and host, the port only when not the default.</summary>
    public string Serialized { get; }

    /// <summary>Parses <paramref name="text"/> as one origin, refusing anything else (a path, a slash, a query, user info, <c>null</c>).</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out CorsOrigin? origin)
    {
        origin = null;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
            return false;

        int defaultPort;
        string scheme;
        string rest;
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            (scheme, defaultPort, rest) = ("https", 443, text[8..]);
        }
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            (scheme, defaultPort, rest) = ("http", 80, text[7..]);
        }
        else
        {
            return false;
        }

        string host;
        string? portText;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']', StringComparison.Ordinal);
            if (close < 2)
                return false;
            host = rest[..(close + 1)];
            if (!IsIpv6Literal(host.AsSpan(1, host.Length - 2)))
                return false;
            var after = rest[(close + 1)..];
            if (after.Length == 0)
                portText = null;
            else if (after[0] == ':')
                portText = after[1..];
            else
                return false;
        }
        else
        {
            var colon = rest.IndexOf(':', StringComparison.Ordinal);
            host = colon < 0 ? rest : rest[..colon];
            portText = colon < 0 ? null : rest[(colon + 1)..];
            if (!IsRegName(host))
                return false;
        }

        var port = defaultPort;
        if (portText is not null)
        {
            if (portText.Length is 0 or > 5 || !portText.All(char.IsAsciiDigit)
                || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                return false;
            }
        }

        // The host is ASCII (checked above): its serialisation is lowercase, as a browser sends it.
        var lower = string.Create(host.Length, host, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                span[i] = char.ToLowerInvariant(source[i]);
        });
        var serialized = port == defaultPort
            ? $"{scheme}://{lower}"
            : $"{scheme}://{lower}:{port.ToString(CultureInfo.InvariantCulture)}";
        origin = new CorsOrigin(serialized);
        return true;
    }

    // A DNS name or an IPv4 address: ASCII letters, digits, '-' and '.', nothing else (no '/', '?', '#', '@', '%', space).
    private static bool IsRegName(string host) =>
        host.Length is > 0 and <= 253 && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');

    private static bool IsIpv6Literal(ReadOnlySpan<char> inner)
    {
        foreach (var c in inner)
        {
            if (!(char.IsAsciiHexDigit(c) || c is ':' or '.'))
                return false;
        }

        return inner.Length > 0 && System.Net.IPAddress.TryParse(inner, out var address)
            && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
    }
}
