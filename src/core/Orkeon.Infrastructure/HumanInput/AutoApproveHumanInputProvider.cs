using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.HumanInput;

namespace Orkeon.Infrastructure.HumanInput;

/// <summary>
/// Non-interactive <see cref="IHumanInputProvider"/> that auto-approves every request.
/// Used in batch runners and tests where no human is present.
/// </summary>
/// <remarks>
/// Behaviour:
/// - <see cref="GetInputAsync"/> returns the context's default value, or <c>"approved"</c>.
/// - <see cref="GetConfirmationAsync"/> always returns <c>true</c>.
/// - <see cref="GetChoiceAsync"/> returns the default value, the first option, or <c>"approved"</c>.
/// - <see cref="GetFormAsync"/> answers each question with its recommended option, or nothing — every question
///   nothing when the context has a default value — and says <see cref="HumanInputFormResult.WasDefault"/>.
/// </remarks>
public sealed partial class AutoApproveHumanInputProvider : IHumanInputProvider
{
    private const string DefaultResponse = "approved";

    // The recommended option when it names one, else the first; the default answer without options.
    private static string RecommendedOrFirst(HumanInputContext context)
    {
        if (context.Options is not { Count: > 0 } options)
            return DefaultResponse;

        var index = context.Recommended is { } rec && rec >= 0 && rec < options.Count ? rec : 0;
        return options[index];
    }

    private readonly ILogger<AutoApproveHumanInputProvider> _logger;
    private readonly HumanInputHeadlessPolicy _policy;

    /// <summary>Initializes a new instance of <see cref="AutoApproveHumanInputProvider"/>.</summary>
    /// <param name="logger">Optional logger.</param>
    public AutoApproveHumanInputProvider(ILogger<AutoApproveHumanInputProvider>? logger = null)
    {
        _logger = logger ?? NullLogger<AutoApproveHumanInputProvider>.Instance;
    }

    /// <summary>Initializes a new instance with options.</summary>
    public AutoApproveHumanInputProvider(HumanInputOptions options, ILogger<AutoApproveHumanInputProvider>? logger = null)
        : this(logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _policy = options.HeadlessPolicy;
    }

    /// <inheritdoc />
    public Task<string> GetInputAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ThrowIfRefusing();
        var response = !string.IsNullOrEmpty(context.DefaultValue) ? context.DefaultValue : DefaultResponse;
        LogAutoApproved(context.InputType, response);
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public Task<bool> GetConfirmationAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_policy == HumanInputHeadlessPolicy.Refuse)
        {
            return Task.FromResult(false);
        }
        LogAutoApproved(context.InputType, "true");
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task<string> GetChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ThrowIfRefusing();
        string response;
        if (!string.IsNullOrEmpty(context.DefaultValue))
        {
            response = context.DefaultValue;
        }
        else
        {
            response = RecommendedOrFirst(context);
        }
        LogAutoApproved(context.InputType, response);
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetMultiChoiceAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ThrowIfRefusing();
        var response = RecommendedOrFirst(context);
        LogAutoApproved(context.InputType, response);
        return Task.FromResult<IReadOnlyList<string>>([response]);
    }

    /// <inheritdoc />
    public Task<HumanInputFormResult> GetFormAsync(HumanInputContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfRefusing();
        // Nobody is asked: no question gets more than its recommended option, and a caller that set a default value
        // to tell nobody's answer from a person's gets none at all.
        var answers = context.Questions.Select(q =>
            string.IsNullOrEmpty(context.DefaultValue) && q.Recommended is { } rec && rec >= 0 && rec < q.Options.Count
                ? new HumanInputAnswer(q.Id) { Values = [q.Options[rec].Label] }
                : new HumanInputAnswer(q.Id)).ToList();
        var answered = answers.Count(a => a.Answered);
        LogFormAutoApproved(context.InputType, answered, answers.Count);
        return Task.FromResult(new HumanInputFormResult { Answers = answers, WasDefault = true });
    }

    /// <inheritdoc />
    public bool AsksAPerson => false;

    /// <inheritdoc />
    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    private void ThrowIfRefusing()
    {
        if (_policy == HumanInputHeadlessPolicy.Refuse)
        {
            throw new HumanInputRefusedException("Human input refused: no operator is present (HeadlessPolicy=Refuse).");
        }
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "Auto-approved human input request (input_type={InputType}, response={Response})")]
    private partial void LogAutoApproved(string inputType, string response);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "Auto-approved human input form (input_type={InputType}, {Answered} of {Count} answered)")]
    private partial void LogFormAutoApproved(string inputType, int answered, int count);
}
