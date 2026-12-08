using System.Text;
using System.Text.Json;

using Orkeon.Constants.Protocol;
using Orkeon.Forge;
using Orkeon.Forge.UseCases;

namespace Orkeon.Scripting.Cli.Commands.Forge;

/// <summary>
/// The interactive terminal's rendering of the event stream (SPEC-ORKEON-FORGE §5, §8 of
/// the UX study): a <see cref="TextWriter"/> the engine's <see cref="ForgeEventWriter"/>
/// writes its JSONL into, re-projected as human lines. One emission path for both modes —
/// a capability absent from the stream cannot exist on the terminal either, which is the
/// same guarantee a client of the stream gets.
/// </summary>
internal sealed class ForgeTerminalRenderer : TextWriter
{
    private readonly TextWriter _console;

    /// <summary>Renders onto <paramref name="console"/> (stdout).</summary>
    public ForgeTerminalRenderer(TextWriter console) =>
        _console = console ?? throw new ArgumentNullException(nameof(console));

    /// <inheritdoc />
    public override Encoding Encoding => _console.Encoding;

    /// <inheritdoc />
    public override void Write(char value)
    {
        // The event writer only ever calls WriteLine(string); anything else is a bug in
        // the emitter, surfaced verbatim rather than silently swallowed.
        _console.Write(value);
    }

    /// <inheritdoc />
    public override void WriteLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        try
        {
            using var document = JsonDocument.Parse(value);
            Render(document.RootElement);
        }
        catch (JsonException)
        {
            _console.WriteLine(value);
        }
    }

    /// <inheritdoc />
    public override void Flush() => _console.Flush();

    private void Render(JsonElement e)
    {
        switch (e.GetProperty("kind").GetString())
        {
            case ForgeEventKinds.SessionStarted:
                _console.WriteLine($"● {Text(e, "slug")}  ({Text(e, "dir")})");
                break;

            case ForgeEventKinds.StageEntered:
                _console.WriteLine($"— {Text(e, "stage")} · cycle {e.GetProperty("iteration").GetInt32()} —");
                break;

            case ForgeEventKinds.AssistantMessage:
                _console.WriteLine();
                _console.WriteLine(Text(e, "text"));
                break;

            case ForgeEventKinds.BriefReady:
                RenderBriefReady(e);
                break;

            case ForgeEventKinds.FoldersProposed:
                RenderFoldersProposed(e);
                break;

            case ForgeEventKinds.BlueprintReady:
                _console.WriteLine("✔ Team plan proposed.");
                break;

            case ForgeEventKinds.FileWritten:
                _console.WriteLine($"  wrote {Text(e, "path")}");
                break;

            case ForgeEventKinds.ValidationResult:
                RenderValidationResult(e);
                break;

            case ForgeEventKinds.RepairStarted:
                _console.WriteLine($"↻ repair attempt {e.GetProperty("attempt").GetInt32()}");
                break;

            case ForgeEventKinds.Promoted:
                RenderPromoted(e);
                break;

            case ForgeEventKinds.ScheduleState:
                RenderScheduleState(e);
                break;

            case ForgeEventKinds.SessionRenamed:
                RenderSessionRenamed(e);
                break;

            case ForgeEventKinds.TeamRenamed:
                _console.WriteLine($"✔ renamed “{Text(e, "name")}”: {Text(e, "from")} → {Text(e, "path")}");
                break;

            case ForgeEventKinds.Warning:
                _console.WriteLine($"⚠ [{Text(e, "code")}] {Text(e, "message")}");
                break;

            case ForgeEventKinds.Error:
                _console.WriteLine($"✖ [{Text(e, "code")}] {Text(e, "message")}");
                if (Text(e, "command") is { Length: > 0 } command)
                    _console.WriteLine($"  by hand: {command}");
                break;

            case ForgeEventKinds.SystemOneAnswered:
                RenderSystemOneAnswered(e);
                break;

            case ForgeEventKinds.RunFinished:
                _console.WriteLine(e.GetRawText());
                RenderSimulatedActions(e);
                break;

            case ForgeEventKinds.SessionFinished:
                _console.WriteLine($"■ {Text(e, "status")} (exit {e.GetProperty("exitCode").GetInt32()})");
                break;

            default:
                // Unknown kinds stay visible in raw form: the terminal must never hide
                // what the stream said.
                _console.WriteLine(e.GetRawText());
                break;
        }

        _console.Flush();
    }

    /// <summary>
    /// System One's advice (#435), one line: the stage, the use, the trial pass it read when it names one, and each
    /// answer as its choice, its score or its probability — advice for the user, which changes nothing in the cycle.
    /// </summary>
    private void RenderSystemOneAnswered(JsonElement e)
    {
        var answers = new List<string>();
        if (e.TryGetProperty("answers", out var all) && all.ValueKind == JsonValueKind.Object)
        {
            foreach (var answer in all.EnumerateObject().Where(static a => a.Value.ValueKind == JsonValueKind.Object))
                answers.Add($"{answer.Name}: {AnswerText(answer.Value)}");
        }

        var pass = Text(e, "circuit") is { Length: > 0 } circuit ? $", {circuit} pass" : "";
        _console.WriteLine($"◇ System One advises ({Text(e, "stage")}, {Text(e, "use")}{pass}): {string.Join("; ", answers)}");
    }

    private static string AnswerText(JsonElement answer)
    {
        var confidence = answer.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number
            ? c.GetDouble().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
            : "?";
        if (answer.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Number)
            return $"score {score.GetDouble().ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} (confidence {confidence})";
        if (answer.TryGetProperty("probability", out var p) && p.ValueKind == JsonValueKind.Number)
            return $"{Text(answer, "chosen")} (p {p.GetDouble().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)})";
        return $"{Text(answer, "chosen")} (confidence {confidence})";
    }

    /// <summary>One line per mail action the trial simulated; nothing when it simulated none.</summary>
    private void RenderSimulatedActions(JsonElement e)
    {
        if (!e.TryGetProperty("mailActions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            return;

        foreach (var action in actions.EnumerateArray())
        {
            var recipients = action.TryGetProperty("recipients", out var list) && list.ValueKind == JsonValueKind.Array
                ? string.Join(", ", list.EnumerateArray().Select(r => r.GetString()))
                : "";
            var target = recipients.Length > 0 ? recipients : Text(action, "target");
            var body = string.Join(' ', Text(action, "body").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (body.Length > MaxBodyChars)
                body = body[..MaxBodyChars] + "…";
            var tail = body.Length > 0 ? $" — {body}" : "";
            _console.WriteLine($"  ✉ simulated {Text(action, "kind")} to {target} — \"{Text(action, "subject")}\"{tail}");
        }
    }

    /// <summary>The brief is captured; the folders the session keeps inside the team, when it holds any.</summary>
    private void RenderBriefReady(JsonElement e)
    {
        _console.WriteLine("✔ Brief captured — acceptance criteria locked in.");
        if (!e.TryGetProperty("heldFolders", out var held) || held.ValueKind != JsonValueKind.Array || held.GetArrayLength() == 0)
            return;

        _console.WriteLine("Folders kept inside the team — drop files or sub-folders there before the trial:");
        foreach (var folder in held.EnumerateArray())
            _console.WriteLine($"  {Text(folder, "path")} ({Text(folder, "role")}) → {Text(folder, "dir")}");
    }

    /// <summary>The folders proposed for the team, each with its role and what it holds.</summary>
    private void RenderFoldersProposed(JsonElement e)
    {
        _console.WriteLine("Folders of the team:");
        foreach (var folder in e.GetProperty("folders").EnumerateArray())
        {
            var purpose = Text(folder, "purpose");
            var examples = folder.TryGetProperty("examples", out var flag) && flag.ValueKind == JsonValueKind.True;
            _console.WriteLine(
                $"  {Text(folder, "path")} ({Text(folder, "role")}{(examples ? ", contents change — its files are examples" : "")})"
                + (purpose.Length > 0 ? $" — {purpose}" : ""));
        }
    }

    /// <summary>The validation's verdict, and each error when it failed.</summary>
    private void RenderValidationResult(JsonElement e)
    {
        if (e.GetProperty("ok").GetBoolean())
        {
            _console.WriteLine("✔ VALIDATION OK");
            return;
        }

        _console.WriteLine("✖ VALIDATION FAILED");
        foreach (var error in e.GetProperty("errors").EnumerateArray())
            _console.WriteLine($"    - {error.GetString()}");
    }

    /// <summary>Where the team was promoted, how to launch it, and how to install its schedule when it has one.</summary>
    private void RenderPromoted(JsonElement e)
    {
        _console.WriteLine($"✔ PROMOTED → {Text(e, "path")}");
        _console.WriteLine($"  launch: {Text(e, "launcher")}");
        if (e.TryGetProperty("install", out var install) && install.ValueKind == JsonValueKind.String)
        {
            _console.WriteLine($"  schedule: install it with `orkeon forge schedule \"{Text(e, "path")}\"`");
            _console.WriteLine($"  or by hand: {install.GetString()}");
        }
    }

    /// <summary>The session renamed after its team, and whether a suffix told it apart from another.</summary>
    private void RenderSessionRenamed(JsonElement e)
    {
        var suffixed = e.TryGetProperty("suffixed", out var flag) && flag.ValueKind == JsonValueKind.True;
        _console.WriteLine(
            $"  session renamed after the team: {Text(e, "from")} → {Text(e, "to")}"
            + (suffixed ? " (another session already had that name)" : ""));
    }

    /// <summary>A folder's schedule, in one line: what runs it, what to do about it, or that nothing does.</summary>
    private void RenderScheduleState(JsonElement e)
    {
        var names = e.TryGetProperty("names", out var list) && list.ValueKind == JsonValueKind.Array
            ? string.Join(", ", list.EnumerateArray().Select(name => name.GetString()))
            : "";
        var removed = e.TryGetProperty("removed", out var flag) && flag.ValueKind == JsonValueKind.True;

        switch (Text(e, "state"))
        {
            case "installed":
                _console.WriteLine($"✔ scheduled ({Text(e, "expression")}): {names}");
                break;

            case "stale":
                _console.WriteLine(
                    $"⚠ schedule to reinstall ({Text(e, "reason")}): {names} — run `orkeon forge schedule \"{Text(e, "path")}\"`");
                break;

            default:
                _console.WriteLine(removed
                    ? $"✔ schedule removed: {names}"
                    : $"○ no schedule installed for this folder ({Text(e, "reason")})");
                break;
        }
    }

    private const int MaxBodyChars = 300;

    private static string Text(JsonElement e, string property) =>
        e.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
