using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.SharedKernel.ValueObjects;
using Orkeon.Infrastructure.CostTracking;
using Orkeon.Infrastructure.LLMs;
using Orkeon.Infrastructure.Tests.Doubles;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Infrastructure.Session;
using Orkeon.Infrastructure.Tools;

namespace Orkeon.Infrastructure.Tests.Session;

/// <summary>
/// The session buffer primitive and the three session tools
/// (<c>session_store</c>, <c>session_snip</c>, <c>token_budget</c>).
/// </summary>
public sealed class SessionBufferAndToolsTests
{
    private static SessionMessage Msg(string role, string content) => new() { Role = role, Content = content };

    private static Dictionary<string, object?> ResultDict(ToolCallResponse resp)
    {
        Assert.True(resp.Success, resp.Error);
        return Assert.IsType<Dictionary<string, object?>>(resp.Result);
    }

    // ── Buffer service ──────────────────────────────────────────────────────

    [Fact]
    public void Replace_then_get_round_trips()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[] { Msg("user", "hi"), Msg("assistant", "hello") });

        var messages = buffer.GetMessages();
        Assert.Equal(2, messages.Count);
        Assert.Equal("user", messages[0].Role);
        Assert.Equal("hello", messages[1].Content);
        Assert.Equal(2, buffer.MessageCount);
    }

    [Fact]
    public void Truncate_keeps_head_plus_last_n_turns()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[]
        {
            Msg("system", "S"), Msg("user", "1"), Msg("assistant", "2"),
            Msg("user", "3"), Msg("assistant", "4"), Msg("user", "5"), Msg("assistant", "6"),
        });

        var cut = buffer.Truncate(retainTurns: 2);

        var kept = buffer.GetMessages();
        Assert.Equal(5, kept.Count);              // head + last 2 turns
        Assert.Equal("system", kept[0].Role);     // head preserved
        Assert.Equal("3", kept[1].Content);
        Assert.Equal("6", kept[4].Content);
        Assert.Equal(2, cut.RemovedCount);
        Assert.Equal(3, cut.KeptFromIndex);
    }

    [Fact]
    public void Truncate_between_turns_keeps_the_tool_traces_of_the_kept_turns()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[]
        {
            Msg("system", "S"),
            Msg("user", "1"), Msg("tool", "t1"), Msg("assistant", "2"),
            Msg("user", "3"), Msg("tool", "t3a"), Msg("tool", "t3b"), Msg("assistant", "4"),
            Msg("user", "5"), Msg("tool", "t5"), Msg("note", "n5"), Msg("assistant", "6"),
        });

        var cut = buffer.Truncate(retainTurns: 2);

        var kept = buffer.GetMessages();
        Assert.Equal(["S", "3", "t3a", "t3b", "4", "5", "t5", "n5", "6"], kept.Select(m => m.Content));
        Assert.Equal(3, cut.RemovedCount);
        Assert.Equal(4, cut.KeptFromIndex);
    }

    [Fact]
    public void Truncate_removes_nothing_when_fewer_turns_than_asked()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[]
        {
            Msg("system", "S"), Msg("user", "1"), Msg("assistant", "2"), Msg("user", "3"), Msg("assistant", "4"),
        });

        var cut = buffer.Truncate(retainTurns: 3);

        Assert.Equal(5, buffer.MessageCount);
        Assert.Equal(0, cut.RemovedCount);
        Assert.Equal(-1, cut.KeptFromIndex);
    }

    [Fact]
    public void Truncate_removes_nothing_when_the_buffer_has_no_user_message()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[]
        {
            Msg("system", "S"), Msg("assistant", "a"), Msg("tool", "t"), Msg("assistant", "b"), Msg("note", "n"),
        });

        var cut = buffer.Truncate(retainTurns: 1);

        Assert.Equal(5, buffer.MessageCount);
        Assert.Equal(0, cut.RemovedCount);
        Assert.Equal(-1, cut.KeptFromIndex);
    }

    [Fact]
    public void Truncate_zero_keeps_the_head_only()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[]
        {
            Msg("system", "S"), Msg("user", "1"), Msg("tool", "t"), Msg("assistant", "2"),
        });

        var cut = buffer.Truncate(retainTurns: 0);

        var kept = buffer.GetMessages();
        Assert.Single(kept);
        Assert.Equal("S", kept[0].Content);
        Assert.Equal(3, cut.RemovedCount);
        Assert.Equal(-1, cut.KeptFromIndex);
    }

    [Fact]
    public void Truncate_negative_counts_as_zero_and_a_head_inside_the_tail_is_not_duplicated()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[] { Msg("user", "1"), Msg("assistant", "2") });

        Assert.Equal(0, buffer.Truncate(retainTurns: 1).RemovedCount);   // the head starts the kept turn
        Assert.Equal(2, buffer.MessageCount);

        var cut = buffer.Truncate(retainTurns: -4);
        Assert.Equal(1, cut.RemovedCount);
        Assert.Equal(["1"], buffer.GetMessages().Select(m => m.Content));
    }

    [Fact]
    public void Reset_clears_and_reports_removed()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[] { Msg("user", "a"), Msg("user", "b") });

        var removed = buffer.Reset();

        Assert.Equal(2, removed);
        Assert.Empty(buffer.GetMessages());
    }

    [Fact]
    public void AppendNote_and_SetTitle_reflected_in_metadata()
    {
        var buffer = new InMemorySessionBufferService();
        Assert.True(buffer.AppendNote("remember this"));
        Assert.True(buffer.SetTitle("My Session"));

        var meta = buffer.GetMetadata();
        Assert.Equal("My Session", meta.Title);
        Assert.Equal(1, meta.MessageCount);
        Assert.False(string.IsNullOrEmpty(meta.SessionId));
    }

    [Fact]
    public void EstimateTokenCount_grows_with_content()
    {
        var buffer = new InMemorySessionBufferService();
        var empty = buffer.EstimateTokenCount();
        buffer.ReplaceMessages(new[] { Msg("user", new string('x', 400)) });
        var full = buffer.EstimateTokenCount();

        Assert.Equal(0, empty);
        Assert.True(full >= 100, $"expected ≥100 tokens for 400 chars, got {full}");
    }

    [Fact]
    public void AppendNote_rejects_blank()
    {
        var buffer = new InMemorySessionBufferService();
        Assert.False(buffer.AppendNote("  "));
        Assert.Empty(buffer.GetMessages());
    }

    [Fact]
    public void State_bag_round_trips_removes_and_survives_message_rewrites()
    {
        var buffer = new InMemorySessionBufferService();

        Assert.Null(buffer.GetState("autocompact_failures"));

        buffer.SetState("autocompact_failures", "2");
        Assert.Equal("2", buffer.GetState("autocompact_failures"));

        // Message rewrites (compaction) must not touch the state bag.
        buffer.ReplaceMessages(new[] { Msg("user", "a") });
        buffer.Truncate(retainTurns: 0);
        Assert.Equal("2", buffer.GetState("autocompact_failures"));

        buffer.SetState("autocompact_failures", null);
        Assert.Null(buffer.GetState("autocompact_failures"));
    }

    [Fact]
    public void Reset_clears_the_state_bag()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.SetState("k", "v");

        buffer.Reset();

        Assert.Null(buffer.GetState("k"));
    }

    // ── SessionStoreTool ────────────────────────────────────────────────────

    [Fact]
    public async Task SessionStore_write_then_read_round_trips()
    {
        var buffer = new InMemorySessionBufferService();
        using var tool = new SessionStoreTool(buffer);

        var write = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "write_messages",
            ["messages"] = new List<object>
            {
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = "ping" },
                new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = "pong" },
            },
        }), TestContext.Current.CancellationToken);
        ResultDict(write);
        Assert.Equal(2, buffer.MessageCount);

        var read = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "read_messages",
        }), TestContext.Current.CancellationToken);
        var dict = ResultDict(read);
        var messages = Assert.IsType<System.Collections.IEnumerable>(dict["messages"], exactMatch: false);
        Assert.Equal(2, messages.Cast<object>().Count());
    }

    [Fact]
    public async Task SessionStore_truncate_reports_removed_count()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(Enumerable.Range(0, 6).Select(i => Msg(i % 2 == 0 ? "user" : "assistant", i.ToString())).ToArray());
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "truncate",
            ["retain_count"] = 2,
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        Assert.Equal(1, Convert.ToInt32(dict["removed_count"]));   // 3 turns of 2 -> head + last 2 turns
    }

    [Fact]
    public async Task SessionStore_get_metadata_returns_metadata()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.SetTitle("T");
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "get_metadata",
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        Assert.NotNull(dict["metadata"]);
    }

    [Fact]
    public async Task SessionStore_set_state_then_get_state_round_trips()
    {
        var buffer = new InMemorySessionBufferService();
        using var tool = new SessionStoreTool(buffer);

        var set = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "set_state",
            ["key"] = "autocompact_failures",
            ["value"] = "3",
        }), TestContext.Current.CancellationToken);
        ResultDict(set);

        var get = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "get_state",
            ["key"] = "autocompact_failures",
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(get);
        Assert.Equal("3", dict["value"]);
    }

    [Fact]
    public async Task SessionStore_get_state_of_unset_key_returns_null_value()
    {
        var buffer = new InMemorySessionBufferService();
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "get_state",
            ["key"] = "never_set",
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        Assert.True(!dict.TryGetValue("value", out var v) || v is null);
    }

    [Fact]
    public async Task ShouldReadSeveralKeysInOneCall_WhenGetStateTakesKeys()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.SetState("a", "1");
        buffer.SetState("b", "2");
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "get_state",
            ["keys"] = new List<string> { "a", "b", "missing" },
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        var values = Assert.IsType<System.Collections.IDictionary>(dict["values"], exactMatch: false);
        Assert.Equal("1", values["a"]);
        Assert.Equal("2", values["b"]);
        Assert.Null(values["missing"]);
        Assert.True(!dict.TryGetValue("value", out var v) || v is null);
    }

    [Fact]
    public async Task ShouldWriteAndRemoveSeveralKeysInOneCall_WhenSetStateTakesValuesAndKeys()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.SetState("gone", "x");
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "set_state",
            ["values"] = new Dictionary<string, object?> { ["a"] = "1", ["b"] = "2" },
            ["keys"] = new List<string> { "gone" },
        }), TestContext.Current.CancellationToken);

        ResultDict(resp);
        Assert.Equal("1", buffer.GetState("a"));
        Assert.Equal("2", buffer.GetState("b"));
        Assert.Null(buffer.GetState("gone"));
    }

    [Fact]
    public async Task ShouldAppendOneMessageWithoutReturningTheBuffer_WhenAppendMessageCalled()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages([Msg("user", "first"), Msg("assistant", "second")]);
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "append_message",
            ["role"] = "assistant",
            ["content"] = "third",
            ["timestamp"] = "2026-10-31T10:00:00Z",
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        Assert.True(!dict.TryGetValue("messages", out var m) || m is null);
        var messages = buffer.GetMessages();
        Assert.Equal(3, messages.Count);
        Assert.Equal("assistant", messages[^1].Role);
        Assert.Equal("third", messages[^1].Content);
        Assert.Equal("2026-10-31T10:00:00Z", messages[^1].Timestamp);
        Assert.Equal("first", messages[0].Content);
    }

    [Fact]
    public async Task ShouldRefuseAppendMessage_WhenRoleOrContentMissing()
    {
        var buffer = new InMemorySessionBufferService();
        using var tool = new SessionStoreTool(buffer);

        var noRole = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "append_message",
            ["content"] = "text",
        }), TestContext.Current.CancellationToken);
        var noContent = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "append_message",
            ["role"] = "user",
        }), TestContext.Current.CancellationToken);

        Assert.False(noRole.Success);
        Assert.False(noContent.Success);
        Assert.Equal(0, buffer.MessageCount);
    }

    [Fact]
    public async Task SessionStore_state_ops_without_key_fail()
    {
        var buffer = new InMemorySessionBufferService();
        using var tool = new SessionStoreTool(buffer);

        foreach (var op in new[] { "get_state", "set_state" })
        {
            var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
            {
                ["operation"] = op,
            }), TestContext.Current.CancellationToken);

            // The typed pipeline surfaces the operation's success=false at the protocol level.
            Assert.False(resp.Success);
        }
    }

    // ── SessionSnipTool ─────────────────────────────────────────────────────

    [Fact]
    public async Task SessionSnip_truncates_to_the_last_turns_and_names_the_kept_tail()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[]
        {
            Msg("system", "S"),
            Msg("user", "1"), Msg("tool", "t1"), Msg("assistant", "2"),
            Msg("user", "3"), Msg("tool", "t3"), Msg("assistant", "4"),
        });
        using var tool = new SessionSnipTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_snip", new Dictionary<string, object?>
        {
            ["retain_count"] = 1,
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        Assert.Equal(["S", "3", "t3", "4"], buffer.GetMessages().Select(m => m.Content));   // head + 1 whole turn
        Assert.Equal(3, Convert.ToInt32(dict["removed_count"]));
        Assert.Equal(4, Convert.ToInt32(dict["retained_count"]));
        Assert.Equal(4, Convert.ToInt32(dict["kept_from"]));
        Assert.False(dict.ContainsKey("kept_from_role"));   // kept_from always points at a user message
    }

    [Fact]
    public async Task SessionSnip_reports_no_kept_tail_when_nothing_is_removed()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[] { Msg("system", "S"), Msg("user", "1"), Msg("assistant", "2") });
        using var tool = new SessionSnipTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_snip", new Dictionary<string, object?>
        {
            ["retain_count"] = 3,
        }), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        Assert.Equal(0, Convert.ToInt32(dict["removed_count"]));
        Assert.Equal(3, Convert.ToInt32(dict["retained_count"]));
        Assert.Equal(-1, Convert.ToInt32(dict["kept_from"]));
    }

    // ── SessionStatsTool ────────────────────────────────────────────────────

    [Fact]
    [Trait("BR", "RT-12")]
    public async Task ShouldReportCacheWriteAndReadByModel_WhenSessionStatsCalled()
    {
        var sink = new MockLlmUsageSink();
        var mock = new MockLlmProvider { CacheWriteTokens = 100, CacheHitTokens = 40 };
        mock.SetGenerateResult(new LlmResponse { Content = "ok", Model = "stats-model", PromptTokens = 200, CompletionTokens = 20, TokensUsed = 220 });
        var metered = MeteredLlmProvider.Wrap(mock, sink);
        await metered.GenerateAsync("p", cancellationToken: TestContext.Current.CancellationToken);

        var manager = new CostBudgetManager(
            new ModelPricingRegistry(Options.Create(new CostTrackingOptions()), NullLogger<ModelPricingRegistry>.Instance),
            Options.Create(new CostTrackingOptions()), NullLogger<CostBudgetManager>.Instance);
        foreach (var e in sink.Recorded)
            manager.RecordUsage(e);
        using var tool = new SessionStatsTool(new InMemorySessionBufferService(), manager);

        var resp = await tool.CallAsync(new ToolCallRequest("session_stats", new Dictionary<string, object?>()), TestContext.Current.CancellationToken);

        Assert.True(resp.Success, resp.Error);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Result));
        Assert.True(doc.RootElement.TryGetProperty("by_model", out _));
        Assert.True(doc.RootElement.TryGetProperty("by_model_tokens", out var entries));
        var entry = Assert.Single(entries.EnumerateArray());
        Assert.Equal("stats-model", entry.GetProperty("model").GetString());
        Assert.Equal(200, entry.GetProperty("prompt_tokens").GetInt64());
        Assert.Equal(20, entry.GetProperty("completion_tokens").GetInt64());
        Assert.Equal(100, entry.GetProperty("cache_write_tokens").GetInt64());
        Assert.Equal(40, entry.GetProperty("cache_read_tokens").GetInt64());
    }

    [Fact]
    [Trait("BR", "CH-254")]
    public async Task ShouldReportNullCacheAndReasoning_WhenTheProviderReportedNone()
    {
        var manager = new CostBudgetManager(
            new ModelPricingRegistry(Options.Create(new CostTrackingOptions()), NullLogger<ModelPricingRegistry>.Instance),
            Options.Create(new CostTrackingOptions()), NullLogger<CostBudgetManager>.Instance);
        manager.RecordUsage(new CostUsageEvent { Model = "quiet-model", PromptTokens = 200, CompletionTokens = 20 });
        using var tool = new SessionStatsTool(new InMemorySessionBufferService(), manager);

        var resp = await tool.CallAsync(new ToolCallRequest("session_stats", new Dictionary<string, object?>()), TestContext.Current.CancellationToken);

        Assert.True(resp.Success, resp.Error);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Result));
        var entry = Assert.Single(doc.RootElement.GetProperty("by_model_tokens").EnumerateArray());
        Assert.Equal(200, entry.GetProperty("prompt_tokens").GetInt64());
        // The tool result drops a null member of a nested object: an unreported count is absent, never 0.
        Assert.False(entry.TryGetProperty("cache_write_tokens", out _));
        Assert.False(entry.TryGetProperty("cache_read_tokens", out _));
        Assert.False(entry.TryGetProperty("reasoning_tokens", out _));
    }

    [Fact]
    [Trait("BR", "CH-254")]
    public async Task ShouldReportZeroCache_WhenTheProviderReportedZero()
    {
        var manager = new CostBudgetManager(
            new ModelPricingRegistry(Options.Create(new CostTrackingOptions()), NullLogger<ModelPricingRegistry>.Instance),
            Options.Create(new CostTrackingOptions()), NullLogger<CostBudgetManager>.Instance);
        manager.RecordUsage(new CostUsageEvent { Model = "quiet-model", PromptTokens = 200, CompletionTokens = 20 });
        manager.RecordUsage(new CostUsageEvent { Model = "quiet-model", PromptTokens = 10, CompletionTokens = 2, CacheHitTokens = 0, ReasoningTokens = 4 });
        using var tool = new SessionStatsTool(new InMemorySessionBufferService(), manager);

        var resp = await tool.CallAsync(new ToolCallRequest("session_stats", new Dictionary<string, object?>()), TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Result));
        var entry = Assert.Single(doc.RootElement.GetProperty("by_model_tokens").EnumerateArray());
        Assert.Equal(0, entry.GetProperty("cache_read_tokens").GetInt64());
        Assert.Equal(4, entry.GetProperty("reasoning_tokens").GetInt64());
        Assert.False(entry.TryGetProperty("cache_write_tokens", out _));
    }

    // ── TokenBudgetTool ─────────────────────────────────────────────────────

    [Fact]
    public async Task TokenBudget_reports_window_used_and_available()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[] { Msg("user", new string('x', 4000)) });
        using var tool = new TokenBudgetTool(buffer, configuration: null);

        var resp = await tool.CallAsync(new ToolCallRequest("token_budget", new Dictionary<string, object?>()), TestContext.Current.CancellationToken);

        var dict = ResultDict(resp);
        var window = Convert.ToInt32(dict["context_window_tokens"]);
        var used = Convert.ToInt32(dict["used_tokens"]);
        var available = Convert.ToInt32(dict["available_tokens"]);
        Assert.Equal(200_000, window);
        Assert.True(used >= 1000);
        Assert.Equal(window - used, available);
    }

    /// <summary>
    /// GAP-40 — the window comes from the session settings the host bound and judged at its start;
    /// it was read at each call, and a value that was none became the default in silence.
    /// </summary>
    [Fact]
    public async Task TokenBudget_reports_the_window_of_the_session_settings()
    {
        var buffer = new InMemorySessionBufferService();
        var session = Microsoft.Extensions.Options.Options.Create(
            new Orkeon.Infrastructure.Session.CliSessionOptions { ContextWindowTokens = 32_000 });
        using var tool = new TokenBudgetTool(buffer, configuration: null, session);

        var resp = await tool.CallAsync(new ToolCallRequest("token_budget", new Dictionary<string, object?>()), TestContext.Current.CancellationToken);

        Assert.Equal(32_000, Convert.ToInt32(ResultDict(resp)["context_window_tokens"]));
    }

    /// <summary>#226 - token_budget says what fills the window, by kind of buffer entry.</summary>
    [Trait("BR", "CH-226")]
    [Fact]
    public async Task TokenBudget_splits_the_used_tokens_by_kind_of_entry()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.ReplaceMessages(new[]
        {
            Msg("system", new string('s', 396)),
            Msg("user", new string('u', 796)),
            Msg("assistant", new string('a', 1191)),
            Msg("tool", new string('t', 1596)),
            Msg("tool", new string('t', 396)),
            Msg("note", new string('n', 396)),
        });
        using var tool = new TokenBudgetTool(buffer, configuration: null);

        var resp = await tool.CallAsync(new ToolCallRequest("token_budget", new Dictionary<string, object?>()), TestContext.Current.CancellationToken);

        Assert.True(resp.Success, resp.Error);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Result));
        var used = doc.RootElement.GetProperty("used_tokens").GetInt32();
        var byKind = doc.RootElement.GetProperty("used_tokens_by_kind");
        Assert.Equal(100, byKind.GetProperty("system").GetInt32());
        Assert.Equal(200, byKind.GetProperty("user").GetInt32());
        Assert.Equal(300, byKind.GetProperty("assistant").GetInt32());
        Assert.Equal(500, byKind.GetProperty("tool").GetInt32());
        Assert.Equal(100, byKind.GetProperty("other").GetInt32());
        Assert.Equal(used, byKind.EnumerateObject().Sum(p => p.Value.GetInt32()));
    }

    /// <summary>
    /// #226 - used_tokens and its split come from one snapshot of the buffer: a buffer the loop grows between two
    /// reads still answers kinds that add up to used_tokens.
    /// </summary>
    [Trait("BR", "CH-226")]
    [Fact]
    public async Task TokenBudget_kinds_add_up_to_the_used_tokens_while_the_buffer_grows()
    {
        var buffer = new FakeGrowingSessionBufferService();
        buffer.ReplaceMessages(new[] { Msg("system", new string('s', 394)), Msg("note", new string('n', 396)) });
        using var tool = new TokenBudgetTool(buffer, configuration: null);

        var resp = await tool.CallAsync(new ToolCallRequest("token_budget", new Dictionary<string, object?>()), TestContext.Current.CancellationToken);

        Assert.True(resp.Success, resp.Error);
        Assert.Equal(1, buffer.Reads);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Result));
        var used = doc.RootElement.GetProperty("used_tokens").GetInt32();
        var byKind = doc.RootElement.GetProperty("used_tokens_by_kind");
        Assert.Equal(300, used);
        Assert.Equal(100, byKind.GetProperty("user").GetInt32());
        Assert.Equal(used, byKind.EnumerateObject().Sum(p => p.Value.GetInt32()));
    }

    [Trait("BR", "R-11")]
    [Fact]
    public void ShouldAllowRead_WhenPlanModeRunsGetState()
    {
        using var tool = new SessionStoreTool(new InMemorySessionBufferService());
        var access = ((Orkeon.Domain.Tools.IBaseTool)tool).AccessFor(new Dictionary<string, object?> { ["operation"] = "get_state" });

        Assert.Equal(Orkeon.Domain.Tools.ToolAccess.Read, access);
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldJudgeTheLastOperation_WhenTheKeyIsDoubledUnderAnotherCase()
    {
        using var tool = new SessionStoreTool(new InMemorySessionBufferService());
        var baseTool = (Orkeon.Domain.Tools.IBaseTool)tool;

        Assert.Equal(Orkeon.Domain.Tools.ToolAccess.Edit,
            baseTool.AccessFor(new Dictionary<string, object?> { ["operation"] = "read_messages", ["Operation"] = "append_message" }));
        Assert.Equal(Orkeon.Domain.Tools.ToolAccess.Read,
            baseTool.AccessFor(new Dictionary<string, object?> { ["Operation"] = "append_message", ["operation"] = "read_messages" }));
    }

    [Trait("BR", "R-11")]
    [Theory]
    [InlineData("set_state")]
    [InlineData("append_message")]
    [InlineData("reset")]
    [InlineData("truncate")]
    public async Task ShouldDenyWrite_WhenPlanModeRunsSetStateAppendResetOrTruncate(string operation)
    {
        using var tool = new SessionStoreTool(new InMemorySessionBufferService());
        var access = ((Orkeon.Domain.Tools.IBaseTool)tool).AccessFor(new Dictionary<string, object?> { ["operation"] = operation });
        var gate = new Orkeon.Infrastructure.Security.ModePermissionGate(isInteractive: false);

        var verdict = await gate.CheckAsync("session_store", new Dictionary<string, object?>(), "plan", access, TestContext.Current.CancellationToken);

        Assert.NotEqual(Orkeon.Domain.Tools.ToolAccess.Read, access);
        Assert.Equal(Orkeon.Application.Interfaces.Security.PermissionAction.Deny, verdict.Action);
    }

    [Trait("BR", "R-50")]
    [Fact]
    public async Task ShouldWriteEveryKeyUnderOneLock_WhenSetStateGetsSeveralValues()
    {
        var buffer = new FakeGrowingSessionBufferService();
        buffer.SetState("gone", "x");
        using var tool = new SessionStoreTool(buffer);
        var before = buffer.SetStateCalls;

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "set_state",
            ["values"] = new Dictionary<string, object?> { ["a"] = "1", ["b"] = "2" },
            ["keys"] = new List<string> { "gone" },
        }), TestContext.Current.CancellationToken);

        ResultDict(resp);
        Assert.Equal(1, buffer.SetStatesCalls);
        Assert.Equal(before, buffer.SetStateCalls);
        Assert.Equal("1", buffer.GetState("a"));
        Assert.Equal("2", buffer.GetState("b"));
        Assert.Null(buffer.GetState("gone"));
    }

    [Trait("BR", "R-50")]
    [Trait("BR", "R-56")]
    [Fact]
    public async Task ShouldRefuseSetState_WhenValuesAndKeysOverlap()
    {
        var buffer = new InMemorySessionBufferService();
        buffer.SetState("shared", "old");
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "set_state",
            ["values"] = new Dictionary<string, object?> { ["shared"] = "new", ["other"] = "1" },
            ["keys"] = new List<string> { "shared" },
        }), TestContext.Current.CancellationToken);

        Assert.False(resp.Success);
        Assert.Contains("shared", resp.Error);
        Assert.Equal("old", buffer.GetState("shared"));
        Assert.Null(buffer.GetState("other"));
    }

    [Trait("BR", "R-50")]
    [Fact]
    public async Task ShouldRefuseSetState_WhenSingleAndMultiKeyFormsAreMixed()
    {
        var buffer = new InMemorySessionBufferService();
        using var tool = new SessionStoreTool(buffer);

        var resp = await tool.CallAsync(new ToolCallRequest("session_store", new Dictionary<string, object?>
        {
            ["operation"] = "set_state",
            ["key"] = "single",
            ["value"] = "s",
            ["values"] = new Dictionary<string, object?> { ["a"] = "1" },
        }), TestContext.Current.CancellationToken);

        Assert.False(resp.Success);
        Assert.Null(buffer.GetState("single"));
        Assert.Null(buffer.GetState("a"));
    }
}
