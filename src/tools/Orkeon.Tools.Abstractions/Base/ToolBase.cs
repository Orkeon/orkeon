using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using Orkeon.Domain.Attributes;
using Orkeon.Domain.Common;
using Orkeon.Domain.Tools;
using Orkeon.Domain.Tools.Security;
using Orkeon.Tools.Abstractions.Security;
using Microsoft.Extensions.Logging;
// Resolve ambiguity with explicit aliases
using ProtocolToolCallRequest = Orkeon.Domain.Tools.Protocol.ToolCallRequest;
using ProtocolToolCallResponse = Orkeon.Domain.Tools.Protocol.ToolCallResponse;
using ProtocolToolSchema = Orkeon.Domain.Tools.Protocol.ToolSchema;
using Orkeon.Domain.Constants.Http;
using Orkeon.Domain.Constants.Serialization;
using Orkeon.Domain.FileSystem;

namespace Orkeon.Tools.Abstractions.Base;

/// <summary>
/// Unified base class for tool implementations.
/// Provides common functionality for validation, execution, and error handling.
/// Reads [ToolContract] attribute for default Name, Description, Category.
/// </summary>
public abstract partial class ToolBase : IBaseTool
{
    private static readonly ConcurrentDictionary<Type, ToolContractAttribute?> s_contractCache = new();

    /// <summary>Logger instance for tool operations.</summary>
    protected ILogger Logger { get; }

    /// <summary>JSON serializer options used for parameter and result serialization.</summary>
    protected JsonSerializerOptions JsonOptions { get; }
    // ToolParameterValidator and ToolProtocolAdapter methods are now static — no instances needed.

    private readonly ToolContractAttribute? _contract;

    /// <summary>
    /// Gets the tool name. Defaults to [ToolContract].UniqueName (snake_case machine identifier)
    /// then falls back to [ToolContract].Name. This value is exposed as <c>function.name</c> to
    /// OpenAI-compatible providers, which enforce <c>^[a-zA-Z0-9_-]+$</c>; using UniqueName first
    /// keeps the human-readable <c>Name</c> available for UI/description purposes without leaking
    /// invalid characters (spaces, accents, punctuation) into the LLM payload.
    /// Override to customize.
    /// </summary>
    public virtual string Name => _contract?.UniqueName ?? _contract?.Name ?? GetType().Name;

    /// <summary>
    /// Gets the tool description. Defaults to [ToolContract].Description.
    /// Override to customize.
    /// </summary>
    public virtual string Description => _contract?.Description ?? "";

    /// <summary>
    /// Gets the tool parameters schema.
    /// </summary>
    public virtual ITypedToolParameters? Parameters => null;

    /// <summary>
    /// Gets whether the tool requires human approval.
    /// </summary>
    public virtual bool RequiresHumanApproval => false;

    /// <summary>
    /// Declared access classification consumed by permission gates. Defaults to
    /// <see cref="ToolAccess.Unspecified"/> (the gate then applies its own fail-closed
    /// classification). Override with <see cref="ToolAccess.Read"/> /
    /// <see cref="ToolAccess.Edit"/> / <see cref="ToolAccess.Execute"/> to self-declare.
    /// </summary>
    public virtual ToolAccess Access => ToolAccess.Unspecified;

    /// <summary>Whether the tool reads or writes virtual paths of the file system (#348); <see langword="false"/> unless a tool says so.</summary>
    public virtual bool UsesFileSystem => false;

    /// <summary>
    /// Access classification of one call, decided from its arguments; defaults to <see cref="Access"/>.
    /// Override it in a tool whose class depends on the operation asked, returning the most
    /// restrictive class for arguments it does not recognise (fail-closed).
    /// </summary>
    /// <param name="arguments">Arguments the model supplied for the call.</param>
    /// <returns>The access class of this call.</returns>
    public virtual ToolAccess AccessFor(IReadOnlyDictionary<string, object?> arguments) => Access;

    /// <summary>
    /// Reads the string argument <paramref name="name"/> whether it arrived as a <see cref="string"/> or as a
    /// JSON string element; <see langword="null"/> when it is absent, null or of another kind. The key is
    /// read as <see cref="ArgumentValue"/> reads it, the value the tool binds.
    /// </summary>
    /// <param name="arguments">Arguments the model supplied for the call.</param>
    /// <param name="name">The argument's name.</param>
    /// <param name="present">Whether the argument is bound to a value that is not null, of whatever kind.</param>
    /// <returns>The argument's string value, or <see langword="null"/>.</returns>
    protected static string? StringArgument(IReadOnlyDictionary<string, object?> arguments, string name, out bool present)
    {
        return ArgumentValue(arguments, name, out present) switch
        {
            string text => text,
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
    }

    /// <summary>
    /// Reads the argument <paramref name="name"/> as the tool's parameters bind it (#506), in the binder's two
    /// passes: a null value is dropped and the last of the keys equal without regard to case wins, each keeping
    /// the place of its first spelling; then a camel- or Pascal-case key is renamed to snake case
    /// (<c>filePath</c>, <c>FilePath</c> to <c>file_path</c>) and, compared without regard to case, the last
    /// key wins again. An <see cref="AccessFor"/> that reads its arguments through it judges the value that runs.
    /// </summary>
    /// <param name="arguments">Arguments the model supplied for the call.</param>
    /// <param name="name">The argument's name, in snake case.</param>
    /// <param name="present">Whether the argument is bound to a value that is not null.</param>
    /// <returns>The value bound to the argument, or <see langword="null"/>.</returns>
    protected static object? ArgumentValue(IReadOnlyDictionary<string, object?> arguments, string name, out bool present)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(name);
        var merged = new Dictionary<string, object>(arguments.Count, StringComparer.OrdinalIgnoreCase);
        var spellings = new List<string>(arguments.Count);
        foreach (var (key, value) in arguments)
        {
            if (value is null or System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Null })
                continue;
            if (!merged.ContainsKey(key))
                spellings.Add(key);
            merged[key] = value;
        }

        object? bound = null;
        foreach (var key in spellings)
        {
            if (string.Equals(SnakeCaseKey(key), name, StringComparison.OrdinalIgnoreCase))
                bound = merged[key];
        }
        present = bound is not null;
        return bound;
    }

    // The binder's key renaming (JsonComponentSerializer.NormalizeKeyToSnakeCase): only a camel-case key, or a
    // Pascal-case one without an underscore, is renamed; any other is kept as written.
    private static string SnakeCaseKey(string key)
    {
        if (key.Length <= 1)
            return key;
        var camel = char.IsLower(key[0]) && key.Any(char.IsUpper);
        var pascal = char.IsUpper(key[0]) && key.Any(char.IsLower) && !key.Contains('_', StringComparison.Ordinal);
        return camel || pascal ? System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(key) : key;
    }

    /// <summary>
    /// Gets the tool category. Defaults to [ToolContract].Category or "General".
    /// Override to customize.
    /// </summary>
    public virtual string Category => _contract?.Category ?? "General";

    /// <summary>
    /// Gets the tool's rate limit (calls per minute).
    /// </summary>
    public virtual int? RateLimitPerMinute => null;

    /// <summary>
    /// Gets the JSON schema defining the tool's parameters and return type.
    /// Override to provide a custom schema. ToolBase&lt;TReq,TRes&gt; auto-generates from attributes.
    /// </summary>
    public virtual ProtocolToolSchema Schema => new(Name, Description, []);

    /// <summary>
    /// Initializes a new instance of <see cref="ToolBase"/> with an optional logger.
    /// </summary>
    /// <param name="logger">Optional logger. Defaults to <see cref="Microsoft.Extensions.Logging.Abstractions.NullLogger"/>.</param>
    protected ToolBase(ILogger? logger = null)
    {
        Logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false,
            MaxDepth = SerializationDefaults.JsonMaxDepth,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        _contract = s_contractCache.GetOrAdd(GetType(),
            t => t.GetCustomAttributes(typeof(ToolContractAttribute), false)
                  .OfType<ToolContractAttribute>()
                  .FirstOrDefault());
    }

    /// <summary>
    /// Executes the tool with the given request using the new JSON protocol.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Service-boundary fault barrier: any tool execution failure is converted to a failed ProtocolToolCallResponse so one tool call cannot crash the agent loop; cancellation is preserved by the separate OperationCanceledException catch.")]
    public Task<ProtocolToolCallResponse> CallAsync(ProtocolToolCallRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CallCoreAsync();

        async Task<ProtocolToolCallResponse> CallCoreAsync()
        {
            try
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    var serializedRequest = JsonSerializer.Serialize(request, JsonOptions);
                    LogToolCalling(Logger, Name, serializedRequest);
                }

                // Validate parameters against schema
                var validationResult = ValidateParameters(request.Parameters);
                if (!validationResult.IsValid)
                {
                    return new ProtocolToolCallResponse(
                        Success: false,
                        Result: null,
                        Error: validationResult.Error ?? "Invalid parameters",
                        Metadata: new Dictionary<string, object?> { ["validation_error"] = true }
                    );
                }

                // Execute the tool with the new protocol. The file system enforces the run's
                // file-system scope for as long as the call runs (#349), and only then.
                ProtocolToolCallResponse result;
                using (Orkeon.Domain.Execution.AgentRunScope.EnterToolCall())
                    result = await ExecuteCoreAsync(ReadMapParameters(request), cancellationToken).ConfigureAwait(false);

                LogToolCallCompleted(Logger, Name, result.Success);

                return result;
            }
            catch (OperationCanceledException)
            {
                LogToolCallCancelled(Logger, Name);
                return new ProtocolToolCallResponse(
                    Success: false,
                    Result: null,
                    Error: "Operation cancelled",
                    Metadata: new Dictionary<string, object?> { ["cancelled"] = true }
                );
            }
            catch (Exception ex) when (ex is IExpectedToolError)
            {
                // Its message says what to fix; the stack trace would only bury it in the log.
                LogToolCallRefused(Logger, Name, ex.GetType().Name, ex.Message);
                return new ProtocolToolCallResponse(
                    Success: false,
                    Result: null,
                    Error: $"Tool execution failed: {ex.Message}",
                    Metadata: new Dictionary<string, object?> { ["exception_type"] = ex.GetType().Name }
                );
            }
            catch (Exception ex)
            {
                LogToolCallError(Logger, ex, Name);
                return new ProtocolToolCallResponse(
                    Success: false,
                    Result: null,
                    Error: $"Tool execution failed: {ex.Message}",
                    Metadata: new Dictionary<string, object?> { ["exception_type"] = ex.GetType().Name }
                );
            }
        }
    }

    /// <summary>
    /// Executes the tool with a single string input, converted to a protocol request for <see cref="CallAsync"/>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Service-boundary fault barrier: any failure in the string input adaptation or tool execution is converted to an error ToolResult so one tool call cannot crash the agent loop.")]
    public async Task<ToolResult> ExecuteAsync(string input, CancellationToken cancellationToken = default)
    {
        try
        {
            LogToolExecutingWithStringInput(Logger, Name, input);

            var request = ToolProtocolAdapter.ConvertToRequest(Name, input);
            var response = await CallAsync(request, cancellationToken).ConfigureAwait(false);

            return ToolProtocolAdapter.ConvertToToolResult(response);
        }
        catch (Exception ex)
        {
            LogToolStringInputExecutionError(Logger, ex, Name);
            return ToolResult.CreateError($"Tool execution failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Core execution logic to be implemented by derived classes using the new protocol.
    /// </summary>
    protected abstract Task<ProtocolToolCallResponse> ExecuteCoreAsync(ProtocolToolCallRequest request, CancellationToken cancellationToken);

    private ProtocolToolCallRequest ReadMapParameters(ProtocolToolCallRequest request)
    {
        var schema = Schema.Parameters;
        if (schema is null || !schema.Values.Any(p => p.IsMap))
        {
            return request;
        }

        var parameters = new Dictionary<string, object?>(request.Parameters);
        foreach (var (name, parameter) in schema)
        {
            if (parameter.IsMap && parameters.TryGetValue(name, out var value))
            {
                parameters[name] = parameter.ReadAsMap(value);
            }
        }

        return request with { Parameters = parameters };
    }

    /// <summary>
    /// Validates parameters against the tool's schema.
    /// </summary>
    protected virtual ValidationResult ValidateParameters(Dictionary<string, object?> parameters)
    {
        return ToolParameterValidator.ValidateParameters(parameters, Schema);
    }

    /// <summary>
    /// Checks if a value matches the expected type.
    /// </summary>
    protected static bool IsValidType(object value, string expectedType)
    {
        ArgumentNullException.ThrowIfNull(expectedType);
        return ToolParameterValidator.IsValidType(value, expectedType);
    }

    /// <summary>
    /// Validates the input against the tool's parameter schema.
    /// </summary>
    public virtual bool ValidateInput(string input)
    {
        var result = ValidateInputInternal(input);
        return result.IsValid;
    }

    /// <summary>
    /// Internal validation method that returns detailed validation result.
    /// </summary>
    protected virtual ValidationResult ValidateInputInternal(string input)
    {
        if (Parameters == null)
            return ValidationResult.Success();

        return ToolParameterValidator.ValidateInput(input);
    }

    /// <summary>
    /// Parses JSON input to a strongly typed object.
    /// </summary>
    protected T? ParseJsonInput<T>(string input) where T : class
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(input, JsonOptions);
        }
        catch (JsonException ex)
        {
            LogJsonInputParseFailed(Logger, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Creates a JSON response from an object.
    /// </summary>
    protected string CreateJsonResponse<T>(T response) where T : class
    {
        return JsonSerializer.Serialize(response, JsonOptions);
    }

    /// <summary>
    /// Extracts a meaningful error message from a serialized typed response.
    /// Recognises both <c>error</c> (singular string) and <c>errors</c> (plural
    /// list — e.g. <c>FileWriteResponse.Errors</c> citation violations). When
    /// neither exists, returns <see langword="null"/>; the caller is
    /// responsible for providing a fallback. Without this fallback path, a
    /// tool returning <c>Success=false</c> with a populated <c>errors</c>
    /// list would surface as an empty "tools.&lt;name&gt; failed:" to the
    /// script runner.
    /// </summary>
    protected static string? ExtractErrorMessage(Dictionary<string, object?> responseDict)
    {
        ArgumentNullException.ThrowIfNull(responseDict);
        if (responseDict.TryGetValue("error", out var singularObj) && singularObj is string singular && !string.IsNullOrWhiteSpace(singular))
            return singular;

        if (responseDict.TryGetValue("errors", out var pluralObj) && pluralObj is not null)
        {
            var joined = JoinErrorList(pluralObj);
            if (!string.IsNullOrWhiteSpace(joined))
                return joined;
        }

        return null;
    }

    private static string? JoinErrorList(object value)
    {
        if (value is string s) return s;
        if (value is System.Collections.IEnumerable enumerable)
        {
            var parts = new List<string>();
            foreach (var item in enumerable)
            {
                if (item is null) continue;
                var str = item.ToString();
                if (!string.IsNullOrWhiteSpace(str)) parts.Add(str!);
            }
            return parts.Count > 0 ? string.Join("; ", parts) : null;
        }
        return value.ToString();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Calling tool {ToolName} with request: {Request}")]
    private static partial void LogToolCalling(ILogger logger, string toolName, string request);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Tool {ToolName} call completed. Success: {Success}")]
    private static partial void LogToolCallCompleted(ILogger logger, string toolName, bool success);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tool {ToolName} call was cancelled")]
    private static partial void LogToolCallCancelled(ILogger logger, string toolName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error calling tool {ToolName}")]
    private static partial void LogToolCallError(ILogger logger, Exception ex, string toolName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error calling tool {ToolName}: {ExceptionType}: {Reason}")]
    private static partial void LogToolCallRefused(ILogger logger, string toolName, string exceptionType, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Executing tool {ToolName} with string input: {Input}")]
    private static partial void LogToolExecutingWithStringInput(ILogger logger, string toolName, string input);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error executing tool {ToolName} with string input")]
    private static partial void LogToolStringInputExecutionError(ILogger logger, Exception ex, string toolName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to parse JSON input: {Error}")]
    private static partial void LogJsonInputParseFailed(ILogger logger, string error);
}
/// <summary>
/// IDisposable pattern for ToolBase.
/// </summary>
public abstract partial class ToolBase : IDisposable
{
    private bool _disposed;

    /// <summary>Releases all resources used by this tool instance.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases managed and unmanaged resources.
    /// </summary>
    /// <param name="disposing"><c>true</c> to release managed resources; <c>false</c> when called from finalizer.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                // Dispose managed resources
            }
            _disposed = true;
        }
    }
}
