using System.Text.Json;
using System.Text.Json.Nodes;
using Orkeon.Infrastructure.Runs;

namespace Orkeon.Host;

/// <summary>
/// The input a run of the host API was started with, recorded in its <c>run.started</c> (#546): the daemon resumes the run
/// with it. The checkpoint session does not keep it, only a fingerprint of each task as the input filled it, so a resume
/// with another input would run the tasks again.
/// </summary>
/// <param name="Prompt">The prompt.</param>
/// <param name="Variables">The variables, or null.</param>
internal sealed record HostedRunInput(string Prompt, IReadOnlyDictionary<string, string>? Variables)
{
    /// <summary>The payload form: <c>{"prompt": "...", "variables": {...}}</c>.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["prompt"] = Prompt };
        if (Variables is { Count: > 0 })
        {
            var variables = new JsonObject();
            foreach (var (name, value) in Variables.OrderBy(v => v.Key, StringComparer.Ordinal))
                variables[name] = value;
            json["variables"] = variables;
        }

        return json;
    }

    /// <summary>
    /// Whether the history keeps this input as it is: the history masks what looks like a secret, and an input it masked
    /// cannot be read back to resume the run (the resumed tasks would read the mask).
    /// </summary>
    public bool SurvivesRedaction()
    {
        var json = ToJson();
        return JsonNode.DeepEquals(json, RedactingRunEventSink.Redact(json));
    }

    /// <summary>The input a <c>run.started</c> payload recorded, or null when it recorded none, or not in full.</summary>
    /// <param name="payload">The payload of the run's first <c>run.started</c>.</param>
    public static HostedRunInput? FromPayload(JsonObject? payload)
    {
        if (payload?["inputKept"] is not JsonValue kept || kept.GetValueKind() != JsonValueKind.True)
            return null;
        if (payload["input"] is not JsonObject input || input["prompt"] is not JsonValue prompt || prompt.GetValueKind() != JsonValueKind.String)
            return null;

        Dictionary<string, string>? variables = null;
        if (input["variables"] is JsonObject recorded)
        {
            variables = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in recorded)
            {
                if (value is not JsonValue text || text.GetValueKind() != JsonValueKind.String)
                    return null;
                variables[name] = text.GetValue<string>();
            }
        }

        return new HostedRunInput(prompt.GetValue<string>(), variables);
    }
}
