using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Orkeon.Forge.UseCases;

/// <summary>
/// One entry of <c>examples/usecases.json</c>, under the manifest's own field names:
/// the JSON a host reads is the JSON it can write back, so a reader of either learns one vocabulary.
/// <para>
/// Its collections are immutable, whatever a caller hands in: a sheet of a shared catalogue
/// (<see cref="UseCaseCatalog.Embedded"/>) cannot be changed by a cast, for one host or for all. <see cref="Title"/> and
/// <see cref="Problem"/> keep the order their languages were given in — the manifest's — on every run.
/// </para>
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record UseCase
{
    /// <summary>The crew format of an example written as a TypeScript crew.</summary>
    public const string ScriptFormat = "ork.ts";

    /// <summary>The example's folder name, unique across the catalogue (<c>03-email-pipeline</c>).</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>The category folder it lives in (<c>01-enterprise</c>).</summary>
    [JsonPropertyName("category")]
    public required string Category { get; init; }

    /// <summary>The example's number in the catalogue.</summary>
    [JsonPropertyName("number")]
    public int Number { get; init; }

    /// <summary><c>yaml</c> or <c>ork.ts</c>.</summary>
    [JsonPropertyName("format")]
    public required string Format { get; init; }

    /// <summary>The orchestration mode of the crew.</summary>
    [JsonPropertyName("process")]
    public required string Process { get; init; }

    /// <summary>Number of agents the crew declares.</summary>
    [JsonPropertyName("agents")]
    public int Agents { get; init; }

    /// <summary>Number of tasks the crew declares.</summary>
    [JsonPropertyName("tasks")]
    public int Tasks { get; init; }

    /// <summary>The tools its agents use, sorted.</summary>
    [JsonPropertyName("tools")]
    public IReadOnlyList<string> Tools { get; init => field = Freeze(value); } = ImmutableArray<string>.Empty;

    /// <summary>Whether the example ships a <c>data/</c> folder.</summary>
    [JsonPropertyName("hasSampleData")]
    public bool HasSampleData { get; init; }

    /// <summary>Whether one of its tools reaches the network.</summary>
    [JsonPropertyName("requiresNetwork")]
    public bool RequiresNetwork { get; init; }

    /// <summary>The environment variables of the third-party keys it needs; empty when none.</summary>
    [JsonPropertyName("requiresKeys")]
    public IReadOnlyList<string> RequiresKeys { get; init => field = Freeze(value); } = ImmutableArray<string>.Empty;

    /// <summary>The title, by language code; a value may still be empty.</summary>
    [JsonPropertyName("title")]
    public IReadOnlyDictionary<string, string> Title { get; init => field = Freeze(value); } = UseCaseTexts.Empty;

    /// <summary>The problem it solves, phrased as a user states a need, by language code.</summary>
    [JsonPropertyName("problem")]
    public IReadOnlyDictionary<string, string> Problem { get; init => field = Freeze(value); } = UseCaseTexts.Empty;

    /// <summary>Free keywords.</summary>
    [JsonPropertyName("tags")]
    public IReadOnlyList<string> Tags { get; init => field = Freeze(value); } = ImmutableArray<string>.Empty;

    /// <summary>The mounts the crew expects, relative to its folder (<c>./data:/data:ro</c>).</summary>
    [JsonPropertyName("mounts")]
    public IReadOnlyList<string> Mounts { get; init => field = Freeze(value); } = ImmutableArray<string>.Empty;

    /// <summary>
    /// False for a reference-only example (DC-3): the finance crews depend on a shared
    /// <c>_tools/</c> folder the catalogue does not carry — searchable, readable, not importable.
    /// Required in a manifest: a sheet that does not say is refused, never taken for one or the other.
    /// </summary>
    [JsonPropertyName("importable")]
    [JsonRequired]
    public bool Importable { get; init; }

    /// <summary>The crew file's name inside the example folder.</summary>
    [JsonIgnore]
    public string CrewFileName => Format == ScriptFormat ? "main.ork.ts" : "config.yaml";

    /// <summary>
    /// The title in <paramref name="language"/>, else in English, else in French, else in any
    /// language that has one; empty when no language has one yet.
    /// </summary>
    public string TitleIn(string language) => InLanguage(Title, language);

    /// <summary>The problem in <paramref name="language"/>, with the fall-back of <see cref="TitleIn"/>.</summary>
    public string ProblemIn(string language) => InLanguage(Problem, language);

    private static ImmutableArray<string> Freeze(IReadOnlyList<string>? values) =>
        values is null ? [] : values.ToImmutableArray();

    private static UseCaseTexts Freeze(IReadOnlyDictionary<string, string>? texts) => UseCaseTexts.Of(texts);

    private static string InLanguage(IReadOnlyDictionary<string, string> texts, string language)
    {
        foreach (var candidate in (string[])[language, UseCaseLanguages.English, UseCaseLanguages.French])
        {
            if (texts.TryGetValue(candidate, out var text) && !string.IsNullOrWhiteSpace(text))
                return text;
        }

        return texts.Values.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? string.Empty;
    }
}

/// <summary>
/// Texts by language code, frozen in the order they were given (#536): an <see cref="ImmutableDictionary{TKey, TValue}"/>
/// enumerates in hash order, and string hashes change from one process to the next, so the order a sheet's texts are
/// written in — and the text a last-resort fall-back picks — would too. Read-only behind every interface it implements:
/// a cast finds nothing to change.
/// </summary>
internal sealed class UseCaseTexts : IReadOnlyDictionary<string, string>
{
    private readonly ImmutableArray<KeyValuePair<string, string>> _entries;
    private readonly Dictionary<string, string> _byLanguage;

    private UseCaseTexts(ImmutableArray<KeyValuePair<string, string>> entries, Dictionary<string, string> byLanguage)
    {
        _entries = entries;
        _byLanguage = byLanguage;
    }

    /// <summary>No text at all.</summary>
    public static UseCaseTexts Empty { get; } = new([], new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary><paramref name="texts"/>, frozen in its own enumeration order; a language named twice keeps its first text.</summary>
    public static UseCaseTexts Of(IReadOnlyDictionary<string, string>? texts)
    {
        switch (texts)
        {
            case null:
                return Empty;
            case UseCaseTexts frozen:
                return frozen;
        }

        var entries = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>(texts.Count);
        var byLanguage = new Dictionary<string, string>(texts.Count, StringComparer.Ordinal);
        foreach (var (language, text) in texts)
        {
            if (byLanguage.TryAdd(language, text))
                entries.Add(new KeyValuePair<string, string>(language, text));
        }

        return entries.Count == 0 ? Empty : new UseCaseTexts(entries.DrainToImmutable(), byLanguage);
    }

    /// <inheritdoc />
    public string this[string key] => _byLanguage[key];

    /// <inheritdoc />
    public IEnumerable<string> Keys => _entries.Select(entry => entry.Key);

    /// <inheritdoc />
    public IEnumerable<string> Values => _entries.Select(entry => entry.Value);

    /// <inheritdoc />
    public int Count => _entries.Length;

    /// <inheritdoc />
    public bool ContainsKey(string key) => _byLanguage.ContainsKey(key);

    /// <inheritdoc />
    public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value) =>
        _byLanguage.TryGetValue(key, out value);

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, string>>)_entries).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>One file the catalogue carries for an example, by its path inside the example folder.</summary>
/// <param name="Path">Relative, with forward slashes: <c>config.yaml</c>, <c>data/orders.csv</c>.</param>
/// <param name="Length">Its size in bytes.</param>
[System.Diagnostics.CodeAnalysis.Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record UseCaseFile(string Path, long Length);
