using Orkeon.Tests.Shared.Doubles;
using Orkeon.Tests.Shared.Forge;
using System.Text.Json;
using Orkeon.Forge.UseCases;
using Orkeon.Forge.Tests.Doubles;

namespace Orkeon.Forge.Tests.UseCases;

/// <summary>
/// The catalogue the <c>orkeon</c> tool carries: the manifest, each example's
/// crew file and its <c>data/</c> folder, embedded — the examples themselves are not shipped.
/// These tests read the repository next to the binary to prove the embedding is exact.
/// </summary>
public sealed class UseCaseCatalogTests
{
    private static readonly UseCaseCatalog Embedded = UseCaseCatalog.Embedded;

    private static readonly JsonSerializerOptions RelaxedJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public void The_embedded_catalog_is_the_repository_manifest()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(RepoPath("examples", "usecases.json")));
        var ids = manifest.RootElement.GetProperty("useCases").EnumerateArray()
            .Select(entry => entry.GetProperty("id").GetString())
            .ToList();

        Assert.Equal(ids, Embedded.UseCases.Select(useCase => useCase.Id));
        Assert.Equal(UseCaseLanguages.All, Embedded.Languages);
    }

    [Fact]
    public void Every_use_case_carries_its_crew_file_byte_for_byte()
    {
        foreach (var useCase in Embedded.UseCases)
        {
            var onDisk = File.ReadAllText(RepoPath("examples", useCase.Category, useCase.Id, useCase.CrewFileName));

            Assert.Contains(Embedded.FilesOf(useCase.Id), file => file.Path == useCase.CrewFileName);
            Assert.Equal(onDisk, Embedded.ReadCrew(useCase.Id));
        }
    }

    [Fact]
    public void Sample_data_is_embedded_exactly_for_the_examples_that_have_it()
    {
        foreach (var useCase in Embedded.UseCases)
        {
            var embedded = Embedded.FilesOf(useCase.Id)
                .Where(file => file.Path.StartsWith("data/", StringComparison.Ordinal))
                .Select(file => file.Path)
                .Order(StringComparer.Ordinal)
                .ToList();

            var dataDirectory = RepoPath("examples", useCase.Category, useCase.Id, "data");
            var onDisk = Directory.Exists(dataDirectory)
                ? Directory.EnumerateFiles(dataDirectory, "*", SearchOption.AllDirectories)
                    .Select(path => "data/" + Path.GetRelativePath(dataDirectory, path).Replace('\\', '/'))
                    .Order(StringComparer.Ordinal)
                    .ToList()
                : [];

            Assert.Equal(useCase.HasSampleData, embedded.Count > 0);
            Assert.Equal(onDisk, embedded);
        }
    }

    [Fact]
    public void A_data_file_reads_back_byte_for_byte()
    {
        var useCase = Embedded.Get("01-research-assistant");
        var file = Embedded.FilesOf(useCase.Id).First(f => f.Path == "data/ev-sales-by-region.csv");
        var onDisk = File.ReadAllBytes(RepoPath("examples", useCase.Category, useCase.Id, "data", "ev-sales-by-region.csv"));

        using var stream = Embedded.OpenFile(useCase.Id, file.Path);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        Assert.Equal(onDisk, copy.ToArray());
        Assert.Equal(onDisk.LongLength, file.Length);
    }

    /// <summary>DC-3: the finance examples are searchable references; their shared tools stay out.</summary>
    [Fact]
    public void The_finance_shared_tools_are_not_embedded()
    {
        var finance = Embedded.UseCases.Where(u => u.Category == "03-finance-trading").ToList();

        Assert.Equal(15, finance.Count);
        Assert.All(finance, useCase => Assert.False(useCase.Importable));
        Assert.All(finance, useCase => Assert.Equal("main.ork.ts", useCase.CrewFileName));
        Assert.DoesNotContain(EmbeddedUseCaseFileSource.Instance.Paths, path => path.Contains("_tools", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_catalogued_examples_are_embedded()
    {
        var catalogued = Embedded.UseCases.Select(u => $"{u.Category}/{u.Id}/").ToList();

        Assert.All(
            EmbeddedUseCaseFileSource.Instance.Paths.Where(path => path != UseCaseCatalog.ManifestPath),
            path => Assert.Contains(catalogued, prefix => path.StartsWith(prefix, StringComparison.Ordinal)));
    }

    [Fact]
    public void An_unknown_id_is_a_typed_error()
    {
        var error = Assert.Throws<KeyNotFoundException>(() => Embedded.Get("99-no-such-example"));

        Assert.Equal(UnknownUseCase.Message("99-no-such-example"), error.Message);
        Assert.Equal(UseCaseErrorCodes.UnknownId, UnknownUseCase.Code);
        Assert.False(Embedded.TryGet("99-no-such-example", out _));
    }

    /// <summary>#536: the shared catalogue and its sheets cannot be changed by a cast, for one host or for all.</summary>
    [Fact]
    public void The_catalogue_and_its_sheets_are_immutable()
    {
        Assert.False(Embedded.UseCases is IList<UseCase> { IsReadOnly: false });
        Assert.False(Embedded.Languages is IList<string> { IsReadOnly: false });
        foreach (var useCase in Embedded.UseCases)
        {
            foreach (var list in (IReadOnlyList<string>[])[useCase.Tools, useCase.Tags, useCase.Mounts, useCase.RequiresKeys])
                Assert.False(list is IList<string> { IsReadOnly: false }, useCase.Id);
            foreach (var texts in (IReadOnlyDictionary<string, string>[])[useCase.Title, useCase.Problem])
                Assert.False(texts is IDictionary<string, string> { IsReadOnly: false }, useCase.Id);
        }
    }

    [Fact]
    public void A_sheet_built_from_mutable_lists_keeps_its_own_copy()
    {
        var tags = new List<string> { "email" };
        var useCase = new UseCase { Id = "x", Category = "c", Format = "yaml", Process = "sequential", Tags = tags };

        tags.Add("changed");

        Assert.Equal(["email"], useCase.Tags);
    }

    /// <summary>#536: a host writing its own manifest gets a clear error for a duplicate id and a missing importable.</summary>
    [Fact]
    public void A_manifest_naming_an_id_twice_is_refused()
    {
        var sheet = """{ "id": "01-a", "category": "c", "format": "yaml", "process": "sequential", "importable": true }""";
        var manifest = $$"""{ "languages": ["en"], "useCases": [{{sheet}}, {{sheet}}] }""";

        var error = Assert.Throws<InvalidDataException>(() => UseCaseCatalog.Parse(manifest, new FakeUseCaseFileSource()));

        Assert.Contains("'01-a' twice", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sheet_without_importable_is_refused()
    {
        var manifest = """{ "languages": ["en"], "useCases": [{ "id": "01-a", "category": "c", "format": "yaml", "process": "sequential" }] }""";

        var error = Assert.Throws<JsonException>(() => UseCaseCatalog.Parse(manifest, new FakeUseCaseFileSource()));

        Assert.Contains("importable", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_title_falls_back_to_another_language_when_the_asked_one_is_empty()
    {
        var catalog = UseCaseCatalog.Parse(
            UseCaseFixtures.Manifest.Replace("\"en\": \"Daily email digest\"", "\"en\": \"\"", StringComparison.Ordinal),
            new FakeUseCaseFileSource());

        var digest = catalog.Get(UseCaseFixtures.MailDigest);

        Assert.Equal("Résumé quotidien des e-mails", digest.TitleIn("en"));
        Assert.Equal("每日邮件摘要", digest.TitleIn("zh-Hans"));
        Assert.Equal(string.Empty, catalog.Get(UseCaseFixtures.Untitled).TitleIn("fr"));
    }

    [Fact]
    public void A_crew_file_is_read_from_the_source_by_category_and_id()
    {
        var files = UseCaseFixtures.Files();
        var catalog = UseCaseCatalog.Parse(UseCaseFixtures.Manifest, files);

        var crew = catalog.ReadCrew(UseCaseFixtures.MailDigest);

        Assert.Contains("daily-mail-digest", crew, StringComparison.Ordinal);
        Assert.Equal(["01-enterprise/01-daily-mail-digest/config.yaml"], files.Opened);
        Assert.Equal(["config.yaml", "data/inbox.eml"], catalog.FilesOf(UseCaseFixtures.MailDigest).Select(f => f.Path));
    }

    /// <summary>
    /// #536: a sheet's texts keep the manifest's order on every run - a hash-ordered dictionary would change it from one
    /// process to the next - and a cast to a mutable interface finds nothing to change.
    /// </summary>
    [Fact]
    public void ShouldKeepTheManifestOrderOfTheTexts_AndStayImmutableAgainstACast()
    {
        const string sheet = """
            {
              "id": "09-order", "category": "01-enterprise", "format": "yaml", "process": "sequential", "importable": true,
              "title": { "zh-Hans": "顺序", "fr": "Ordre", "en": "Order", "de": "Reihenfolge", "es": "Orden" },
              "problem": { "es": "Uno", "de": "Eins", "zh-Hans": "一", "en": "One", "fr": "Un" }
            }
            """;

        var useCase = JsonSerializer.Deserialize<UseCase>(sheet)!;

        Assert.Equal(["zh-Hans", "fr", "en", "de", "es"], useCase.Title.Keys);
        Assert.Equal(["es", "de", "zh-Hans", "en", "fr"], useCase.Problem.Select(text => text.Key));
        Assert.Equal(["顺序", "Ordre", "Order", "Reihenfolge", "Orden"], useCase.Title.Values);
        Assert.Equal("Order", useCase.Title["en"]);
        // The JSON written back says the languages in the same order.
        var written = JsonSerializer.Serialize(useCase.Title, RelaxedJson);
        Assert.Equal("""{"zh-Hans":"顺序","fr":"Ordre","en":"Order","de":"Reihenfolge","es":"Orden"}""", written);
        // With no text in the asked language, nor in English or French, the first written one in the manifest's order is taken.
        Assert.Equal("顺序", (useCase with { Title = new Dictionary<string, string> { ["zh-Hans"] = "顺序", ["de"] = "Reihenfolge" } }).TitleIn("es"));

        Assert.False(useCase.Title is IDictionary<string, string>);
        Assert.False(useCase.Title is ICollection<KeyValuePair<string, string>>);
        Assert.False(useCase.Problem is System.Collections.IDictionary);
    }

    private static string RepoPath(params string[] parts)
    {
        // Climb from bin/<config>/<tfm>/ until the solution file shows up rather than
        // counting "..": the test output layout has moved before.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Orkeon.sln")))
            dir = dir.Parent;

        Assert.True(dir is not null, $"Could not locate the repo root above {AppContext.BaseDirectory}.");
        return Path.Combine([dir!.FullName, .. parts]);
    }
}
