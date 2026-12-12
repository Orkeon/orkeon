using System.Net;

namespace Orkeon.Host.Api;

/// <summary>The cross-origin side of the host API (issue #547): the headers every answer carries, and the preflight.</summary>
internal sealed partial class HostApiServer
{
    private HostApiCorsPolicy? _cors;

    private HostApiCorsPolicy Cors => _cors ??= new HostApiCorsPolicy(_options.Cors);

    /// <summary>
    /// Sets the CORS headers of the answer before any handler writes, so every route (errors, a 401 and the event stream
    /// included) carries them without knowing about CORS; then answers a preflight itself. True when the request is done.
    /// Off (no origin listed), it touches nothing.
    /// </summary>
    private bool AnswerCors(HttpListenerContext context)
    {
        var cors = Cors;
        if (!cors.Enabled)
            return false;

        var request = context.Request;
        var response = context.Response;
        if (!cors.IsPreflight(request.HttpMethod, request.Headers))
        {
            foreach (var (name, value) in cors.ResponseHeaders(request.Headers))
                response.Headers[name] = value;
            return false;
        }

        // Answered before the authenticator: a browser sends no credential on a preflight. Nothing is read, nothing starts.
        foreach (var (name, value) in cors.PreflightHeaders(request.Headers))
            response.Headers[name] = value;
        response.StatusCode = 204;
        response.ContentLength64 = 0;
        return true;
    }
}
