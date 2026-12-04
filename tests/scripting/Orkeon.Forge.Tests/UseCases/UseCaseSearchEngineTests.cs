using Orkeon.Tests.Shared.Forge;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Analysis.Abstractions.Interfaces;
using Orkeon.Forge.UseCases;
using Orkeon.Forge.Tests.Doubles;

namespace Orkeon.Forge.Tests.UseCases;

/// <summary>
/// The use-case search: BM25 over the five languages, normalized on both sides
/// (D-01); the English embeddings fused in by RRF only for the languages whose policy says so,
/// loaded once, at the first search that needs them (D-02, D-03); and a fall-back to terms that
/// always says why (D-05).
/// </summary>
public sealed class UseCaseSearchEngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_query_without_accents_finds_the_sheet_written_with_them()
    {
        using var engine = UseCaseFixtures.Engine();

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "resume des mails", Language = "fr" }, Ct);

        var best = answer.Matches[0];
        Assert.Equal(UseCaseFixtures.MailDigest, best.UseCase.Id);
        Assert.Contains("resume", best.Terms);
        Assert.Equal(UseCaseMatchReason.Terms, best.Reason);
        Assert.Null(best.Similarity);
    }

    [Fact]
    public async Task A_chinese_query_finds_its_sheet()
    {
        using var engine = UseCaseFixtures.Engine();

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "每天早上总结我的邮件" }, Ct);

        Assert.Equal("zh-Hans", answer.Language);
        Assert.Equal(UseCaseLanguageSource.Detected, answer.LanguageSource);
        Assert.Equal(UseCaseFixtures.MailDigest, answer.Matches[0].UseCase.Id);
        Assert.Contains("邮件", answer.Matches[0].Terms);
    }

    [Theory]
    [InlineData("facture fournisseur", UseCaseFixtures.InvoiceMatching)]
    [InlineData("Betrug Transaktionen", UseCaseFixtures.FraudAlerts)]
    [InlineData("incorporacion de empleados", UseCaseFixtures.Onboarding)]
    public async Task Each_language_finds_its_sheet_by_its_own_words(string text, string expected)
    {
        using var engine = UseCaseFixtures.Engine();

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = text }, Ct);

        Assert.Equal(expected, answer.Matches[0].UseCase.Id);
    }

    [Fact]
    public async Task A_match_names_the_terms_it_matched_on()
    {
        using var engine = UseCaseFixtures.Engine();

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "facture fournisseur", Language = "fr" }, Ct);

        Assert.Equal(["facture", "fournisseur"], answer.Matches[0].Terms);
    }

    /// <summary>Every sheet of the real manifest has empty texts: it must stay findable.</summary>
    [Fact]
    public async Task A_sheet_with_empty_texts_is_still_found_by_its_id_tools_and_category()
    {
        using var engine = UseCaseFixtures.Engine();

        var byId = await engine.SearchAsync(new UseCaseQuery { Text = "untitled example" }, Ct);
        var byTool = await engine.SearchAsync(new UseCaseQuery { Text = "json" }, Ct);
        var byCategory = await engine.SearchAsync(new UseCaseQuery { Text = "experimental" }, Ct);

        Assert.Equal(UseCaseFixtures.Untitled, byId.Matches[0].UseCase.Id);
        Assert.Equal(UseCaseFixtures.Untitled, byTool.Matches[0].UseCase.Id);
        Assert.Equal(UseCaseFixtures.Untitled, byCategory.Matches[0].UseCase.Id);
    }

    [Fact]
    public async Task Top_bounds_the_number_of_matches()
    {
        using var engine = UseCaseFixtures.Engine();

        // "de" is a French and a Spanish word: three of the sheets contain it.
        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "de", Language = "fr", Top = 2 }, Ct);

        Assert.Equal(2, answer.Matches.Count);
        Assert.Equal([1, 2], answer.Matches.Select(m => m.Rank));
    }

    [Fact]
    public async Task A_query_that_matches_nothing_answers_an_empty_list()
    {
        using var engine = UseCaseFixtures.Engine();

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "zzzz qqqq", Language = "en" }, Ct);

        Assert.Empty(answer.Matches);
        Assert.Equal(UseCaseSearchMode.Bm25, answer.Mode);
    }

    [Fact]
    public async Task Hybrid_mode_finds_what_only_meaning_can_find()
    {
        using var model = new FakeKeywordEmbeddingProvider();
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model);

        // No term of the query appears in any sheet; "inbox" is only close to "email" in meaning.
        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "inbox overnight", Language = "en" }, Ct);

        Assert.Equal(UseCaseSearchMode.Hybrid, answer.Mode);
        Assert.Null(answer.Degraded);
        Assert.Equal(UseCaseFixtures.MailDigest, answer.Matches[0].UseCase.Id);
        Assert.Equal(UseCaseMatchReason.Meaning, answer.Matches[0].Reason);
        Assert.Empty(answer.Matches[0].Terms);
        Assert.Equal(1.0, answer.Matches[0].Similarity!.Value, precision: 3);
        Assert.True(answer.Matches[1].Similarity < answer.Matches[0].Similarity);
    }

    [Fact]
    public async Task A_match_by_terms_and_meaning_says_both()
    {
        using var model = new FakeKeywordEmbeddingProvider();
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model);

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "email summary", Language = "en" }, Ct);

        Assert.Equal(UseCaseFixtures.MailDigest, answer.Matches[0].UseCase.Id);
        Assert.Equal(UseCaseMatchReason.TermsAndMeaning, answer.Matches[0].Reason);
    }

    /// <summary>
    /// D-02: the model is English, so the sheets are embedded from their English text — and a
    /// sheet with no English text yet is embedded from what names it: its id and category.
    /// </summary>
    [Fact]
    public async Task The_sheets_are_embedded_from_their_english_text()
    {
        using var model = new FakeKeywordEmbeddingProvider();
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model);

        await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);

        Assert.Contains(model.Texts, text => text.StartsWith("Daily email digest", StringComparison.Ordinal));
        Assert.DoesNotContain(model.Texts, text => text.Contains("Résumé", StringComparison.Ordinal));
        Assert.Contains(model.Texts, text => text.Contains("untitled example", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_model_loads_once_whatever_the_number_of_queries()
    {
        var loads = 0;
        using var model = new FakeKeywordEmbeddingProvider();
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
        {
            loads++;
            return model;
        });

        await engine.SearchAsync(new UseCaseQuery { Text = "email digest", Language = "en" }, Ct);
        await engine.SearchAsync(new UseCaseQuery { Text = "invoice", Language = "en" }, Ct);
        await engine.SearchAsync(new UseCaseQuery { Text = "fraud", Language = "en" }, Ct);

        Assert.Equal(1, loads);
        // One batch for the sheets, then one per query: the sheets are never embedded twice.
        Assert.Equal(4, model.Batches);
    }

    [Fact]
    public async Task A_language_searched_by_terms_never_loads_the_model()
    {
        var loads = 0;
        var policy = new UseCaseSearchPolicy(new Dictionary<string, UseCaseSearchMode>(StringComparer.Ordinal)
        {
            ["fr"] = UseCaseSearchMode.Bm25,
            ["en"] = UseCaseSearchMode.Hybrid,
        });
        using var engine = new UseCaseSearchEngine(UseCaseFixtures.Catalog(), policy, () =>
        {
            loads++;
            return new FakeKeywordEmbeddingProvider();
        });

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "facture fournisseur", Language = "fr" }, Ct);

        Assert.Equal(0, loads);
        Assert.Equal(UseCaseSearchMode.Bm25, answer.Mode);
        Assert.Null(answer.Degraded);
    }

    [Fact]
    public async Task Without_the_model_the_search_falls_back_to_terms_and_says_why()
    {
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
            throw new FileNotFoundException("the model files are missing"));

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "email digest", Language = "en" }, Ct);

        Assert.Equal(UseCaseSearchMode.Bm25, answer.Mode);
        Assert.NotNull(answer.Degraded);
        Assert.Contains("the model files are missing", answer.Degraded, StringComparison.Ordinal);
        Assert.Equal(UseCaseFixtures.MailDigest, answer.Matches[0].UseCase.Id);
    }

    [Fact]
    public async Task A_model_that_failed_to_load_is_not_retried_at_every_query()
    {
        var loads = 0;
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
        {
            loads++;
            throw new FileNotFoundException("no model");
        });

        var first = await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);
        var second = await engine.SearchAsync(new UseCaseQuery { Text = "invoice", Language = "en" }, Ct);

        Assert.Equal(1, loads);
        Assert.NotNull(first.Degraded);
        Assert.NotNull(second.Degraded);
    }

    /// <summary>A missing model file is said as is; an assembly that fails to load is a load failure.</summary>
    [Fact]
    public async Task Only_a_missing_model_file_is_reported_as_not_installed()
    {
        var modelFile = Path.Combine(AppContext.BaseDirectory, "LocalEmbeddingsModel", "default", "model.onnx");
        using var missing = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
            throw new FileNotFoundException("the local embedding model is not installed", modelFile));
        using var assembly = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
            throw new FileNotFoundException("Could not load file or assembly 'Onnx'", "Onnx"));

        var notInstalled = await missing.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);
        var failed = await assembly.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);

        Assert.Equal("the local embedding model is not installed", notInstalled.Degraded);
        Assert.StartsWith("the local embedding model failed to load: ", failed.Degraded, StringComparison.Ordinal);
    }

    /// <summary>The native runtime can fail in ways no probe predicts: still terms, still said.</summary>
    [Fact]
    public async Task A_model_that_crashes_while_loading_degrades_the_same_way()
    {
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
            throw new DllNotFoundException("onnxruntime"));

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);

        Assert.Equal(UseCaseSearchMode.Bm25, answer.Mode);
        Assert.Contains("onnxruntime", answer.Degraded, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disposing_the_search_releases_the_model_it_loaded()
    {
        using var model = new FakeKeywordEmbeddingProvider();
        using (var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model))
        {
            await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);
            Assert.False(model.Disposed);
        }

        Assert.True(model.Disposed);
    }

    [Fact]
    public async Task Without_a_language_option_an_undetected_query_uses_the_fallback_language()
    {
        using var engine = UseCaseFixtures.Engine();

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "json" }, Ct);

        Assert.Equal(UseCaseLanguages.Fallback, answer.Language);
        Assert.Equal(UseCaseLanguageSource.Default, answer.LanguageSource);
    }

    [Fact]
    public async Task The_language_option_wins_over_detection()
    {
        using var engine = UseCaseFixtures.Engine();

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "je veux un résumé", Language = "de" }, Ct);

        Assert.Equal("de", answer.Language);
        Assert.Equal(UseCaseLanguageSource.Option, answer.LanguageSource);
    }

    /// <summary>#536: a first search cancelled while the sheets embed neither leaks the model nor loads a second one.</summary>
    [Fact]
    public async Task A_search_cancelled_while_the_sheets_embed_keeps_its_model_for_the_next()
    {
        var loads = 0;
        using var model = new FakeControlledEmbeddingProvider { Hold = new TaskCompletionSource() };
        using (var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
        {
            loads++;
            return model;
        }))
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var first = engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, cancel.Token);
            await model.Entered.Task.WaitAsync(Ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            var second = await engine.SearchAsync(new UseCaseQuery { Text = "inbox", Language = "en" }, Ct);

            Assert.Equal(1, loads);
            Assert.Equal(0, model.Disposals);
            Assert.Equal(UseCaseSearchMode.Hybrid, second.Mode);
        }

        Assert.Equal(1, model.Disposals);
    }

    /// <summary>#536: a provider's own timeout is not the caller's cancellation — the model is marked unavailable and released.</summary>
    [Fact]
    public async Task A_provider_timeout_on_the_sheets_marks_the_model_unavailable_and_releases_it()
    {
        var loads = 0;
        using var model = new FakeControlledEmbeddingProvider { Failure = new TaskCanceledException("the provider timed out") };
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
        {
            loads++;
            return model;
        });

        var first = await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);
        var second = await engine.SearchAsync(new UseCaseQuery { Text = "invoice", Language = "en" }, Ct);

        Assert.Equal(1, loads);
        Assert.Equal(1, model.Disposals);
        Assert.Equal(UseCaseSearchMode.Bm25, first.Mode);
        Assert.Contains("the provider timed out", first.Degraded, StringComparison.Ordinal);
        Assert.Equal(first.Degraded, second.Degraded);
    }

    /// <summary>#536: a provider timeout on one query degrades that query only; the model stays.</summary>
    [Fact]
    public async Task A_provider_timeout_on_a_query_degrades_that_query_only()
    {
        using var model = new FakeControlledEmbeddingProvider();
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model);
        await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);

        model.Failure = new TaskCanceledException("the provider timed out");
        var timedOut = await engine.SearchAsync(new UseCaseQuery { Text = "invoice", Language = "en" }, Ct);
        var next = await engine.SearchAsync(new UseCaseQuery { Text = "inbox", Language = "en" }, Ct);

        Assert.StartsWith("the local embedding model failed on this query: ", timedOut.Degraded, StringComparison.Ordinal);
        Assert.Equal(UseCaseSearchMode.Hybrid, next.Mode);
        Assert.Equal(0, model.Disposals);
    }

    /// <summary>#536: Dispose during a search never releases the model under the embed; the search releases it as it ends.</summary>
    [Fact]
    public async Task Disposing_during_a_search_releases_the_model_once_the_search_ends()
    {
        using var model = new FakeControlledEmbeddingProvider();
        var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model);
        await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);

        var hold = new TaskCompletionSource();
        model.Hold = hold;
        model.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = engine.SearchAsync(new UseCaseQuery { Text = "inbox", Language = "en" }, Ct);
        await model.Entered.Task.WaitAsync(Ct);

        engine.Dispose();
        Assert.Equal(0, model.Disposals);

        hold.SetResult();
        var answer = await running;

        Assert.Equal(UseCaseSearchMode.Hybrid, answer.Mode);
        Assert.Equal(1, model.Disposals);
        Assert.False(model.DisposedWhileEmbedding);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct));
    }

    /// <summary>#536: the engine owns the provider — one whose sheets fail to embed is released at once.</summary>
    [Fact]
    public async Task A_model_that_fails_on_the_sheets_is_released_at_once()
    {
        using var model = new FakeControlledEmbeddingProvider { Failure = new InvalidOperationException("broken session") };
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model);

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);

        Assert.Equal(1, model.Disposals);
        Assert.Equal("the local embedding model failed to load: broken session", answer.Degraded);
    }

    /// <summary>#536: two hybrid searches at once load the model once - the second waits for the first's load at the gate.</summary>
    [Fact]
    public async Task Two_concurrent_hybrid_searches_load_the_model_once()
    {
        var loads = 0;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var model = new FakeControlledEmbeddingProvider { Hold = hold };
        using var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
        {
            Interlocked.Increment(ref loads);
            return model;
        });

        var first = engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);
        await model.Entered.Task.WaitAsync(Ct);
        // The first search holds the gate, its sheets' embed held open: the second is started while it waits.
        var second = engine.SearchAsync(new UseCaseQuery { Text = "invoice", Language = "en" }, Ct);
        Assert.False(second.IsCompleted);

        hold.SetResult();
        var answers = await Task.WhenAll(first, second);

        Assert.Equal(1, loads);
        Assert.All(answers, answer => Assert.Equal(UseCaseSearchMode.Hybrid, answer.Mode));
        // One batch for the sheets, then one per query.
        Assert.Equal(3, model.Batches);
    }

    /// <summary>
    /// #536: a search already started, waiting at the gate when Dispose runs, answers by terms with the reason; it never
    /// throws <see cref="ObjectDisposedException"/>, and never loads the model again.
    /// </summary>
    [Fact]
    public async Task A_search_waiting_for_the_model_when_Dispose_runs_answers_by_terms()
    {
        var loads = 0;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var model = new FakeControlledEmbeddingProvider { Hold = hold };
        var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () =>
        {
            Interlocked.Increment(ref loads);
            return model;
        });

        var holder = engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);
        await model.Entered.Task.WaitAsync(Ct);
        var waiting = engine.SearchAsync(new UseCaseQuery { Text = "invoice", Language = "en" }, Ct);

        engine.Dispose();
        Assert.Equal(0, model.Disposals);
        hold.SetResult();

        var held = await holder;
        var waited = await waiting;

        Assert.Equal(UseCaseSearchMode.Hybrid, held.Mode);
        Assert.Equal(UseCaseSearchMode.Bm25, waited.Mode);
        Assert.Equal("the search engine was disposed while this search waited for the local embedding model", waited.Degraded);
        Assert.NotEmpty(waited.Matches);
        Assert.Equal(1, loads);
        Assert.Equal(1, model.Disposals);
        Assert.False(model.DisposedWhileEmbedding);
    }

    /// <summary>#536: a provider whose disposal throws never replaces the reason the search fell back to terms.</summary>
    [Fact]
    public async Task A_provider_that_throws_on_disposal_keeps_the_fall_back_reason()
    {
        using var model = new FakeControlledEmbeddingProvider
        {
            Failure = new InvalidOperationException("broken session"),
            DisposeFailure = new InvalidOperationException("dispose failed"),
        };
        var engine = UseCaseFixtures.Engine(UseCaseSearchMode.Hybrid, () => model);

        var answer = await engine.SearchAsync(new UseCaseQuery { Text = "email", Language = "en" }, Ct);
        engine.Dispose();

        Assert.Equal(UseCaseSearchMode.Bm25, answer.Mode);
        Assert.Equal("the local embedding model failed to load: broken session", answer.Degraded);
        Assert.Equal(1, model.Disposals);
        model.DisposeFailure = null;
    }

    [Fact]
    public void A_policy_cannot_be_changed_by_a_cast()
    {
        Assert.False(UseCaseSearchPolicy.Default.Modes is IDictionary<string, UseCaseSearchMode> { IsReadOnly: false });
    }

    private static IEmbeddingProvider Unused() => throw new InvalidOperationException("unused");

    [Fact]
    public void The_default_policy_names_a_mode_for_each_of_the_five_languages()
    {
        foreach (var language in UseCaseLanguages.All)
            Assert.True(UseCaseSearchPolicy.Default.Modes.ContainsKey(language), language);

        using var engine = new UseCaseSearchEngine(UseCaseFixtures.Catalog(), UseCaseSearchPolicy.Default, Unused);
        Assert.NotNull(engine);
    }
}
