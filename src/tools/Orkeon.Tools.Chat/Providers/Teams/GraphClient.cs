using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orkeon.Tools.Chat.Auth;
using Orkeon.Tools.Chat.Configuration;
using Orkeon.Tools.Chat.Constants;

namespace Orkeon.Tools.Chat.Providers.Teams;

/// <summary>
/// One account's HTTP conversation with Microsoft Graph. The token goes to the account's Graph
/// host over HTTPS and nowhere else; addresses are built here from a relative path, and a paging
/// link only ever contributes its paging token. A 401 is answered once with another token, a 429
/// waits for <c>Retry-After</c> when it is short. A write is never repeated once it may have been done.
/// </summary>
internal sealed class GraphClient
{
    private const string SpeakersNotAllowed = "SpeakerAttributionNotAllowed";
    private const string TranscriptsDisabled = "GraphAccessToTranscriptsDisabled";
    private const string ApiName = "Microsoft Graph";
    private const string MayHaveBeenPosted =
        " The message may have been posted all the same: read the place before sending it again.";

    private static readonly string[] PagingNames = ["$skiptoken", "$skip"];

    private readonly Func<HttpClient> _http;
    private readonly ResolvedChatAccount _account;
    private readonly ChatCredentialProvider _credentials;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pauses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the client of <paramref name="account"/>.</summary>
    public GraphClient(Func<HttpClient> http, ResolvedChatAccount account, ChatCredentialProvider credentials, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(time);
        _http = http;
        _account = account;
        _credentials = credentials;
        _time = time;
    }

    /// <summary>The account.</summary>
    public ResolvedChatAccount Account => _account;

    /// <summary>One id as a path segment.</summary>
    public static string Segment(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return Uri.EscapeDataString(id);
    }

    /// <summary>GETs a JSON object. <paramref name="permission"/> is what a 403 answer names.</summary>
    public Task<JsonElement> GetAsync(string path, string permission, CancellationToken cancellationToken, bool eventual = false) =>
        SendAsync(new GraphCall(HttpMethod.Get, path, null, permission, eventual), cancellationToken);

    /// <summary>GETs a text, in one of the formats of <paramref name="accept"/>.</summary>
    public Task<string> GetTextAsync(string path, string accept, string permission, CancellationToken cancellationToken) =>
        SendTextAsync(new GraphCall(HttpMethod.Get, path, null, permission, Eventual: false, Accept: accept), cancellationToken);

    /// <summary>POSTs a question, such as a search: nothing is written, and an answer that is not JSON is a failure.</summary>
    public Task<JsonElement> QueryAsync(string path, JsonNode body, string permission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return SendAsync(new GraphCall(HttpMethod.Post, path, body.ToJsonString(), permission, Eventual: false, Writes: false), cancellationToken);
    }

    /// <summary>
    /// POSTs a JSON body. An answer that cannot be read as JSON is an empty object: the request was
    /// accepted, and reporting a failure would invite a second one.
    /// </summary>
    /// <remarks><paramref name="doubt"/> is what a failure says when the write may have been done.</remarks>
    public Task<JsonElement> PostAsync(string path, JsonNode body, string permission, CancellationToken cancellationToken, string doubt = MayHaveBeenPosted)
    {
        ArgumentNullException.ThrowIfNull(body);
        return SendAsync(new GraphCall(HttpMethod.Post, path, body.ToJsonString(), permission, Eventual: false, Doubt: doubt), cancellationToken);
    }

    /// <summary>A write whose answer holds nothing. <paramref name="doubt"/> is what a failure says when it may have been done.</summary>
    public Task WriteAsync(HttpMethod method, string path, JsonNode? body, string permission, string doubt, CancellationToken cancellationToken) =>
        SendAsync(new GraphCall(method, path, body?.ToJsonString(), permission, Eventual: false, Doubt: doubt), cancellationToken);

    /// <summary>
    /// The paging parameters of a page's next link, percent-encoded as a query fragment, or null on
    /// the last page. Nothing else of the link is kept, and a link to another host is refused.
    /// </summary>
    public string? NextPage(JsonElement page)
    {
        if (GraphJson.Text(page, "@odata.nextLink") is not { Length: > 0 } link)
            return null;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var address) || !IsApiAddress(address))
            throw new ChatToolException(ChatErrorCode.ServerError, $"{ApiName} handed out a paging link to another host; refusing it.");
        return PagingFragment(address.Query)
            ?? throw new ChatToolException(ChatErrorCode.ServerError, $"{ApiName} handed out a paging link without a paging token.");
    }

    /// <summary>The paging parameters of <paramref name="query"/>, encoded again; null when it has none.</summary>
    internal static string? PagingFragment(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var kept = new List<string>();
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var cut = pair.IndexOf('=', StringComparison.Ordinal);
            if (cut <= 0)
                continue;
            var written = Uri.UnescapeDataString(pair[..cut]);
            var name = PagingNames.FirstOrDefault(known => string.Equals(known, written, StringComparison.OrdinalIgnoreCase));
            if (name is not null)
                kept.Add($"{name}={Uri.EscapeDataString(Uri.UnescapeDataString(pair[(cut + 1)..].Replace('+', ' ')))}");
        }

        return kept.Count == 0 ? null : string.Join('&', kept);
    }

    private bool IsApiAddress(Uri address) =>
        address.IsAbsoluteUri
        && address.Scheme == Uri.UriSchemeHttps
        && address.IsDefaultPort
        && string.Equals(address.Host, _account.ApiBase.Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>One request to the API: what is sent, what a 403 names, and how a failure is worded.</summary>
    /// <param name="Method">The HTTP method.</param>
    /// <param name="Path">The path under the API base.</param>
    /// <param name="Body">The JSON body, or null.</param>
    /// <param name="Permission">What a 403 answer names.</param>
    /// <param name="Eventual">Whether the call asks for eventual consistency.</param>
    /// <param name="Doubt">What a failure says when the write may have been done.</param>
    /// <param name="Accept">The media type asked for, or empty for JSON.</param>
    /// <param name="Writes">Whether the call may have changed something; a method other than GET unless stated.</param>
    private readonly record struct GraphCall(
        HttpMethod Method, string Path, string? Body, string Permission, bool Eventual, string Doubt = "", bool? Writes = null, string Accept = "")
    {
        public bool IsWrite => Writes ?? Method != HttpMethod.Get;
    }

    private async Task<JsonElement> SendAsync(GraphCall call, CancellationToken cancellationToken) =>
        ReadJson(await SendTextAsync(call, cancellationToken).ConfigureAwait(false), call.IsWrite);

    private async Task<string> SendTextAsync(GraphCall call, CancellationToken cancellationToken)
    {
        var address = new Uri(_account.ApiBase, call.Path);
        if (!IsApiAddress(address) || !address.AbsolutePath.StartsWith(_account.ApiBase.AbsolutePath, StringComparison.Ordinal))
            throw new ChatToolException(ChatErrorCode.InvalidRequest, $"Refusing to send the account's token to an address outside {ApiName}.");

        var key = $"{call.Method} {address.AbsolutePath}";
        RefuseWhilePaused(key);
        string? refused = null;
        var waited = false;
        while (true)
        {
            var token = await _credentials.GetAccessTokenAsync(_account, cancellationToken, refused).ConfigureAwait(false);
            using var response = await SendOnceAsync(call, address, token, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // The refused token may have been revoked, or replaced in the store by a new sign-in.
            if (response.StatusCode == HttpStatusCode.Unauthorized && refused is null)
            {
                refused = token;
                continue;
            }

            // A 429 refuses the request before anything is done: a write may be repeated too.
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var pause = RetryAfter(response);
                _pauses[key] = _time.GetUtcNow() + pause;
                if (!waited && pause <= ChatDefaults.MaxThrottleWait)
                {
                    waited = true;
                    await Task.Delay(pause, _time, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw Throttled(pause);
            }

            throw await DescribeAsync(response, call.Doubt, call.Permission, cancellationToken).ConfigureAwait(false);
        }
    }

    private void RefuseWhilePaused(string key)
    {
        if (!_pauses.TryGetValue(key, out var until))
            return;
        var left = until - _time.GetUtcNow();
        if (left > TimeSpan.Zero)
            throw Throttled(left);
        _pauses.TryRemove(new KeyValuePair<string, DateTimeOffset>(key, until));
    }

    private static ChatToolException Throttled(TimeSpan pause) => new(
        ChatErrorCode.Throttled,
        string.Create(CultureInfo.InvariantCulture, $"{ApiName} limits the rate of requests here: retry in {Math.Ceiling(pause.TotalSeconds)} s. This request was refused before it was carried out."));

    private TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var pause = header?.Delta ?? (header?.Date - _time.GetUtcNow()) ?? ChatDefaults.DefaultThrottleWait;
        return pause < TimeSpan.Zero ? TimeSpan.Zero : pause;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(GraphCall call, Uri address, string token, CancellationToken cancellationToken)
    {
        var (body, eventual, accept, doubt, isWrite) = (call.Body, call.Eventual, call.Accept, call.Doubt, call.IsWrite);
        using var request = new HttpRequestMessage(call.Method, address);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (eventual)
            request.Headers.Add("ConsistencyLevel", "eventual");
        if (accept.Length > 0)
            request.Headers.Accept.ParseAdd(accept);

        try
        {
            return accept.Length == 0
                ? await _http().SendAsync(request, cancellationToken).ConfigureAwait(false)
                : await SendBoundedAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw isWrite
                ? new ChatToolException(ChatErrorCode.ServerError, $"{ApiName} answered more than can be read.{doubt}", ex)
                : new ChatToolException(ChatErrorCode.NotSupportedByAccount, "The text is too long to be read.", ex);
        }
        catch (HttpRequestException ex)
        {
            // Only these failures come before a byte of the request has left.
            var unsent = ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError;
            throw new ChatToolException(
                ChatErrorCode.ServerError,
                $"{ApiName} could not be reached: {ex.Message}.{(unsent ? string.Empty : doubt)}",
                ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ChatToolException(
                ChatErrorCode.ServerError,
                !isWrite ? $"{ApiName} did not answer in time; retry later." : $"{ApiName} did not answer in time.{doubt}",
                ex);
        }
    }

    // The client's own time limit ends at the headers here, so it is set again for the whole.
    private async Task<HttpResponseMessage> SendBoundedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var http = _http();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(http.Timeout);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        try
        {
            await response.Content.LoadIntoBufferAsync(ChatDefaults.MaxTranscriptBytes, limit.Token).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static JsonElement ReadJson(string text, bool isWrite)
    {
        try
        {
            var json = JsonElement.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            if (json.ValueKind == JsonValueKind.Object)
                return json;
        }
        catch (JsonException) when (isWrite)
        {
            // Accepted all the same: the caller reports a message without its id.
        }
        catch (JsonException ex)
        {
            throw new ChatToolException(ChatErrorCode.ServerError, $"{ApiName} answered something that is not JSON.", ex);
        }

        return JsonElement.Parse("{}");
    }

    private async Task<ChatToolException> DescribeAsync(
        HttpResponseMessage response, string doubt, string permission, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var detail = GraphJson.Error(body);
        var status = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            switch (GraphJson.InnerErrorCode(body))
            {
                case TranscriptsDisabled:
                    return new ChatToolException(
                        ChatErrorCode.ConsentMissing,
                        $"The tenant does not let applications read meeting transcripts: a Teams administrator changes that setting, signing in again does not ({detail}).");
                case SpeakersNotAllowed:
                    return new ChatToolException(ChatErrorCode.NotSupportedByAccount, $"The tenant does not let applications read who speaks in a transcript ({detail}).");
                default:
                    break;
            }
        }

        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new ChatToolException(
                ChatErrorCode.SignInRequired,
                $"{ApiName} refused the token. {ChatCredentialProvider.LoginHint(_account)} ({detail})"),
            HttpStatusCode.Forbidden => new ChatToolException(
                ChatErrorCode.ConsentMissing,
                _account.IsApplication
                    ? $"{ApiName} denied this to chat account '{_account.Name}': its application lacks the {ChatScopes.OfApplication(permission)} application permission, which a tenant administrator grants{AccessPolicy(permission)} ({detail})."
                    : $"{ApiName} denied this to chat account '{_account.Name}': the signed-in user may not do it, or the application lacks the {permission} permission, which {Grantor(permission)} ({detail})."),
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new ChatToolException(
                ChatErrorCode.NotFound,
                $"{ApiName} found no such place, message or person, or the account cannot see it: list again ({detail})."),
            HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge => new ChatToolException(
                ChatErrorCode.InvalidRequest, $"{ApiName} refused the request as malformed ({detail})."),
            _ => new ChatToolException(
                ChatErrorCode.ServerError,
                string.Create(CultureInfo.InvariantCulture, $"{ApiName} answered HTTP {status} ({detail}).{(status >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout ? doubt : string.Empty)}")),
        };
    }

    private static string AccessPolicy(string permission) => permission is ChatScopes.OnlineMeetingsRead or ChatScopes.TranscriptRead
        ? ", or no application access policy lets it read the meetings of who organizes this one"
        : string.Empty;

    private string Grantor(string permission) => ChatScopes.NeedsAdministrator(permission)
        ? "a tenant administrator grants"
        : $"the user grants by signing in again (`orkeon chat login {_account.Name}`)";
}
