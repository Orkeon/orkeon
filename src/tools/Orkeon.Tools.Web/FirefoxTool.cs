using System.Diagnostics.CodeAnalysis;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Orkeon.Analysis.Abstractions;
using Orkeon.Analysis.Abstractions.DTOs.Queries;
using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Analysis.Adapters;
using Orkeon.Domain.Attributes;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools;
using Orkeon.Domain.Tools.Security;
using Orkeon.Rag.Abstractions.Interfaces;
using Orkeon.Rag.Abstractions.Models;
using Orkeon.Rag.Loaders;
using Orkeon.Tools.Abstractions.Base;
using Orkeon.Tools.Abstractions.Security;
using Orkeon.Tools.Web.Browser;
using Orkeon.Tools.Web.Firefox;

namespace Orkeon.Tools.Web;

/// <summary>Strongly-typed request for <see cref="FirefoxTool"/>.</summary>
public sealed record FirefoxRequest
{
    /// <summary>Gets the action to perform.</summary>
    [FieldSchema(
        Description = "What to do: navigate (url), back, snapshot (the outline of the page: sections, links, controls, each with a node id), " +
            "read (the text of the page, or of node_id), find (nodes by kind and name, under node_id), search (query: the sections of the page closest in meaning), " +
            "click (node_id), type (node_id, text), " +
            "press (key), evaluate (script), screenshot (save_to_path), " +
            "tabs (the tabs of this agent), new_tab (url, optional), switch_tab (tab), close_tab (tab, the current one by default), close",
        IsRequired = true,
        Enum = ["navigate", "back", "snapshot", "read", "find", "search", "click", "type", "press", "evaluate", "screenshot", "tabs", "new_tab", "switch_tab", "close_tab", "close"])]
    public string Action { get; init; } = "";

    /// <summary>Gets the address <c>navigate</c> or <c>new_tab</c> opens.</summary>
    [FieldSchema(Description = "navigate, new_tab: the http or https address to open", IsRequired = false)]
    [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "What the model wrote: the tool validates it, and says why when it is not an address.")]
    public string? Url { get; init; }

    /// <summary>Gets the id of the node an action applies to.</summary>
    [FieldSchema(Description = "A node id returned by snapshot or find (p1#12). click, type: the element; read: the node to read; find: search under this node", IsRequired = false)]
    public string? NodeId { get; init; }

    /// <summary>Gets the text <c>type</c> writes.</summary>
    [FieldSchema(Description = "type: the text that replaces what the element holds; a line feed presses Enter. Never a secret: the text goes through the conversation", IsRequired = false)]
    public string? Text { get; init; }

    /// <summary>Gets the key <c>press</c> presses.</summary>
    [FieldSchema(Description = "press: a key or a chord on the focused element - Enter, Tab, Escape, ArrowDown, PageDown, a, Control+a, Shift+Tab", IsRequired = false)]
    public string? Key { get; init; }

    /// <summary>Gets the kind of nodes <c>find</c> returns.</summary>
    [FieldSchema(Description = "find: only nodes of this kind", IsRequired = false, Enum = ["section", "link", "control"])]
    public string? Kind { get; init; }

    /// <summary>Gets the text the name of a node <c>find</c> returns holds.</summary>
    [FieldSchema(Description = "find: only nodes whose name holds this text, whatever the case", IsRequired = false)]
    public string? Name { get; init; }

    /// <summary>Gets what <c>search</c> looks for.</summary>
    [FieldSchema(Description = "search: what to look for in the page, in plain words; the sections closest in meaning are returned", IsRequired = false)]
    public string? Query { get; init; }

    /// <summary>Gets the script <c>evaluate</c> runs.</summary>
    [FieldSchema(Description = "evaluate: a JavaScript expression run in the page; its value is returned, a promise is awaited", IsRequired = false)]
    public string? Script { get; init; }

    /// <summary>Gets the virtual path <c>screenshot</c> writes its image to.</summary>
    [FieldSchema(Description = "screenshot: the virtual path the PNG image of the visible part of the page is written to (/output/page.png)", IsRequired = false)]
    public string? SaveToPath { get; init; }

    /// <summary>Gets the most nodes a listing returns.</summary>
    [FieldSchema(Description = "snapshot, find: the most nodes to return (the default is set by the host, 200 at most); search: the most hits (5 by default, 20 at most)", IsRequired = false)]
    public int? MaxNodes { get; init; }

    /// <summary>Gets what a listing or a reading skips.</summary>
    [FieldSchema(Description = "snapshot, find: nodes to skip, to read the next part of a listing; read: characters to skip", IsRequired = false)]
    public int? Offset { get; init; }

    /// <summary>Gets the tab <c>switch_tab</c> drives from now on, or <c>close_tab</c> closes.</summary>
    [FieldSchema(Description = "switch_tab, close_tab: the handle of a tab of this agent (t1, t2), as tabs lists them", IsRequired = false)]
    public string? Tab { get; init; }

    /// <summary>Gets the profile the browser of this run starts with.</summary>
    [FieldSchema(Description = "The profile the browser starts with, at the first action of a run: disposable, or a profile name the host allows; a browser already open keeps its profile", IsRequired = false)]
    public string? Profile { get; init; }
}

/// <summary>Strongly-typed response for <see cref="FirefoxTool"/>.</summary>
public sealed record FirefoxResponse : IBoundedToolResponse
{
    /// <summary>Gets the action that was performed.</summary>
    [ReturnSchema(Description = "The action that was performed")]
    public string Action { get; init; } = "";

    /// <summary>Gets whether the action succeeded.</summary>
    [ReturnSchema(Description = "Whether the action succeeded")]
    public bool Success { get; init; }

    /// <summary>Gets why the action failed.</summary>
    [ReturnSchema(Description = "Why the action failed")]
    public string? Error { get; init; }

    /// <summary>Gets the browser engine that answered.</summary>
    [ReturnSchema(Description = "The browser engine the host runs: firefox, chrome, edge, brave, safari or obscura")]
    public string Engine { get; init; } = "";

    /// <summary>Gets the address of the page shown after the action.</summary>
    [ReturnSchema(Description = "Address of the page shown after the action")]
    [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "The address as the browser reports it, serialized for the model.")]
    public string? Url { get; init; }

    /// <summary>Gets the title of the page shown after the action.</summary>
    [ReturnSchema(Description = "Title of the page shown after the action")]
    public string? Title { get; init; }

    /// <summary>Gets whether more nodes or more text remain than what is returned.</summary>
    [ReturnSchema(Description = "True when more nodes or more text remain: ask again with offset")]
    public bool Truncated { get; init; }

    /// <summary>Gets how many nodes the listing holds in all.</summary>
    [ReturnSchema(Description = "Nodes the listing holds in all, returned or not")]
    public int? TotalNodes { get; init; }

    /// <summary>Gets the nodes of the page the action returns.</summary>
    [ReturnSchema(Description = "Nodes of the page: id, kind (section, link, control), role, name, parent_id (the section or region that holds it), text (the start of a section's text, the target of a link, the value of a control). " +
        "Returned by snapshot and find, and by any action that opened another page: earlier node ids no longer apply then. Absent otherwise")]
    public IReadOnlyList<FirefoxNode>? Nodes { get; init; }

    /// <summary>Gets the text the action read.</summary>
    [ReturnSchema(Description = "read: the text of the page or of the node")]
    public string? Text { get; init; }

    /// <summary>Gets the sections of the page closest in meaning to the query.</summary>
    [ReturnSchema(Description = "search: the sections closest in meaning to the query, best first: node_id (read it, or find under it), score, name, excerpt")]
    public IReadOnlyList<FirefoxHit>? Hits { get; init; }

    /// <summary>Gets the virtual path the screenshot was written to.</summary>
    [ReturnSchema(Description = "screenshot: the virtual path of the image written")]
    public string? SavedPath { get; init; }

    /// <summary>Gets the value the action produced.</summary>
    [ReturnSchema(Description = "evaluate: the value of the script, as text or JSON")]
    public string? Value { get; init; }

    /// <summary>Gets what the dialogs the page opened said.</summary>
    [ReturnSchema(Description = "What the dialogs the page opened during the action said (alert, confirm, prompt); they were dismissed. Absent when none opened")]
    public IReadOnlyList<string>? Dialogs { get; init; }

    /// <summary>Gets the handle of the tab the actions drive now.</summary>
    [ReturnSchema(Description = "The tab the actions drive now (t1, t2): the one a link opened, or the one switched to")]
    public string? Tab { get; init; }

    /// <summary>Gets the tabs of the agent.</summary>
    [ReturnSchema(Description = "tabs: the tabs of this agent, in the order they were opened: id, url, title, current")]
    public IReadOnlyList<FirefoxTabInfo>? Tabs { get; init; }

    /// <summary>Gets the profile the browser runs with.</summary>
    [ReturnSchema(Description = "The profile the browser runs with: disposable, or its name")]
    public string? Profile { get; init; }

    /// <summary>The tool bounds what it returns itself: the nodes by <c>max_nodes</c>, the text by the host's limit.</summary>
    [JsonIgnore]
    public bool AlreadyBounded => true;
}

/// <summary>One node of the semantic graph of a page: a section, a link or a control.</summary>
public sealed record FirefoxNode
{
    /// <summary>Gets the id of the node, the handle actions take.</summary>
    public string Id { get; init; } = "";

    /// <summary>Gets the kind of the node: <c>section</c>, <c>link</c> or <c>control</c>.</summary>
    public string Kind { get; init; } = "";

    /// <summary>Gets the role of the element: <c>h2</c>, <c>navigation</c>, <c>form</c>, <c>button</c>, <c>textbox</c>.</summary>
    public string Role { get; init; } = "";

    /// <summary>Gets the accessible name of the element.</summary>
    public string Name { get; init; } = "";

    /// <summary>Gets the id of the section or region that holds the node; <c>null</c> at the top of the page.</summary>
    public string? ParentId { get; init; }

    /// <summary>Gets the start of a section's text, the target of a link, or the value of a control.</summary>
    public string Text { get; init; } = "";
}

/// <summary>One tab of the agent, as <c>tabs</c> lists it.</summary>
public sealed record FirefoxTabInfo
{
    /// <summary>Gets the handle of the tab.</summary>
    [ReturnSchema(Description = "Handle of the tab, taken by switch_tab and close_tab")]
    public required string Id { get; init; }

    /// <summary>Gets the address the tab shows.</summary>
    [ReturnSchema(Description = "Address the tab shows")]
    [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "The address as the browser reports it, serialized for the model.")]
    public required string Url { get; init; }

    /// <summary>Gets the title of the page the tab shows.</summary>
    [ReturnSchema(Description = "Title of the page the tab shows")]
    public required string Title { get; init; }

    /// <summary>Gets whether the tab is the one the actions drive.</summary>
    [ReturnSchema(Description = "True for the tab the actions drive now")]
    public bool Current { get; init; }
}

/// <summary>One section of a page a semantic search found.</summary>
public sealed record FirefoxHit
{
    /// <summary>Gets the id of the node of the section: <c>read</c> it, or <c>find</c> under it.</summary>
    public string NodeId { get; init; } = "";

    /// <summary>Gets how close the section is to the query, from 0 to 1.</summary>
    public double Score { get; init; }

    /// <summary>Gets the heading of the section; the title of the page for the text before its first heading.</summary>
    public string Name { get; init; } = "";

    /// <summary>Gets the passage of the section that matched.</summary>
    public string Excerpt { get; init; } = "";
}

/// <summary>
/// Drives a browser of its own, the engine the host chose: opens pages, reads them as a semantic graph whose node ids are the
/// handles to click and type, runs scripts and captures the screen. One browser per agent run, started
/// at the first action and closed with the run.
/// </summary>
[ToolContract("browser",
    Name = "browser",
    Description = "Drive the web browser of the host: open a page (navigate), read it as an outline of sections, links and controls (snapshot, find, read), " +
        "find its sections by meaning (search), then act on a node by its id (click, type), press keys, run a script (evaluate) or save a screenshot. " +
        "Tabs of its own are opened, listed, switched and closed (new_tab, tabs, switch_tab, close_tab). " +
        "The browser stays open between calls of the same run, or from one run to the next when the host keeps it; close ends it.",
    Category = "Web Operations")]
public sealed partial class FirefoxTool : ToolBase<FirefoxRequest, FirefoxResponse>
{
    /// <summary>The name of the tool, and the prefix of its search collections whatever name it answers to.</summary>
    internal const string ToolName = "browser";

    /// <summary>The deprecated second name of the tool, removed at the next major version.</summary>
    internal const string DeprecatedName = "firefox";

    internal const string Navigate = "navigate";
    internal const string Back = "back";
    internal const string Snapshot = "snapshot";
    internal const string Read = "read";
    internal const string Find = "find";
    internal const string Search = "search";
    internal const string Click = "click";
    internal const string TypeText = "type";
    internal const string Press = "press";
    internal const string Evaluate = "evaluate";
    internal const string Screenshot = "screenshot";
    internal const string Tabs = "tabs";
    internal const string NewTab = "new_tab";
    internal const string SwitchTab = "switch_tab";
    internal const string CloseTab = "close_tab";
    internal const string Close = "close";

    /// <summary>The most nodes one answer lists, whatever <c>max_nodes</c> asks.</summary>
    internal const int MaxNodesCap = 200;

    private const string Blank = "about:blank";
    private const int MaxNameLength = 100;
    private const int MaxNodeTextLength = 120;
    private const int MaxExcerptLength = 300;
    private const int DefaultHits = 5;
    private const int MaxHits = 20;

    /// <summary>Chunks asked of the search: more than the hits wanted, since one section may hold several.</summary>
    private const int Candidates = 40;

    /// <summary>Metadata of a searched source: the position of its element in the page, <c>page</c> for the page itself.</summary>
    private const string ElementKey = "element";
    private const string PageItself = "page";

    private static readonly string[] s_actions =
        [Navigate, Back, Snapshot, Read, Find, Search, Click, TypeText, Press, Evaluate, Screenshot, Tabs, NewTab, SwitchTab, CloseTab, Close];

    // The actions that only look at the web - opening or choosing a tab shows a page, as navigate does.
    // Every other one, a missing or unknown one included, acts on a page - or, for screenshot, writes a file.
    private static readonly HashSet<string> s_readActions = new(StringComparer.OrdinalIgnoreCase)
    {
        Navigate, Back, Snapshot, Read, Find, Search, Tabs, NewTab, SwitchTab,
    };

    private static readonly Dictionary<string, UniversalNodeKind> s_kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["section"] = UniversalNodeKind.Section,
        ["link"] = UniversalNodeKind.Link,
        ["control"] = UniversalNodeKind.Control,
    };

    private readonly BrowserSessionManager _sessions;
    private readonly bool _ownsSessions;
    private readonly bool _deprecatedName;
    private readonly FirefoxToolOptions _options;
    private readonly BrowserProfilePolicy _profiles;
    private readonly IFileSystemService _fileSystem;
    private readonly IUrlValidator? _urlValidator;
    private readonly IEphemeralCollectionSearch? _search;

    /// <summary>Initializes a new instance of <see cref="FirefoxTool"/> that starts the browser installed on the host.</summary>
    /// <param name="options">Which browser, where it is, whether it shows a window, and the limits of an answer.</param>
    /// <param name="fileSystem">The virtual file system screenshots are written through.</param>
    /// <param name="urlValidator">The policy of the addresses the browser may open; the fail-closed default guard when <see langword="null"/>.</param>
    /// <param name="search">The semantic search of the RAG subsystem; without it every action works but <c>search</c>.</param>
    /// <param name="logger">Optional logger instance.</param>
    public FirefoxTool(
        FirefoxToolOptions options, IFileSystemService fileSystem, IUrlValidator? urlValidator = null,
        IEphemeralCollectionSearch? search = null, ILogger? logger = null)
        : this(BrowserEngines.Create(options, logger), options, fileSystem, urlValidator, search, logger)
    {
    }

    internal FirefoxTool(
        IBrowserEngine engine, FirefoxToolOptions options, IFileSystemService fileSystem,
        IUrlValidator? urlValidator = null, IEphemeralCollectionSearch? search = null,
        ILogger? logger = null, BrowserSessionTimings? timings = null)
        : this(new BrowserSessionManager(engine, options, fileSystem, logger, timings), ownsSessions: true, options, fileSystem, urlValidator, search, logger)
    {
    }

    /// <summary>A tool over the browsers of <paramref name="sessions"/>, which the container registers once and closes with the host.</summary>
    internal FirefoxTool(
        BrowserSessionManager sessions, FirefoxToolOptions options, IFileSystemService fileSystem,
        IUrlValidator? urlValidator = null, IEphemeralCollectionSearch? search = null, ILogger? logger = null,
        bool deprecatedName = false)
        : this(sessions, ownsSessions: false, options, fileSystem, urlValidator, search, logger)
    {
        _deprecatedName = deprecatedName;
    }

    private FirefoxTool(
        BrowserSessionManager sessions, bool ownsSessions, FirefoxToolOptions options, IFileSystemService fileSystem,
        IUrlValidator? urlValidator, IEphemeralCollectionSearch? search, ILogger? logger)
        : base(logger)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(fileSystem);
        _sessions = sessions;
        _ownsSessions = ownsSessions;
        _options = options;
        _fileSystem = fileSystem;
        _urlValidator = urlValidator;
        _search = search;
        _profiles = new BrowserProfilePolicy(options, sessions.Engine);
    }

    /// <inheritdoc/>
    public override string Name => _deprecatedName ? DeprecatedName : base.Name;

    /// <inheritdoc/>
    public override string Description => _deprecatedName
        ? $"Deprecated name of the {ToolName} tool: use {ToolName}. {base.Description}"
        : base.Description;

    /// <summary>The browsers this tool drives: its own, or the host's when the container handed them.</summary>
    internal BrowserSessionManager Sessions => _sessions;

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsSessions)
            _sessions.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>
    /// The most restrictive class the tool can take (<c>click</c>, <c>type</c>, <c>evaluate</c>); a gate
    /// reads the class of each call from <see cref="AccessFor"/>.
    /// </summary>
    public override ToolAccess Access => ToolAccess.Execute;

    /// <inheritdoc />
    /// <remarks>The screenshot's <c>save_to_path</c> is a virtual path (#348).</remarks>
    public override bool UsesFileSystem => true;

    /// <summary>
    /// <see cref="ToolAccess.Read"/> for <c>navigate</c>, <c>back</c>, <c>snapshot</c>, <c>read</c>,
    /// <c>find</c>, <c>search</c>, <c>tabs</c>, <c>new_tab</c> and <c>switch_tab</c>; <see cref="ToolAccess.Edit"/>
    /// for <c>screenshot</c>, which writes a file; <see cref="ToolAccess.Execute"/> for <c>click</c>, <c>type</c>,
    /// <c>press</c>, <c>evaluate</c>, <c>close_tab</c>, <c>close</c> and any unknown or missing action (fail-closed).
    /// </summary>
    /// <param name="arguments">Arguments the model supplied for the call.</param>
    /// <returns>The access class of this call.</returns>
    public override ToolAccess AccessFor(IReadOnlyDictionary<string, object?> arguments)
    {
        var action = StringArgument(arguments, "action", out _)?.Trim();
        if (action is null)
            return ToolAccess.Execute;
        if (s_readActions.Contains(action))
            return ToolAccess.Read;
        return string.Equals(action, Screenshot, StringComparison.OrdinalIgnoreCase) ? ToolAccess.Edit : ToolAccess.Execute;
    }

    /// <inheritdoc />
    protected override string? ValidateTypedRequest(FirefoxRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var supported = string.Join(", ", s_actions);
        if (string.IsNullOrWhiteSpace(request.Action))
            return $"action is required. Supported actions: {supported}";

        var action = Canonical(request.Action);
        if (action is null)
            return $"Unsupported action: {request.Action}. Supported actions: {supported}";

        if (request.MaxNodes is <= 0)
            return "max_nodes must be greater than 0";
        if (request.Offset is < 0)
            return "offset must not be negative";
        if (!string.IsNullOrWhiteSpace(request.NodeId) && !PageSnapshot.TryParseId(request.NodeId.Trim(), out _, out _))
            return $"'{request.NodeId}' is not a node id: node ids come from snapshot and find (p1#12)";

        return ValidateAction(request, action);
    }

    private static string? ValidateAction(FirefoxRequest request, string action)
    {
        return action switch
        {
            Navigate => InvalidUrl(request.Url),
            NewTab => string.IsNullOrWhiteSpace(request.Url) ? null : InvalidUrl(request.Url),
            SwitchTab => Missing(request.Tab, "tab", action),
            Click => Missing(request.NodeId, "node_id", action),
            TypeText => Missing(request.NodeId, "node_id", action) ?? (request.Text is null ? "text is required for action 'type'" : null),
            Press => ValidateKey(request.Key),
            Evaluate => Missing(request.Script, "script", action),
            Search => Missing(request.Query, "query", action),
            Screenshot => Missing(request.SaveToPath, "save_to_path", action),
            Find => ValidateKind(request.Kind),
            _ => null,
        };
    }

    private static string? ValidateKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return "key is required for action 'press'";
        return BrowserKeys.TryParse(key, out _) ? null : $"'{key}' is not a key. {BrowserKeys.Names}";
    }

    private static string? ValidateKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || s_kinds.ContainsKey(kind.Trim()))
            return null;
        return $"Unsupported kind: {kind}. Supported kinds: section, link, control";
    }

    /// <inheritdoc />
    protected override async Task<FirefoxResponse> ExecuteTypedAsync(FirefoxRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = await ExecuteActionAsync(request, cancellationToken).ConfigureAwait(false);
        return response with { Engine = _sessions.Engine.Id };
    }

    private async Task<FirefoxResponse> ExecuteActionAsync(FirefoxRequest request, CancellationToken cancellationToken)
    {
        var action = Canonical(request.Action) ?? request.Action;
        try
        {
            // Refused before any browser starts: a profile the host forbids costs no browser.
            var profile = _profiles.Resolve(request.Profile);
            var named = !string.IsNullOrWhiteSpace(request.Profile);
            if (action == Close)
            {
                var closed = await _sessions.CloseAsync(profile, named, cancellationToken).ConfigureAwait(false);
                return new FirefoxResponse { Action = action, Success = true, Value = closed ? "The browser was closed." : "No browser was open." };
            }

            if (action is Navigate or NewTab && !string.IsNullOrWhiteSpace(request.Url))
            {
                // Refused before any browser starts, as well: an address the policy forbids costs no browser.
                var url = request.Url.Trim();
                if (await RefusalAsync(url, cancellationToken).ConfigureAwait(false) is { } refusal)
                    throw new FirefoxException($"'{url}' was not opened: {refusal}.");
            }

            return await _sessions
                .UseAsync(profile, named, (session, ct) => RunAsync(session, action, request, ct), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IExpectedToolError)
        {
            // What the agent can act on: the browser, when it is still there, was kept as it is.
            return new FirefoxResponse { Action = action, Success = false, Error = ex.Message };
        }
    }

    private static string? Canonical(string action) =>
        Array.Find(s_actions, known => string.Equals(known, action.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string? Missing(string? value, string name, string action) =>
        string.IsNullOrWhiteSpace(value) ? $"{name} is required for action '{action}'" : null;

    private static string? InvalidUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "url is required for action 'navigate'";

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                ? null
                : $"'{url}' is not an absolute http or https address";
    }

    private async Task<FirefoxResponse> RunAsync(
        BrowserSession session, string action, FirefoxRequest request, CancellationToken cancellationToken)
    {
        // What the browser shows was left there by an earlier action - or by the page itself, since: it
        // is checked before anything is read from it or done in it.
        var state = action is Navigate or NewTab or SwitchTab ? null : await GuardAsync(session, cancellationToken).ConfigureAwait(false);
        string? value = null;
        switch (action)
        {
            case Navigate:
                await session.NavigateAsync(request.Url!.Trim(), cancellationToken).ConfigureAwait(false);
                state = null;
                break;
            case NewTab:
                await session.NewTabAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(request.Url))
                    await session.NavigateAsync(request.Url.Trim(), cancellationToken).ConfigureAwait(false);
                break;
            case SwitchTab:
                await session.SwitchTabAsync(request.Tab!.Trim(), cancellationToken).ConfigureAwait(false);
                break;
            case CloseTab:
                await session.CloseTabAsync(string.IsNullOrWhiteSpace(request.Tab) ? null : request.Tab.Trim(), cancellationToken).ConfigureAwait(false);
                state = null;
                break;
            case Back:
                await session.BackAsync(cancellationToken).ConfigureAwait(false);
                state = null;
                break;
            case Click:
                await session.ClickAsync(Known(session).SharedId(request.NodeId!.Trim()), cancellationToken).ConfigureAwait(false);
                state = null;
                break;
            case TypeText:
                await session.TypeAsync(Known(session).SharedId(request.NodeId!.Trim()), request.Text!, cancellationToken).ConfigureAwait(false);
                state = null;
                break;
            case Press:
                if (!BrowserKeys.TryParse(request.Key, out var chord))
                    throw new FirefoxException($"'{request.Key}' is not a key. {BrowserKeys.Names}");
                await session.PressAsync(chord, cancellationToken).ConfigureAwait(false);
                state = null;
                break;
            case Evaluate:
                value = Cut(await session.EvaluateAsync(request.Script!, cancellationToken).ConfigureAwait(false), _options.MaxTextLength);
                state = null;
                break;
        }

        // The action may have led elsewhere - a redirect, a link, a form, a script: where it landed is
        // checked before anything of that page is returned.
        state ??= await GuardAsync(session, cancellationToken).ConfigureAwait(false);
        var response = action switch
        {
            Snapshot => await ListAsync(session, request, fresh: true, cancellationToken).ConfigureAwait(false),
            Find => await ListAsync(session, request, fresh: false, cancellationToken).ConfigureAwait(false),
            Read => await ReadAsync(session, request, cancellationToken).ConfigureAwait(false),
            Search => await SearchAsync(session, request, cancellationToken).ConfigureAwait(false),
            Screenshot => await CaptureAsync(session, request.SaveToPath!.Trim(), cancellationToken).ConfigureAwait(false),
            Tabs => new FirefoxResponse { Tabs = await TabsAsync(session, cancellationToken).ConfigureAwait(false) },
            Navigate or Back => await ListAsync(session, new FirefoxRequest(), fresh: true, cancellationToken).ConfigureAwait(false),
            // An action in the page that opened another one: its outline comes with the answer, since
            // the node ids the agent holds name the page it left.
            _ when session.Page is null => await ListAsync(session, new FirefoxRequest(), fresh: true, cancellationToken).ConfigureAwait(false),
            _ => new FirefoxResponse(),
        };

        return response with
        {
            Action = action,
            Success = true,
            Url = state.Url,
            Title = state.Title,
            Value = value,
            Dialogs = session.TakeDialogs() is { Count: > 0 } dialogs ? dialogs : null,
            Tab = session.CurrentTab,
            Profile = session.Browser.Profile.Name,
        };
    }

    private static async Task<IReadOnlyList<FirefoxTabInfo>> TabsAsync(BrowserSession session, CancellationToken cancellationToken) =>
        [.. (await session.ListTabsAsync(cancellationToken).ConfigureAwait(false))
            .Select(tab => new FirefoxTabInfo { Id = tab.Handle, Url = tab.Url, Title = tab.Title, Current = tab.Current })];

    /// <summary>
    /// The page the browser shows, once its address passed the policy. A page that does not is left
    /// for a blank one, and the action fails.
    /// </summary>
    private async Task<PageState> GuardAsync(BrowserSession session, CancellationToken cancellationToken)
    {
        var state = await session.ReadStateAsync(cancellationToken).ConfigureAwait(false);
        if (string.Equals(state.Url, session.CheckedUrl, StringComparison.Ordinal))
            return state;

        var refusal = await RefusalAsync(state.Url, cancellationToken).ConfigureAwait(false);
        if (refusal is null)
        {
            session.CheckedUrl = state.Url;
            return state;
        }

        session.CheckedUrl = null;
        await session.NavigateAsync(Blank, cancellationToken).ConfigureAwait(false);
        throw new FirefoxException($"The browser reached '{state.Url}', which it may not show ({refusal}): the page was left for a blank one.");
    }

    /// <summary>Why <paramref name="url"/> may not be shown, or <c>null</c> when it may.</summary>
    private async Task<string?> RefusalAsync(string url, CancellationToken cancellationToken)
    {
        if (string.Equals(url, Blank, StringComparison.Ordinal))
            return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
        {
            return "only http and https pages are opened";
        }

        var checkedUrl = _urlValidator is not null
            ? await _urlValidator.ValidateUrlAsync(address, cancellationToken).ConfigureAwait(false)
            : await DefaultSsrfGuard.ValidateAsync(address, Logger, cancellationToken).ConfigureAwait(false);
        return checkedUrl.IsAllowed ? null : checkedUrl.DenialReason ?? "the address is refused by the URL policy";
    }

    /// <summary>The snapshot the node ids of a request refer to.</summary>
    private static PageSnapshot Known(BrowserSession session) =>
        session.Page ?? throw new FirefoxException("The page changed since it was last read: call snapshot, then use the node ids it returns.");

    /// <summary>The snapshot of what the browser shows now: the last one while nothing was done since, a new one otherwise.</summary>
    private static async Task<PageSnapshot> CurrentAsync(BrowserSession session, CancellationToken cancellationToken) =>
        session.PageIsCurrent ? session.Page! : await session.SnapshotAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Lists nodes of the page from its graph: all of them, or those <c>find</c> asks for. A snapshot
    /// reads the page again, except to give the next part of the listing it just gave.
    /// </summary>
    private async Task<FirefoxResponse> ListAsync(
        BrowserSession session, FirefoxRequest request, bool fresh, CancellationToken cancellationToken)
    {
        var under = string.IsNullOrWhiteSpace(request.NodeId) ? null : request.NodeId.Trim();
        var offset = request.Offset ?? 0;
        PageSnapshot page;
        if (under is not null)
            page = Known(session);
        else if (fresh && (offset == 0 || !session.PageIsCurrent))
            page = await session.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        else
            page = await CurrentAsync(session, cancellationToken).ConfigureAwait(false);

        var root = under is null ? null : page.Node(under);
        UniversalNodeKind[] kinds = !string.IsNullOrWhiteSpace(request.Kind) && s_kinds.TryGetValue(request.Kind.Trim(), out var kind)
            ? [kind]
            : [.. s_kinds.Values];
        var found = await page.Store.QueryAsync(
            new NodeQuery { Kinds = [.. kinds], Take = BrowserSession.MaxElements + 1 }, cancellationToken).ConfigureAwait(false);

        var name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim();
        var matching = found
            .Where(node => !node.Tags.ContainsKey(PageOutlineMapper.HiddenTag))
            .Where(node => root is null || IsUnder(page, node, root))
            .Where(node => name is null || node.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var most = Math.Min(request.MaxNodes ?? _options.MaxNodes, MaxNodesCap);
        var listed = matching.Skip(offset).Take(most).Select(node => Describe(node, page.RootId)).ToList();
        return new FirefoxResponse
        {
            TotalNodes = matching.Count,
            Nodes = listed,
            Truncated = offset + listed.Count < matching.Count || page.Truncated,
        };
    }

    /// <summary>The text of the page, or of one node with the nodes it holds.</summary>
    private async Task<FirefoxResponse> ReadAsync(BrowserSession session, FirefoxRequest request, CancellationToken cancellationToken)
    {
        var offset = request.Offset ?? 0;
        if (string.IsNullOrWhiteSpace(request.NodeId))
        {
            var page = await CurrentAsync(session, cancellationToken).ConfigureAwait(false);
            var (text, more) = Slice(page.Text, offset, _options.MaxTextLength);
            return new FirefoxResponse { Text = text, Truncated = more || page.TextTruncated };
        }

        var known = Known(session);
        var node = known.Node(request.NodeId.Trim());
        var children = await known.Store.GetChildrenAsync(node.Id, cancellationToken).ConfigureAwait(false);
        var shown = children.Where(child => !child.Tags.ContainsKey(PageOutlineMapper.HiddenTag)).ToList();
        var most = Math.Min(request.MaxNodes ?? _options.MaxNodes, MaxNodesCap);
        var (nodeText, moreText) = Slice(TextOf(node), offset, _options.MaxTextLength);
        return new FirefoxResponse
        {
            Text = nodeText,
            TotalNodes = shown.Count,
            Nodes = [.. shown.Take(most).Select(child => Describe(child, known.RootId))],
            Truncated = moreText || shown.Count > most,
        };
    }

    /// <summary>
    /// The sections of the page closest in meaning to the query. Each section with text is one source
    /// of an ephemeral RAG collection, named by the position of its element: a hit gives back the node
    /// of the graph to read or to look under.
    /// </summary>
    private async Task<FirefoxResponse> SearchAsync(BrowserSession session, FirefoxRequest request, CancellationToken cancellationToken)
    {
        if (_search is null)
            throw new FirefoxException("search needs the RAG subsystem, which this host does not provide: use find and read instead.");

        var page = await CurrentAsync(session, cancellationToken).ConfigureAwait(false);
        var sources = Sources(page);
        if (sources.IsEmpty)
            return new FirefoxResponse { Hits = [] };

        EphemeralSearchResult found;
        try
        {
            found = await _search.SearchAsync(
                new EphemeralSearchRequest
                {
                    Sources = sources,
                    Query = request.Query!.Trim(),
                    TopK = Candidates,
                    CollectionPrefix = ToolName,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No embedding provider, a store that is down: the browser is not at fault and stays open.
            LogSearchFailed(Logger, ex);
            throw new FirefoxException($"The page could not be searched ({ex.Message}): use find and read instead.", ex);
        }

        var hits = new List<FirefoxHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var most = Math.Min(request.MaxNodes ?? DefaultHits, MaxHits);
        foreach (var candidate in found.Results.Where(scored => scored.Chunk.Metadata.ContainsKey(ElementKey)).OrderByDescending(scored => scored.Score))
        {
            var element = candidate.Chunk.Metadata[ElementKey];
            string? nodeId;
            if (element == PageItself)
                nodeId = page.RootId;
            else if (int.TryParse(element, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < page.Outline.Elements.Count)
                nodeId = PageOutlineMapper.NodeId(page.Outline.Path, index);
            else
                nodeId = null;
            if (nodeId is null || !seen.Add(nodeId))
                continue;

            hits.Add(new FirefoxHit
            {
                NodeId = nodeId,
                Score = Math.Round(candidate.Score, 3),
                Name = Cut(page.Node(nodeId).Name, MaxNameLength),
                Excerpt = Cut(candidate.Chunk.Content, MaxExcerptLength),
            });
            if (hits.Count == most)
                break;
        }

        return new FirefoxResponse { Hits = hits };
    }

    /// <summary>
    /// What a search reads: the text before the first heading, then each section that holds text. A
    /// source is named by the address of the page and the position of its element - not by its node
    /// id, which changes at every snapshot - so a page read twice is embedded once.
    /// </summary>
    private static ImmutableList<SourceDescriptor> Sources(PageSnapshot page)
    {
        var sources = ImmutableList.CreateBuilder<SourceDescriptor>();
        if (!string.IsNullOrWhiteSpace(page.Outline.Text))
            sources.Add(Source(page, PageItself, $"{page.Title}\n{page.Outline.Text}"));

        for (var index = 0; index < page.Outline.Elements.Count; index++)
        {
            var element = page.Outline.Elements[index];
            if (element.Kind is PageElementKind.Heading or PageElementKind.Region && element.Visible && !string.IsNullOrWhiteSpace(element.Text))
                sources.Add(Source(page, index.ToString(CultureInfo.InvariantCulture), $"{element.Name}\n{element.Text}"));
        }

        return sources.ToImmutable();
    }

    private static SourceDescriptor Source(PageSnapshot page, string element, string content) => new()
    {
        Location = $"{page.Url}#{element}",
        Kind = InlineTextLoader.TextKind,
        Options = ImmutableDictionary<string, string>.Empty
            .Add(InlineTextLoader.ContentOptionKey, content)
            .Add(InlineTextLoader.MetadataOptionPrefix + ElementKey, element),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "browser: the search of the page failed")]
    private static partial void LogSearchFailed(ILogger logger, Exception exception);

    /// <summary>Writes the image of the visible part of the page through the virtual file system.</summary>
    private async Task<FirefoxResponse> CaptureAsync(BrowserSession session, string saveToPath, CancellationToken cancellationToken)
    {
        // Checked before the capture: a path the agent may not write costs no screenshot.
        var target = _fileSystem.ResolveAndValidate(saveToPath, FileAccessRights.Write);
        if (!target.IsAllowed)
        {
            throw new FirefoxException(
                $"The screenshot was not written to '{saveToPath}': {target.DenialReason ?? "the path is refused by the file system policy"}.");
        }

        var image = await session.ScreenshotAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _fileSystem.WriteAllBytesAsync(saveToPath, image, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessDeniedException)
        {
            throw new FirefoxException($"The screenshot was not written to '{saveToPath}': {ex.Message}", ex);
        }

        return new FirefoxResponse
        {
            SavedPath = saveToPath,
            Text = string.Create(CultureInfo.InvariantCulture, $"PNG image, {image.Length} bytes"),
        };
    }

    private static bool IsUnder(PageSnapshot page, RaggableNode node, RaggableNode root)
    {
        if (root.Id == page.RootId)
            return true;

        for (var parent = node.ParentId; parent is not null && parent != page.RootId; parent = page.Node(parent).ParentId)
        {
            if (parent == root.Id)
                return true;
        }

        return false;
    }

    private static FirefoxNode Describe(RaggableNode node, string rootId) => new()
    {
        Id = node.Id,
        Kind = node.Kind switch
        {
            UniversalNodeKind.Link => "link",
            UniversalNodeKind.Control => "control",
            _ => "section",
        },
        Role = node.Tags.TryGetValue(PageOutlineMapper.LevelTag, out var level)
            ? $"h{level}"
            : node.Tags.GetValueOrDefault(PageOutlineMapper.RoleTag, string.Empty),
        Name = Cut(node.Name, MaxNameLength),
        ParentId = node.ParentId == rootId ? null : node.ParentId,
        Text = Cut(TextOf(node), MaxNodeTextLength),
    };

    /// <summary>What a node says beside its name: where a link leads, else the text or the value it holds.</summary>
    private static string TextOf(RaggableNode node) =>
        node.Kind == UniversalNodeKind.Link ? node.Signature ?? string.Empty : node.SourceSnippet ?? string.Empty;

    private static string Cut(string text, int length) =>
        text.Length <= length ? text : string.Concat(text.AsSpan(0, length), "...");

    private static (string Text, bool More) Slice(string text, int offset, int length)
    {
        if (offset >= text.Length)
            return (string.Empty, false);

        var end = Math.Min(text.Length, offset + length);
        return (text[offset..end], end < text.Length);
    }
}
