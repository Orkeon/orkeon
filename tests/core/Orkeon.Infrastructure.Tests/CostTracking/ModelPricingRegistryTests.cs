using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Infrastructure.CostTracking;
using Orkeon.Infrastructure.Tests.Doubles;

namespace Orkeon.Infrastructure.Tests.CostTracking;

/// <summary>What <see cref="ModelPricingRegistry"/> prices for a provider and a model.</summary>
public sealed class ModelPricingRegistryTests
{
    private const double NoCacheRead = -1;

    private static ModelPricingRegistry Create(FakeLoggerFactory logs, params ModelPricing[] custom)
    {
        var options = new CostTrackingOptions();
        foreach (var pricing in custom)
        {
            options.CustomPricings.Add(pricing);
        }

        return new ModelPricingRegistry(
            Options.Create(options),
            logs.CreateLogger<ModelPricingRegistry>());
    }

    // Excluded on purpose: Hugging Face (unpriced by decision), OpenRouter (vendor cost),
    // ollama and Docker Model Runner (local, zero cost).
    [Theory]
    [Trait("BR", "CH-08")]
    [InlineData("deepseek", "deepseek-flash", 0.30, 0.006, 1.20)]
    [InlineData("zai", "glm-5.3-flashx", 0.37, 0.075, 1.25)]
    [InlineData("zai", "glm-5.3-flash", 0.15, 0.03, 0.50)]
    [InlineData("zai", "glm-5.3", 1.4, 0.26, 4.4)]
    [InlineData("kimi", "kimi-k3.1-pro", 2, 0.2, 10)]
    [InlineData("kimi", "kimi-k3", 3, NoCacheRead, 15)]
    [InlineData("qwen", "qwen3.7-plus", 0.4, NoCacheRead, 1.6)]
    [InlineData("gemini", "gemini-3.8-flash", 1.50, 0.15, 7.50)]
    [InlineData("gemini", "gemini-3.7-flash", 0.75, NoCacheRead, 3.75)]
    [InlineData("mistral", "mistral-medium-2604", 1.50, NoCacheRead, 7.50)]
    [InlineData("grok", "grok-4.6", 2, 0.5, 6)]
    [InlineData("grok", "grok-4.7", 2, 0.5, 6)]
    [InlineData("minimax", "MiniMax-M3", 0.30, NoCacheRead, 1.20)]
    [InlineData("minimax", "minimax-m3", 0.30, NoCacheRead, 1.20)]
    [InlineData("together", "zai-org/GLM-5.3-Flash", 0.15, NoCacheRead, 0.50)]
    public void ShouldPriceTheDefaultModel_OfEveryPaidProvider(
        string provider, string model, double input, double cacheRead, double output)
    {
        using var logs = new FakeLoggerFactory();
        var pricing = Create(logs).TryGetPricing(provider, model);

        Assert.NotNull(pricing);
        Assert.Equal((decimal)input, pricing.PromptPricePerMillion);
        Assert.Equal((decimal)output, pricing.CompletionPricePerMillion);
        if (cacheRead >= 0)
        {
            Assert.Equal((decimal)cacheRead, pricing.CacheReadPricePerMillion);
        }
    }

    // Read from the defaults themselves, so a renamed default model is caught unpriced. The provider is the
    // field name: every provider's Name matches it case-insensitively.
    public static TheoryData<string, string> PaidDefaultModels()
    {
        string[] unpriced = ["HuggingFace", "OpenRouter", "Ollama", "DockerModelRunner"];
        var data = new TheoryData<string, string>();
        foreach (var field in typeof(Orkeon.Constants.Llm.LlmProviderDefaultModels).GetFields(
                     System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            if (field.IsLiteral || field.FieldType != typeof(string) || unpriced.Contains(field.Name))
            {
                continue;
            }

            data.Add(field.Name, (string)field.GetValue(null)!);
        }

        return data;
    }

    [Theory]
    [Trait("BR", "CH-08")]
    [MemberData(nameof(PaidDefaultModels))]
    public void ShouldPriceEveryPaidDefaultModel_ReadFromTheDefaults(string provider, string model)
    {
        using var logs = new FakeLoggerFactory();

        var pricing = Create(logs).TryGetPricing(provider, model);

        Assert.NotNull(pricing);
        Assert.True(pricing.PromptPricePerMillion > 0, $"{provider} '{model}' has no input price");
    }

    [Fact]
    [Trait("BR", "CH-10")]
    public void ShouldNotPriceEveryModel_WhenACustomPricingHasNoPattern()
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs, new ModelPricing
        {
            ModelPattern = "",
            PromptPricePerMillion = 1m,
            CompletionPricePerMillion = 1m,
        });

        Assert.Null(registry.TryGetPricing("some-provider", "an-unknown-model"));
    }

    /// <summary>The defaults of 2027-01-02 carry their own rows: an older prefix would misprice them.</summary>
    [Theory]
    [InlineData("openai", "gpt-6-sol", 2, 10, null)]
    [InlineData("anthropic", "claude-sonnet-5-6", 2, 10, 0.10)]
    [InlineData("anthropic", "claude-opus-5-6", 4, 20, 0.20)]
    public void ShouldPriceTheModelsOfJanuary2027(string provider, string model, double prompt, double completion, double? cacheRead)
    {
        using var logs = new FakeLoggerFactory();

        var pricing = Create(logs).TryGetPricing(provider, model);

        Assert.NotNull(pricing);
        Assert.Equal((decimal)prompt, pricing.PromptPricePerMillion);
        Assert.Equal((decimal)completion, pricing.CompletionPricePerMillion);
        Assert.Equal((decimal?)cacheRead, pricing.CacheReadPricePerMillion);
    }

    [Fact]
    [Trait("BR", "CH-08")]
    public void ShouldKeepTheOpenAIAndAnthropicPrices_WhenTheTableGrows()
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs);

        var sol = registry.TryGetPricing("openai", "gpt-5.6-sol");
        var gpt4o = registry.TryGetPricing("openai", "gpt-4o");
        var sonnet = registry.TryGetPricing("anthropic", "claude-sonnet-5");
        var opus = registry.TryGetPricing("anthropic", "claude-opus-4");

        Assert.NotNull(sol);
        Assert.Equal(5.00m, sol.PromptPricePerMillion);
        Assert.Equal(30.00m, sol.CompletionPricePerMillion);
        Assert.NotNull(gpt4o);
        Assert.Equal(2.50m, gpt4o.PromptPricePerMillion);
        Assert.Equal(10.00m, gpt4o.CompletionPricePerMillion);
        Assert.NotNull(sonnet);
        Assert.Equal(2.00m, sonnet.PromptPricePerMillion);
        Assert.Equal(10.00m, sonnet.CompletionPricePerMillion);
        Assert.Equal(0.20m, sonnet.CacheReadPricePerMillion);
        Assert.NotNull(opus);
        Assert.Equal(15.00m, opus.PromptPricePerMillion);
        Assert.Equal(75.00m, opus.CompletionPricePerMillion);
    }

    [Theory]
    [Trait("BR", "CH-11")]
    [InlineData("gemini-3.8-flash", 1.5, 7.5)]
    [InlineData("gemini-3.7-flash", 0.75, 3.75)]
    public void ShouldPriceAGatewayByItsOwnRow_WhenTheVendorSharesTheModelId(string model, double vendorInput, double vendorOutput)
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs);

        var gateway = registry.TryGetPricing("mammouth", model);
        var vendor = registry.TryGetPricing("gemini", model);

        Assert.NotNull(gateway);
        Assert.Equal(1.5m, gateway.PromptPricePerMillion);
        Assert.Equal(7.5m, gateway.CompletionPricePerMillion);
        Assert.NotNull(vendor);
        Assert.Equal((decimal)vendorInput, vendor.PromptPricePerMillion);
        Assert.Equal((decimal)vendorOutput, vendor.CompletionPricePerMillion);
    }

    [Theory]
    [Trait("BR", "CH-09")]
    [InlineData("ollama", "llama3.2")]
    [InlineData("ollama", "some-unlisted-local-model")]
    [InlineData("OpenAI", "ai/granite-4.0-h-tiny")]
    public void ShouldCostNothingWithoutWarning_WhenTheProviderIsLocal(string provider, string model)
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs);

        var pricing = registry.TryGetPricing(provider, model);
        var cost = registry.CalculateCost(provider, model, 1_000_000, 1_000_000);

        Assert.NotNull(pricing);
        Assert.Equal(0m, cost);
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    [Trait("BR", "CH-10")]
    public void ShouldWarnOncePerModel_NamingCustomPricings_WhenAModelHasNoPrice()
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs);

        registry.CalculateCost("openai", "no-such-model-x", 10, 10);
        registry.CalculateCost("no-such-model-x", 10, 10);
        registry.CalculateCost("openai", "no-such-model-x", 10, 10);
        var afterFirst = logs.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        registry.CalculateCost("openai", "no-such-model-y", 10, 10);
        registry.CalculateCost("openai", "no-such-model-x", 10, 10);
        var afterSecond = logs.Entries.Where(e => e.Level == LogLevel.Warning).ToList();

        Assert.Single(afterFirst);
        Assert.Contains("Orkeon:CostTracking:CustomPricings", afterFirst[0].Message, StringComparison.Ordinal);
        Assert.Equal(2, afterSecond.Count);
        Assert.Contains("no-such-model-y", afterSecond[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "CH-11")]
    public void ShouldApplyACustomPricingScopedToAProvider()
    {
        var scoped = new ModelPricing
        {
            ModelPattern = "scoped-custom-model",
            Provider = "x",
            PromptPricePerMillion = 7m,
            CompletionPricePerMillion = 9m,
        };
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs, scoped);

        var forX = registry.TryGetPricing("x", "scoped-custom-model");
        var forOther = registry.TryGetPricing("y", "scoped-custom-model");

        Assert.NotNull(forX);
        Assert.Equal(7m, forX.PromptPricePerMillion);
        Assert.Equal(9m, forX.CompletionPricePerMillion);
        Assert.Null(forOther);
    }

    private static ModelPricing Row(string pattern, decimal input, decimal output, string? provider = null) => new()
    {
        ModelPattern = pattern,
        Provider = provider,
        PromptPricePerMillion = input,
        CompletionPricePerMillion = output,
    };

    [Theory]
    [Trait("BR", "CH-36")]
    [InlineData("deepseek", "deepseek-flash", "deepseek-flash")]
    [InlineData("zai", "glm-5.3-flash-ultra", "glm-5.3-flash-ultra")]
    public void ShouldUseTheCustomPrice_WhenAProviderlessCustomRowNamesABuiltInModel(
        string provider, string model, string pattern)
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs, Row(pattern, 41m, 43m));

        var pricing = registry.TryGetPricing(provider, model);

        Assert.NotNull(pricing);
        Assert.Equal(41m, pricing.PromptPricePerMillion);
        Assert.Equal(43m, pricing.CompletionPricePerMillion);
    }

    [Fact]
    [Trait("BR", "CH-36")]
    public void ShouldApplyAProviderNamingCustomRowToThatProviderOnly()
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(
            logs,
            Row("gemini-3.7-flash", 9m, 11m, provider: "gemini"),
            Row("providerless-model", 5m, 6m));

        var gemini = registry.TryGetPricing("gemini", "gemini-3.7-flash");
        var gateway = registry.TryGetPricing("mammouth", "gemini-3.7-flash");
        var anyA = registry.TryGetPricing("alpha", "providerless-model");
        var anyB = registry.TryGetPricing("beta", "providerless-model");

        Assert.Equal(9m, gemini?.PromptPricePerMillion);
        Assert.Equal(1.5m, gateway?.PromptPricePerMillion);
        Assert.Equal(5m, anyA?.PromptPricePerMillion);
        Assert.Equal(5m, anyB?.PromptPricePerMillion);
    }

    [Fact]
    [Trait("BR", "CH-36")]
    public void ShouldKeepTodaysPrecedence_WhenRegisterPricingIsCalledAfterConstruction()
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs);

        registry.RegisterPricing("deepseek-flash", Row("deepseek-flash", 41m, 43m));
        var pricing = registry.TryGetPricing("deepseek", "deepseek-flash");

        Assert.Equal(0.30m, pricing?.PromptPricePerMillion);
        Assert.Equal(1.20m, pricing?.CompletionPricePerMillion);
    }

    [Fact]
    [Trait("BR", "CH-36")]
    public void ShouldPriceTheCacheRead_ForDeepSeekAndGemini()
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(logs);

        var deepseek = registry.TryGetPricing("deepseek", "deepseek-flash");
        var flash38 = registry.TryGetPricing("gemini", "gemini-3.8-flash");
        var flash37 = registry.TryGetPricing("gemini", "gemini-3.7-flash");

        Assert.Equal(0.006m, deepseek?.CacheReadPricePerMillion);
        Assert.Equal(1.50m, flash38?.PromptPricePerMillion);
        Assert.Equal(7.50m, flash38?.CompletionPricePerMillion);
        Assert.Equal(0.15m, flash38?.CacheReadPricePerMillion);
        Assert.Equal(0.75m, flash37?.PromptPricePerMillion);
        Assert.Equal(3.75m, flash37?.CompletionPricePerMillion);
        Assert.Null(flash37?.CacheReadPricePerMillion);
    }

    [Fact]
    [Trait("BR", "CH-36")]
    public void ShouldListTheEffectiveProviderlessRows_WhenCustomRowsOverrideOrAddModels()
    {
        using var logs = new FakeLoggerFactory();
        var registry = Create(
            logs,
            Row("gpt-4o", 71m, 73m),
            Row("brand-new-model-ch36", 5m, 6m));

        var all = registry.GetAllPricings();

        Assert.Equal(71m, registry.TryGetPricing("gpt-4o")?.PromptPricePerMillion);
        Assert.Equal(71m, all["gpt-4o"].PromptPricePerMillion);
        Assert.Equal(73m, all["gpt-4o"].CompletionPricePerMillion);
        Assert.Equal(5m, registry.TryGetPricing("brand-new-model-ch36")?.PromptPricePerMillion);
        Assert.Equal(5m, all["brand-new-model-ch36"].PromptPricePerMillion);
        Assert.Equal(6m, all["brand-new-model-ch36"].CompletionPricePerMillion);
    }
}
