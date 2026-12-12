using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Orkeon.Tools.Web.Obscura;

/// <summary>
/// The scripts the Obscura transport runs in a page: what WebDriver BiDi does in the browser itself
/// (node references, value serialization, dialogs) done in the page, since Obscura's DevTools protocol
/// has none of it.
/// </summary>
internal static class ObscuraScripts
{
    /// <summary>The message a node reference the page no longer knows throws with.</summary>
    public const string NoSuchNodeMarker = "orkeon: no such node";

    /// <summary>
    /// Run before every document of a tab: Obscura raises no dialog event and answers a dialog by itself,
    /// so the page's dialogs are replaced by ones that note what they said and refuse. The notes are kept
    /// in a closure: the page reaches only a function that hands them over as JSON text and empties them,
    /// on a property it can neither write, redefine nor list. A page script can still call <c>alert</c>
    /// itself, and its own scripts run in the same realm: what comes back is read as untrusted text.
    /// </summary>
    public const string DialogScript = """
        (() => {
          const key = Symbol.for('orkeon.dialogs');
          if (Object.getOwnPropertyDescriptor(window, key)) return;
          const stringify = JSON.stringify;
          let said = [];
          const note = (type, message) => {
            if (said.length >= 16) return;
            const text = message === undefined ? '' : String(message);
            said[said.length] = [type, text.length > 1000 ? text.slice(0, 1000) : text];
          };
          const drain = () => { const taken = said; said = []; return stringify(taken); };
          Object.defineProperty(window, key, { value: drain, writable: false, enumerable: false, configurable: false });
          window.alert = function alert(message) { note('alert', message); };
          window.confirm = function confirm(message) { note('confirm', message); return false; };
          window.prompt = function prompt(message) { note('prompt', message); return null; };
        })();
        """;

    /// <summary>The dialogs noted since the last read, as JSON text: <c>[[type, message], ...]</c>.</summary>
    public const string DrainDialogs =
        "(() => { const drain = window[Symbol.for('orkeon.dialogs')]; return typeof drain === 'function' ? String(drain()) : '[]'; })()";

    // The node registry of the document, the BiDi serializer, and the dialogs noted. A new document has a
    // new registry with a new prefix: a reference to a node of the one before is no node of this one.
    private const string Prelude = """
          const reg = window[Symbol.for('orkeon.nodes')] || (window[Symbol.for('orkeon.nodes')] = {
            prefix: Math.random().toString(36).slice(2) + '.', next: 0, ids: new WeakMap(), nodes: new Map(),
          });
          const ref = (n) => {
            let id = reg.ids.get(n);
            if (id === undefined) { id = reg.prefix + (++reg.next); reg.ids.set(n, id); reg.nodes.set(id, new WeakRef(n)); }
            return id;
          };
          const node = (id) => {
            const held = reg.nodes.get(id);
            const n = held && held.deref();
            if (!n) throw new Error('orkeon: no such node');
            return n;
          };
          const encode = (v, depth) => {
            if (v === undefined) return { type: 'undefined' };
            if (v === null) return { type: 'null' };
            if (typeof v === 'number') return Number.isFinite(v) && !Object.is(v, -0) ? { type: 'number', value: v } : { type: 'number', value: Object.is(v, -0) ? '-0' : String(v) };
            if (typeof v === 'string' || typeof v === 'boolean') return { type: typeof v, value: v };
            if (typeof v === 'bigint') return { type: 'bigint', value: String(v) };
            if (typeof v === 'function' || typeof v === 'symbol') return { type: typeof v };
            if (typeof Node !== 'undefined' && v instanceof Node) return { type: 'node', sharedId: ref(v) };
            if (v === window) return { type: 'window' };
            if (v instanceof Promise) return { type: 'promise' };
            if (v instanceof Date) return { type: 'date', value: isNaN(v) ? 'Invalid Date' : v.toISOString() };
            if (v instanceof RegExp) return { type: 'regexp', value: { pattern: v.source, flags: v.flags } };
            if (v instanceof Error) return { type: 'error' };
            const list = Array.isArray(v) ? 'array' : v instanceof Set ? 'set'
              : typeof NodeList !== 'undefined' && v instanceof NodeList ? 'nodelist'
              : typeof HTMLCollection !== 'undefined' && v instanceof HTMLCollection ? 'htmlcollection' : null;
            if (list) return depth === 0 ? { type: list } : { type: list, value: Array.from(v, item => encode(item, depth - 1)) };
            const kind = v instanceof Map ? 'map' : 'object';
            if (depth === 0) return { type: kind };
            return { type: kind, value: (kind === 'map' ? [...v] : Object.entries(v)).map(([k, item]) => [typeof k === 'string' ? k : encode(k, depth - 1), encode(item, depth - 1)]) };
          };
          const drain = window[Symbol.for('orkeon.dialogs')];
          const done = (v, depth) => JSON.stringify({ v: encode(v, depth), d: typeof drain === 'function' ? String(drain()) : '[]' });
        """;

    /// <summary>
    /// An expression that runs <paramref name="source"/> as a script of the page (its value is the one of
    /// its last statement), awaits it when asked, and gives back the BiDi value as JSON.
    /// </summary>
    public static string Evaluate(string source, bool awaitPromise, int depth) => Wrap(
        $"const value = (0, eval)({JsonValue.Create(source).ToJsonString()});",
        awaitPromise,
        depth);

    /// <summary>
    /// An expression that calls <paramref name="functionDeclaration"/> with the arguments, each a BiDi local
    /// value, and gives back the BiDi value of what it returned as JSON.
    /// </summary>
    /// <exception cref="ArgumentException">An argument is not a value the transport can hand the page.</exception>
    public static string CallFunction(string functionDeclaration, JsonArray arguments, bool awaitPromise, int depth)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var list = string.Join(", ", arguments.Select(Argument));
        return Wrap($"const value = ({functionDeclaration}\n).apply(undefined, [{list}]);", awaitPromise, depth);
    }

    /// <summary>
    /// An expression giving the point in the middle of the node, <c>[x, y]</c> in the viewport, or
    /// <c>null</c> when the node has no box or lies outside the viewport.
    /// </summary>
    public static string Center(string sharedId) => Wrap(
        $$"""
        const box = node({{JsonValue.Create(sharedId).ToJsonString()}}).getBoundingClientRect();
        const x = box.left + box.width / 2, y = box.top + box.height / 2;
        const value = box.width > 0 && box.height > 0 && x >= 0 && y >= 0 && x < innerWidth && y < innerHeight ? [x, y] : null;
        """,
        awaitPromise: false,
        depth: 1);

    private static string Wrap(string body, bool awaitPromise, int depth)
    {
        var levels = depth.ToString(CultureInfo.InvariantCulture);
        var end = awaitPromise
            ? $"return Promise.resolve(value).then(v => done(v, {levels}));"
            : $"return done(value, {levels});";
        return new StringBuilder()
            .AppendLine("(() => {")
            .AppendLine(Prelude)
            .AppendLine(body)
            .AppendLine(end)
            .Append("})()")
            .ToString();
    }

    /// <summary>The JavaScript of one BiDi local value: a primitive, or a reference to a node of the page.</summary>
    private static string Argument(JsonNode? argument)
    {
        if (argument is not JsonObject value)
            throw new ArgumentException("An argument is not a BiDi value.", nameof(argument));
        if (value["sharedId"] is JsonValue shared && shared.TryGetValue<string>(out var id))
            return $"node({JsonValue.Create(id).ToJsonString()})";

        var type = value["type"] is JsonValue described && described.TryGetValue<string>(out var name) ? name : null;
        return type switch
        {
            "undefined" => "undefined",
            "null" => "null",
            "string" or "boolean" => value["value"]?.ToJsonString() ?? "undefined",
            "number" => value["value"] is JsonValue number && number.TryGetValue<string>(out var special)
                ? special switch
                {
                    "NaN" => "NaN",
                    "-0" => "-0",
                    "Infinity" => "Infinity",
                    "-Infinity" => "-Infinity",
                    _ => throw new ArgumentException($"'{special}' is not a number.", nameof(argument)),
                }
                : value["value"]?.ToJsonString() ?? "undefined",
            "bigint" => $"BigInt({value["value"]?.ToJsonString()})",
            "array" => $"[{string.Join(", ", (value["value"] as JsonArray ?? []).Select(Argument))}]",
            _ => throw new ArgumentException($"An argument of type '{type}' cannot be handed to the page.", nameof(argument)),
        };
    }
}
