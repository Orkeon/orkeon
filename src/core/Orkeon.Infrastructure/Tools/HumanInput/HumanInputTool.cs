using Microsoft.Extensions.Logging;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.Attributes;
using Orkeon.Domain.Constants.HumanInput;
using Orkeon.Domain.HumanInput;
using Orkeon.Tools.Abstractions.Base;

namespace Orkeon.Infrastructure.Tools.HumanInput;

// ── Request / Response records ────────────────────────────────────────

/// <summary>One option of a form question.</summary>
public record HumanInputFormOption
{
    /// <summary>Gets the option's label, what the answer carries when it is picked.</summary>
    [FieldSchema(Description = "The option's label: what the answer carries when it is picked", Example = "Keep the current format")]
    public string Label { get; init; } = "";

    /// <summary>Gets a line shown under the label.</summary>
    [FieldSchema(Description = "A line shown under the label: what picking the option means", IsRequired = false)]
    public string? Description { get; init; }
}

/// <summary>One question of a form (input_type=form): one tab of the panel.</summary>
public record HumanInputFormQuestion
{
    /// <summary>Gets the id the answer is matched by.</summary>
    [FieldSchema(Description = "Id the answer is matched by, unique in the form", Example = "scope")]
    public string Id { get; init; } = "";

    /// <summary>Gets the tab label.</summary>
    [FieldSchema(Description = "A word or two naming the question: the label of its tab", IsRequired = false, Example = "Scope")]
    public string Header { get; init; } = "";

    /// <summary>Gets the question.</summary>
    [FieldSchema(Description = "The question", Example = "Which modules does the change cover?")]
    public string Prompt { get; init; } = "";

    /// <summary>Gets a text set apart under the question.</summary>
    [FieldSchema(Description = "A text set apart under the question: what the answer changes", IsRequired = false)]
    public string? Detail { get; init; }

    /// <summary>Gets the options.</summary>
    [FieldSchema(Description = "The options; none leaves a free answer alone", IsRequired = false)]
    public IReadOnlyList<HumanInputFormOption> Options { get; init; } = [];

    /// <summary>Gets whether several options may be picked.</summary>
    [FieldSchema(Description = "True when several options may be checked", IsRequired = false)]
    public bool Multi { get; init; }

    /// <summary>Gets the index of the recommended option.</summary>
    [FieldSchema(Description = "Index into options[] of the recommended option", IsRequired = false)]
    public int? Recommended { get; init; }

    /// <summary>Gets whether a free answer may be typed in place of the options.</summary>
    [FieldSchema(Description = "Whether a free answer may be typed in place of the options (default true)", IsRequired = false)]
    public bool AllowOther { get; init; } = true;
}

/// <summary>Request parameters for a human input prompt.</summary>
public record HumanInputRequest
{
    /// <summary>Gets the prompt shown to the user.</summary>
    [FieldSchema(Description = "The prompt text shown to the user", Example = "Approve the generated CR?")]
    public string Prompt { get; init; } = "";

    /// <summary>Gets the input type. One of text|approval|choice.</summary>
    [FieldSchema(Description = "Input type: text (free text), approval (yes/no), choice (one of choices[]), multi (several of choices[]), or form (the questions[] asked together, one tab each)", IsRequired = false, Example = "approval")]
    public string InputType { get; init; } = "text";

    /// <summary>Gets the allowed choices when InputType=choice.</summary>
    [FieldSchema(Description = "Allowed choices when input_type=choice", IsRequired = false)]
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>Gets the default value if the user provides no answer.</summary>
    [FieldSchema(Description = "Default value returned if the user gives no answer", IsRequired = false, Example = "approved")]
    public string? DefaultValue { get; init; }

    /// <summary>
    /// Virtual path of a file the user may edit before answering. Capable
    /// providers (e.g. the Terminal.Gui modal) open an inline editor when the
    /// user selects a choice whose value contains the substring <c>edit</c>
    /// (case-insensitive, typically <c>edit_then_approve</c>). Providers that
    /// cannot edit (auto-approve, plain console) ignore this field.
    /// </summary>
    [FieldSchema(Description = "Optional virtual path the user may edit before approving. Capable providers open an inline editor when a choice whose value contains 'edit' is selected. Path semantics are owned by the caller; the provider routes I/O through IFileSystemService.", IsRequired = false, Example = "/output/report.md")]
    public string? EditFilePath { get; init; }

    /// <summary>Gets the index of the recommended choice.</summary>
    [FieldSchema(Description = "Index into choices[] of the recommended option", IsRequired = false)]
    public int? Recommended { get; init; }

    /// <summary>Gets the questions of a form (input_type=form).</summary>
    [FieldSchema(Description = "The questions asked together when input_type=form; prompt then titles the form", IsRequired = false)]
    public IReadOnlyList<HumanInputFormQuestion> Questions { get; init; } = [];
}

/// <summary>What one question of a form was answered with.</summary>
public record HumanInputFormAnswerItem
{
    /// <summary>Gets the question's id.</summary>
    [ReturnSchema(Description = "The question's id", Example = "scope")]
    public string Id { get; init; } = "";

    /// <summary>Gets the labels picked.</summary>
    [ReturnSchema(Description = "Labels of the options picked, in the order of the options")]
    public IReadOnlyList<string> Values { get; init; } = [];

    /// <summary>Gets the free answer.</summary>
    [ReturnSchema(Description = "The free answer typed, when one was")]
    public string? Other { get; init; }

    /// <summary>Gets whether the question got an answer.</summary>
    [ReturnSchema(Description = "False when the question was left without an answer", Example = true)]
    public bool Answered { get; init; }
}

/// <summary>Response from a human input prompt.</summary>
public record HumanInputResponse
{
    /// <summary>Gets the raw response string from the user.</summary>
    [ReturnSchema(Description = "Raw response string", Example = "approved")]
    public string Response { get; init; } = "";

    /// <summary>Gets the input type that produced the response.</summary>
    [ReturnSchema(Description = "Echoed input type", Example = "approval")]
    public string InputType { get; init; } = "";

    /// <summary>Gets whether the response signals approval (only meaningful for approval/choice types).</summary>
    [ReturnSchema(Description = "True when the response means approval (approval/choice types only)", Example = true)]
    public bool IsApproved { get; init; }

    /// <summary>Gets whether the default value was used (no user input).</summary>
    [ReturnSchema(Description = "True when the default value was used because the user gave no answer", Example = false)]
    public bool WasDefault { get; init; }

    /// <summary>Gets the chosen values for input_type=multi.</summary>
    [ReturnSchema(Description = "Chosen values when input_type=multi")]
    public IReadOnlyList<string> Values { get; init; } = [];

    /// <summary>Gets the answers of a form, one per question in the order of the questions.</summary>
    [ReturnSchema(Description = "Answers when input_type=form, one per question in the order of the questions; empty when cancelled")]
    public IReadOnlyList<HumanInputFormAnswerItem> Answers { get; init; } = [];

    /// <summary>Gets whether the form was left without its answers.</summary>
    [ReturnSchema(Description = "True when input_type=form and the user left the form without giving the answers", Example = false)]
    public bool Cancelled { get; init; }
}

/// <summary>
/// Built-in tool exposing <see cref="IHumanInputProvider"/> to agents.
/// Auto-injected by the orchestrator when <c>task.HumanInput == true</c>.
/// </summary>
[ToolContract("human_input", StaysWithCaller = true,
    Name = "human_input",
    Description = "Ask the human user for input (text, approval, a choice, several choices, or a form of questions asked together). The runtime suspends until the user responds.",
    Category = "Interaction")]
public partial class HumanInputTool : ToolBase<HumanInputRequest, HumanInputResponse>
{
    private static readonly HashSet<string> ApprovedTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "y", "yes", "approve", "approved", "ok", "true", "edit_then_approve",
    };

    private readonly IHumanInputProvider _provider;

    /// <summary>Initializes a new instance of <see cref="HumanInputTool"/>.</summary>
    /// <param name="provider">The human input provider used to obtain user responses.</param>
    /// <param name="logger">Optional logger.</param>
    public HumanInputTool(
        IHumanInputProvider provider,
        ILogger<HumanInputTool>? logger = null)
        : base(logger)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    /// <inheritdoc />
    protected override string? ValidateTypedRequest(HumanInputRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
            return "Prompt cannot be empty";

        var normalized = NormalizeType(request.InputType);
        if (normalized is null)
            return $"Unknown input_type '{request.InputType}'. Expected one of: text, approval, choice, multi, form.";

        if (normalized == HumanInputDefaults.FormInputType)
            return ValidateForm(request.Questions);

        var isChoice = normalized is HumanInputDefaults.ChoiceInputType or MultiInputType;
        if (isChoice && request.Choices.Count == 0)
            return $"input_type={normalized} requires a non-empty choices[] list";

        if (isChoice && request.Recommended is { } rec && (rec < 0 || rec >= request.Choices.Count))
            return $"recommended index {rec} is outside choices[] (0..{request.Choices.Count - 1})";

        return null;
    }

    private static string? ValidateForm(IReadOnlyList<HumanInputFormQuestion> questions)
    {
        if (questions.Count == 0)
            return "input_type=form requires a non-empty questions[] list";

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < questions.Count; i++)
        {
            if (ValidateFormQuestion(questions[i], i, ids) is { } problem)
                return problem;
        }

        return null;
    }

    private static string? ValidateFormQuestion(HumanInputFormQuestion q, int i, HashSet<string> ids)
    {
        if (string.IsNullOrWhiteSpace(q.Id))
            return $"questions[{i}] needs an id";
        if (!ids.Add(q.Id))
            return $"questions[{i}] repeats the id '{q.Id}'";
        if (string.IsNullOrWhiteSpace(q.Prompt))
            return $"questions[{i}] needs a prompt";
        if (q.Options.Any(o => string.IsNullOrWhiteSpace(o.Label)))
            return $"questions[{i}] has an option without a label";
        if (q.Options.Count == 0 && !q.AllowOther)
            return $"questions[{i}] has no options and takes no free answer";
        if (q.Multi && q.Options.Count == 0)
            return $"questions[{i}] is multi but has no options";
        if (q.Options.GroupBy(o => o.Label.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            return $"questions[{i}] repeats the option label '{twice.Key}' (labels are matched trimmed, ignoring case)";
        if (q.Recommended is { } rec && (rec < 0 || rec >= q.Options.Count))
            return $"questions[{i}].recommended index {rec} is outside its options";

        return null;
    }

    private static HumanInputQuestion ToQuestion(HumanInputFormQuestion q) => new()
    {
        Id = q.Id,
        Header = q.Header,
        Prompt = q.Prompt,
        Detail = q.Detail,
        Options = [.. q.Options.Select(o => new HumanInputOption(o.Label) { Description = o.Description })],
        Multi = q.Multi,
        Recommended = q.Recommended,
        AllowOther = q.AllowOther,
    };

    /// <inheritdoc />
    protected override Task<HumanInputResponse> ExecuteTypedAsync(
        HumanInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteTypedCoreAsync();

        async Task<HumanInputResponse> ExecuteTypedCoreAsync()
        {
            var inputType = NormalizeType(request.InputType) ?? HumanInputDefaults.TextInputType;
            var context = BuildContext(request, inputType);

            LogPromptingHuman(Logger, inputType, request.Prompt.Length);

            string raw;
            bool isApproved;
            switch (inputType)
            {
                case HumanInputDefaults.ConfirmationInputType:
                {
                    var confirmed = await _provider.GetConfirmationAsync(context, cancellationToken).ConfigureAwait(false);
                    raw = confirmed ? "approved" : "rejected";
                    isApproved = confirmed;
                    break;
                }
                case HumanInputDefaults.FormInputType:
                {
                    var form = await _provider.GetFormAsync(context, cancellationToken).ConfigureAwait(false);
                    var formResponse = FormResponse(inputType, form);
                    LogReceivedHumanResponse(Logger, inputType, formResponse.Response.Length, false);
                    return formResponse;
                }
                case MultiInputType:
                {
                    var values = await _provider.GetMultiChoiceAsync(context, cancellationToken).ConfigureAwait(false);
                    raw = string.Join(", ", values);
                    LogReceivedHumanResponse(Logger, inputType, raw.Length, false);
                    return new HumanInputResponse { Response = raw, InputType = inputType, Values = values };
                }
                case HumanInputDefaults.ChoiceInputType:
                {
                    raw = await _provider.GetChoiceAsync(context, cancellationToken).ConfigureAwait(false);
                    isApproved = IsApprovalToken(raw);
                    break;
                }
                default:
                {
                    raw = await _provider.GetInputAsync(context, cancellationToken).ConfigureAwait(false);
                    isApproved = IsApprovalToken(raw);
                    break;
                }
            }

            var wasDefault = string.Equals(raw, request.DefaultValue, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(request.DefaultValue);

            LogReceivedHumanResponse(Logger, inputType, raw.Length, isApproved);

            return new HumanInputResponse
            {
                Response = raw,
                InputType = inputType,
                IsApproved = isApproved,
                WasDefault = wasDefault,
            };
        }
    }

    private const string MultiInputType = HumanInputDefaults.MultiInputType;

    private static HumanInputContext BuildContext(HumanInputRequest request, string inputType)
    {
        var metadata = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(request.EditFilePath))
        {
            metadata[HumanInputDefaults.EditFilePathMetadataKey] = request.EditFilePath.Trim();
        }

        return new HumanInputContext
        {
            Prompt = request.Prompt,
            InputType = inputType,
            DefaultValue = request.DefaultValue,
            Options = inputType is HumanInputDefaults.ChoiceInputType or MultiInputType
                ? request.Choices
                : Array.Empty<string>(),
            Recommended = request.Recommended,
            Multi = inputType == MultiInputType,
            Questions = inputType == HumanInputDefaults.FormInputType
                ? [.. request.Questions.Select(ToQuestion)]
                : [],
            Metadata = metadata,
        };
    }

    private static HumanInputResponse FormResponse(string inputType, HumanInputFormResult form)
    {
        var answers = form.Answers.Select(a => new HumanInputFormAnswerItem
        {
            Id = a.Id,
            Values = a.Values,
            Other = a.Other,
            Answered = a.Answered,
        }).ToList();
        var raw = string.Join("; ", answers.Where(a => a.Answered).Select(a => $"{a.Id}: {string.Join(", ", a.Other is null ? a.Values : [.. a.Values, a.Other])}"));
        return new HumanInputResponse
        {
            Response = raw,
            InputType = inputType,
            Answers = answers,
            Cancelled = form.Cancelled,
            WasDefault = form.WasDefault,
        };
    }

    private static string? NormalizeType(string raw)
    {
#pragma warning disable CA1308 // lowercase is the required wire/storage form, not a comparison normalization
        var t = (raw ?? "").Trim().ToLowerInvariant();
#pragma warning restore CA1308
        return t switch
        {
            "" or "text" => HumanInputDefaults.TextInputType,
            "approval" or "confirmation" or "confirm" or "approve" => HumanInputDefaults.ConfirmationInputType,
            "choice" or "choose" or "select" => HumanInputDefaults.ChoiceInputType,
            "multi" => MultiInputType,
            "form" => HumanInputDefaults.FormInputType,
            _ => null,
        };
    }

    private static bool IsApprovalToken(string? response)
        => !string.IsNullOrWhiteSpace(response) && ApprovedTokens.Contains(response.Trim());

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "Prompting human (input_type={InputType}, prompt_len={PromptLen})")]
    private static partial void LogPromptingHuman(ILogger logger, string inputType, int promptLen);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "Received human response (input_type={InputType}, response_len={ResponseLen}, is_approved={IsApproved})")]
    private static partial void LogReceivedHumanResponse(ILogger logger, string inputType, int responseLen, bool isApproved);
}
