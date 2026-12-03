using Orkeon.Constants.Configuration;
using Orkeon.Constants.FileSystem;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orkeon.Application.Crew.Execution;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools;
using Orkeon.Hosting;

using Orkeon.Forge;
using Orkeon.Forge.UseCases;

namespace Orkeon.Scripting.Cli.Commands.Forge;

/// <summary>Parsed surface of <c>orkeon forge</c> (SPEC-ORKEON-FORGE §5.1).</summary>
internal sealed record ForgeCommandOptions
{
    /// <summary>The one stream format of <c>--events</c>, and the only word it takes as its value.</summary>
    private const string EventsFormat = "jsonl";

    /// <summary>The problem, typed on the command line; null opens with the interview.</summary>
    public string? Need { get; init; }

    /// <summary>
    /// <c>forge rephrase &lt;request&gt;</c>: the assistant's LLM rewrites the request
    /// typed on the command line as a clear brief — what comes in, what comes out, the rules
    /// stated — and nothing else happens: no session, no interview. <c>--events jsonl</c> answers
    /// with one <c>need.rephrased</c> line; the terminal prints the text.
    /// </summary>
    public bool Rephrase { get; init; }

    /// <summary><c>forge list</c>.</summary>
    public bool List { get; init; }

    /// <summary><c>forge resume &lt;slug&gt;</c>.</summary>
    public string? ResumeSlug { get; init; }

    /// <summary><c>forge promote &lt;slug&gt;</c>.</summary>
    public string? PromoteSlug { get; init; }

    /// <summary>
    /// <c>forge reopen &lt;team-folder&gt;</c>: the promoted folder to reopen the atelier on
    /// (FORGE-09). Offline: finds the session rule R links it to, or rebuilds one
    /// from its <c>crew/</c> when none is — the session gone, never here, or the folder a copy.
    /// </summary>
    public string? ReopenDirectory { get; init; }

    /// <summary>
    /// <c>forge schedule &lt;team-folder&gt;</c>: installs the schedule the folder
    /// declares with the operating system's own scheduler — or, with <see cref="Check"/>, says
    /// where it stands. Offline, no session: the folder is all it reads.
    /// </summary>
    public string? ScheduleDirectory { get; init; }

    /// <summary>
    /// <c>forge unschedule &lt;team-folder&gt;</c>: removes the registration the
    /// folder installed, its <c>schedule/</c> and the block of its <c>forge.json</c>.
    /// </summary>
    public string? UnscheduleDirectory { get; init; }

    /// <summary>
    /// <c>forge rename &lt;team-folder&gt; --name &lt;name&gt;</c>: renames the team — its
    /// folder by the one folder rule, the session rule R links to it, every title and generated
    /// file, the schedule the operating system runs — all of it or nothing. Offline, no session
    /// started: a team imported without one is renamed all the same.
    /// </summary>
    public string? RenameDirectory { get; init; }

    /// <summary><c>--check</c> (<c>forge schedule</c> only): report the state, change nothing.</summary>
    public bool Check { get; init; }

    /// <summary><c>--to</c>: destination directory of a promotion.</summary>
    public string? Destination { get; init; }

    /// <summary>
    /// <c>--name</c>: the team's name — the title the promotion gives
    /// <c>FORGE.md</c>, <c>forge.json</c> and the session; for <c>forge rename</c>, the team's new
    /// name, which names its folder too. Taken as written, a leading dash included: it
    /// is the user's words, not the next option. On one line: a line break in it would split the
    /// card's title in two.
    /// </summary>
    public string? TeamName { get; init; }

    /// <summary><c>--schedule daily@HH:mm|hourly</c>: generate the schedule artifacts.</summary>
    public ForgeSchedule? Schedule { get; init; }

    /// <summary>
    /// <c>--with-settings</c>: copy the resolved settings file into the promoted folder.
    /// Off by default — a settings file usually carries API keys, and the folder is made
    /// to be shared; without the copy the launch scripts reference the file in place.
    /// </summary>
    public bool WithSettings { get; init; }

    /// <summary><c>--format yaml|script</c>; null when not passed (yaml for a new session).</summary>
    public string? Format { get; init; }

    /// <summary>
    /// <c>--crew-decision none|optional|required</c> (#431): the decision mode of the crew the session designs;
    /// null when not passed (none for a new session).
    /// </summary>
    public string? CrewDecision { get; init; }

    /// <summary>
    /// <c>--no-decision</c> (#435): the forge asks System One nothing for its own work. Never stored: each process
    /// decides for itself, and the crew's trial keeps the engine host's circuit (<see cref="CrewDecision"/>).
    /// </summary>
    public bool NoDecision { get; init; }

    /// <summary><c>--events jsonl</c>: protocol on stdout, answers on stdin.</summary>
    public bool Events { get; init; }

    /// <summary><c>--auto</c>: arbitrate without a human (F4 wires the verdict side).</summary>
    public bool Auto { get; init; }

    /// <summary><c>--dry</c>: stop after Validate.</summary>
    public bool Dry { get; init; }

    /// <summary>
    /// <c>--edit</c> (resume only): amend the blueprint of a session paused before its
    /// trial. The client sends the amended blueprint over the channel; the engine
    /// validates it in full, re-renders deterministically, and the cycle continues —
    /// with <c>--dry</c>, it pauses again at the same boundary. Zero LLM tokens, same
    /// iteration: the current one's trial has not run yet.
    /// </summary>
    public bool Edit { get; init; }

    /// <summary>
    /// <c>--adopt</c> (resume only): take the team as generated, without running a trial.
    /// Offline and instantaneous — the crew is already rendered and validated at the dry
    /// pause, and promotion needs no trial artefact. It skips evidence, never checks.
    /// </summary>
    public bool Adopt { get; init; }

    /// <summary><c>--max-iterations</c>.</summary>
    public int? MaxIterations { get; init; }

    /// <summary><c>--max-tokens</c>.</summary>
    public long? MaxTokens { get; init; }

    /// <summary><c>--max-seconds</c>.</summary>
    public long? MaxSeconds { get; init; }

    /// <summary><c>--settings</c>, same semantics as <c>orkeon run</c>.</summary>
    public string? SettingsPath { get; init; }

    /// <summary><c>--pack</c>: directory overriding the embedded pack files.</summary>
    public string? PackDirectory { get; init; }

    /// <summary>
    /// <c>--read &lt;dir&gt;</c>: the folder the trial reads behind the first input the confirmed
    /// list binds to no directory (<c>/workspace</c> by default). The workspace keeps every other
    /// role — the sessions live under it, the settings resolve next to it — so a client can
    /// point a trial at the documents the team is meant to read without moving its sessions
    /// there. Null: the session's own folder for that input, where the user dropped
    /// files after confirming the folders; the workspace itself only for a session that never
    /// confirmed a list.
    /// </summary>
    public string? ReadDirectory { get; init; }

    /// <summary>
    /// <c>--reference &lt;id&gt;</c>: the use case of the catalogue a new session is
    /// composed from — its crew's structure is the composer's model, and the session records it.
    /// </summary>
    public string? Reference { get; init; }

    /// <summary>
    /// <c>--lang &lt;code&gt;</c> (#119): the language the assistant converses in — the
    /// client's interface language — until the user writes in or asks for another one. Null: English.
    /// One of <see cref="ForgeBrief.Languages"/>.
    /// </summary>
    public string? Language { get; init; }

    /// <summary>What made the parse fail, when it did.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// The options that take a value, each mapped to what the parse says when the value is
    /// missing — or, for the ones it also has to interpret, when it is not usable.
    /// </summary>
    private static readonly Dictionary<string, string> ValueOptionErrors = new(StringComparer.Ordinal)
    {
        ["--to"] = "--to needs a destination directory.",
        ["--name"] = "--name needs the team's name.",
        ["--schedule"] = "--schedule needs a value: daily@HH:mm or hourly.",
        ["--format"] = "--format needs a value: yaml or script.",
        ["--crew-decision"] = "--crew-decision needs a value: none, optional or required.",
        ["--max-iterations"] = "--max-iterations needs a positive integer.",
        ["--max-tokens"] = "--max-tokens needs a non-negative integer (0 = unlimited).",
        ["--max-seconds"] = "--max-seconds needs a non-negative integer (0 = unlimited).",
        ["--settings"] = "--settings needs a path.",
        ["--pack"] = "--pack needs a directory.",
        ["--read"] = "--read needs a directory.",
        ["--reference"] = "--reference needs a use case id (see `orkeon usecases list`).",
        ["--lang"] = "--lang needs a language: fr, en, es, de or zh.",
    };

    /// <summary>
    /// The options whose value is taken as written, a leading dash included: a team's name is the
    /// user's words, and « -Veille- » is one. Every other value starting with a
    /// dash is read as the next option, so a missing value is said rather than swallowed.
    /// </summary>
    private static readonly HashSet<string> VerbatimValueOptions = new(StringComparer.Ordinal) { "--name" };

    /// <summary>Parses the <c>forge</c> arguments; unknown options fail loudly, never silently.</summary>
    public static ForgeCommandOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var needWords = new List<string>();
        var options = new ForgeCommandOptions();

        for (var i = 0; i < args.Length; i++)
        {
            // `--` ends the options: everything after it is the need, whatever it looks like.
            if (args[i] == "--")
            {
                needWords.AddRange(args.Skip(i + 1));
                break;
            }

            // A verb is positional: only the first argument can be one, anything later with
            // the same spelling is part of the need.
            options = i == 0 && IsVerb(args[0])
                ? ParseVerb(args, ref i, options)
                : ParseOption(args, ref i, options, needWords);

            // An error stops the parse where it happened; `list` reads nothing after it.
            if (options.Error is not null || options.List)
                return options;
        }

        return Reconcile(options, needWords);
    }

    private static bool IsVerb(string arg) =>
        arg is "list" or "resume" or "promote" or "reopen" or "schedule" or "unschedule" or "rename" or "rephrase";

    /// <summary>
    /// The seven subcommands; <c>resume</c> and <c>promote</c> take the session slug,
    /// <c>reopen</c>, <c>schedule</c>, <c>unschedule</c> and <c>rename</c> the promoted team folder.
    /// </summary>
    private static ForgeCommandOptions ParseVerb(string[] args, ref int i, ForgeCommandOptions options)
    {
        var verb = args[i];
        if (verb == "list")
        {
            return i + 1 < args.Length
                ? options with { Error = "list takes no argument." }
                : options with { List = true };
        }

        // The words that follow are the request to rewrite, collected like a need.
        if (verb == "rephrase")
            return options with { Rephrase = true };

        if (verb == "reopen")
        {
            return i + 1 < args.Length
                ? options with { ReopenDirectory = args[++i] }
                : options with { Error = "reopen needs the team folder (the one `forge promote --to` wrote)." };
        }

        if (verb is "schedule" or "unschedule" or "rename")
            return ParseFolderVerb(verb, args, ref i, options);

        // The slug is taken as written: it is positional, so it is whatever follows the verb.
        if (i + 1 >= args.Length)
            return options with { Error = $"{verb} needs a session slug (see `orkeon forge list`)." };

        var slug = args[++i];
        return verb == "resume"
            ? options with { ResumeSlug = slug }
            : options with { PromoteSlug = slug };
    }

    /// <summary><c>schedule</c>, <c>unschedule</c> and <c>rename</c>: the promoted team folder comes first.</summary>
    private static ForgeCommandOptions ParseFolderVerb(string verb, string[] args, ref int i, ForgeCommandOptions options)
    {
        // The folder comes first: `forge schedule --check` without one names no folder,
        // rather than one called «--check» — nor `forge rename --name X` one called «--name».
        if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
            return options with { Error = $"{verb} needs the team folder (the one `forge promote --to` wrote)." };

        var folder = args[++i];
        return verb switch
        {
            "schedule" => options with { ScheduleDirectory = folder },
            "unschedule" => options with { UnscheduleDirectory = folder },
            _ => options with { RenameDirectory = folder },
        };
    }

    /// <summary>One option, one flag — or one word of the need typed on the command line.</summary>
    private static ForgeCommandOptions ParseOption(
        string[] args, ref int i, ForgeCommandOptions options, List<string> needWords)
    {
        var arg = args[i];

        if (arg.StartsWith("--", StringComparison.Ordinal) && arg.IndexOf('=', StringComparison.Ordinal) is var eq and > 0)
            return ParseAttached(arg[..eq], arg[(eq + 1)..], arg, options);

        if (arg == "--events")
        {
            // The only stream format is jsonl, and the value is optional: it is consumed only
            // when it IS `jsonl` (the spec's spelling). Any other word is
            // the need's — `--events veille des prix` used to send "des prix" (GAP-13).
            if (i + 1 < args.Length && string.Equals(args[i + 1], EventsFormat, StringComparison.OrdinalIgnoreCase))
                i++;
            return options with { Events = true };
        }

        if (ApplyFlag(arg, options) is { } flagged)
            return flagged;

        if (ValueOptionErrors.TryGetValue(arg, out var missing))
        {
            return TryTakeValue(args, ref i, VerbatimValueOptions.Contains(arg), out var value)
                ? ApplyValue(options, arg, value, missing)
                : options with { Error = missing };
        }

        if (arg.StartsWith('-'))
            return options with { Error = $"Unknown option '{arg}'." };

        needWords.Add(arg);
        return options;
    }

    /// <summary>One <c>--option=value</c>, cut at the first <c>=</c>: the same options as the spaced form.</summary>
    private static ForgeCommandOptions ParseAttached(string name, string value, string arg, ForgeCommandOptions options)
    {
        if (name == "--events")
        {
            return string.Equals(value, EventsFormat, StringComparison.OrdinalIgnoreCase)
                ? options with { Events = true }
                : options with { Error = $"--events takes only the value {EventsFormat}." };
        }

        if (ApplyFlag(name, options) is not null)
            return options with { Error = $"{name} takes no value." };

        if (!ValueOptionErrors.TryGetValue(name, out var missing))
            return options with { Error = $"Unknown option '{arg}'." };

        return value.Length > 0
            ? ApplyValue(options, name, value, missing)
            : options with { Error = missing };
    }

    /// <summary>The valueless switches; <see langword="null"/> when the argument is not one.</summary>
    private static ForgeCommandOptions? ApplyFlag(string arg, ForgeCommandOptions options) => arg switch
    {
        "--with-settings" => options with { WithSettings = true },
        "--auto" => options with { Auto = true },
        "--dry" => options with { Dry = true },
        "--edit" => options with { Edit = true },
        "--adopt" => options with { Adopt = true },
        "--check" => options with { Check = true },
        "--no-decision" => options with { NoDecision = true },
        _ => null,
    };

    /// <summary>
    /// Records the value of an option that takes one; <paramref name="invalid"/> is the
    /// message of the options this parse also has to interpret.
    /// </summary>
    private static ForgeCommandOptions ApplyValue(
        ForgeCommandOptions options, string arg, string value, string invalid) => arg switch
    {
        "--to" => options with { Destination = value },
        "--name" => WithTeamName(options, value, invalid),
        "--schedule" => WithSchedule(options, value),
        "--format" => options with { Format = value },
        "--crew-decision" => options with { CrewDecision = value },
        "--max-iterations" => WithMaxIterations(options, value, invalid),
        "--max-tokens" => WithMaxTokens(options, value, invalid),
        "--max-seconds" => WithMaxSeconds(options, value, invalid),
        "--settings" => options with { SettingsPath = value },
        "--read" => options with { ReadDirectory = value },
        "--reference" => options with { Reference = value },
        "--lang" => ForgeBrief.Languages.Contains(value) ? options with { Language = value } : options with { Error = invalid },
        _ => options with { PackDirectory = value },
    };

    /// <summary>The team's name on one line; a blank one says nothing and is refused like a missing one.</summary>
    private static ForgeCommandOptions WithTeamName(ForgeCommandOptions options, string value, string invalid)
    {
        var name = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return name.Length > 0 ? options with { TeamName = name } : options with { Error = invalid };
    }

    private static ForgeCommandOptions WithSchedule(ForgeCommandOptions options, string value) =>
        ForgeSchedule.TryParse(value, out var schedule, out var scheduleError)
            ? options with { Schedule = schedule }
            : options with { Error = scheduleError };

    private static ForgeCommandOptions WithMaxIterations(ForgeCommandOptions options, string value, string invalid) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var maxIterations)
        && maxIterations >= 1
            ? options with { MaxIterations = maxIterations }
            : options with { Error = invalid };

    private static ForgeCommandOptions WithMaxTokens(ForgeCommandOptions options, string value, string invalid) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var maxTokens)
            ? options with { MaxTokens = maxTokens }
            : options with { Error = invalid };

    private static ForgeCommandOptions WithMaxSeconds(ForgeCommandOptions options, string value, string invalid) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var maxSeconds)
            ? options with { MaxSeconds = maxSeconds }
            : options with { Error = invalid };

    /// <summary>
    /// The rules that only make sense once every argument has been read, in the order they
    /// are checked: the first one broken is the error. <c>promote</c> mounts nothing, so a
    /// read folder there would be silently ignored — and this parser never ignores an option
    /// silently; <c>reopen</c> starts no cycle, so every option that shapes one is refused
    /// there, and so does <c>rename</c>, whose only option is the name. <c>list</c> never
    /// reaches these rules: <see cref="Parse"/> refuses any argument after it.
    /// </summary>
    private static readonly (Func<ForgeCommandOptions, int, bool> Broken, string Error)[] ReconcileRules =
    [
        ((o, needWords) => (o.PromoteSlug is not null || o.ResumeSlug is not null) && needWords > 0,
            "promote and resume take the session slug only: no other word."),
        ((o, _) => o.PromoteSlug is not null && o.Destination is null,
            "promote needs --to <directory>."),
        ((o, _) => o.RenameDirectory is not null && o.TeamName is null,
            "rename needs --name <the team's new name>."),
        ((o, _) => PromoteOptionsWithoutPromote(o),
            "--to, --name, --schedule and --with-settings only apply to `forge promote` — and --name to `forge rename`."),
        ((o, _) => o.Edit && o.ResumeSlug is null,
            "--edit only applies to `forge resume`."),
        ((o, _) => o.Adopt && o.ResumeSlug is null,
            "--adopt only applies to `forge resume`."),
        ((o, _) => o.Adopt && o.Edit,
            "--adopt and --edit are two different answers to the same pause."),
        ((o, _) => o.Adopt && o.NoDecision,
            "--no-decision does not apply to `--adopt`: the adoption asks System One nothing."),
        ((o, _) => ReadOutsideACycle(o),
            "--read only applies to a new session or to `forge resume`."),
        ((o, _) => LanguageOutsideACycle(o),
            "--lang only applies to a new session or to `forge resume`."),
        ((o, _) => o.NoDecision && o.PromoteSlug is not null,
            "--no-decision only applies to a new session or to `forge resume`."),
        ((o, _) => o.CrewDecision is not null && o.PromoteSlug is not null,
            "--crew-decision only applies to a new session or to `forge resume`."),
        ((o, _) => ReferenceOutsideANewSession(o),
            "--reference only applies to a new session: a session keeps the reference it was created with."),
        ((o, needWords) => o.ReopenDirectory is not null && ShapesACycleOrNeed(o, needWords),
            "reopen takes no option but --events: it finds or rebuilds the team's session and starts nothing."),
        ((o, _) => o.Check && o.ScheduleDirectory is null,
            "--check only applies to `forge schedule`."),
        ((o, needWords) => o.Rephrase && needWords == 0,
            "rephrase needs the request to rewrite, typed after the verb."),
        ((o, _) => RephraseWithOptions(o),
            "rephrase takes the request, --events and --settings only: it rewrites the request and starts nothing."),
        ((o, needWords) => ActsOnASchedule(o) && ShapesACycleOrNeed(o, needWords),
            "schedule and unschedule take no option but --events (and --check for schedule): they act on the team folder's schedule and start nothing."),
        ((o, needWords) => o.RenameDirectory is not null && ShapesACycleOrNeed(o, needWords),
            "rename takes no option but --name and --events: it renames the team folder and starts nothing."),
    ];

    /// <summary>Whether an option of <c>forge promote</c> was passed to another verb — <c>--name</c> also belongs to <c>rename</c>.</summary>
    private static bool PromoteOptionsWithoutPromote(ForgeCommandOptions o) =>
        o.PromoteSlug is null
        && (o.Destination is not null || (o.TeamName is not null && o.RenameDirectory is null)
            || o.Schedule is not null || o.WithSettings);

    /// <summary>Whether <c>--read</c> was passed to a verb that starts no cycle.</summary>
    private static bool ReadOutsideACycle(ForgeCommandOptions o) =>
        o.ReadDirectory is not null && (o.PromoteSlug is not null || ActsOnATeamFolder(o));

    /// <summary>Whether <c>--lang</c> was passed to a verb that holds no conversation.</summary>
    private static bool LanguageOutsideACycle(ForgeCommandOptions o) =>
        o.Language is not null && (o.PromoteSlug is not null || ActsOnATeamFolder(o) || o.Rephrase);

    /// <summary>Whether <c>--reference</c> was passed to a verb other than a new session.</summary>
    private static bool ReferenceOutsideANewSession(ForgeCommandOptions o) =>
        o.Reference is not null
        && (o.ResumeSlug is not null || o.PromoteSlug is not null || ActsOnATeamFolder(o));

    /// <summary>Whether <c>rephrase</c> was given an option other than <c>--events</c> and <c>--settings</c>.</summary>
    private static bool RephraseWithOptions(ForgeCommandOptions o) =>
        o.Rephrase
        && (o.Format is not null || o.CrewDecision is not null || o.NoDecision || o.Auto || o.Dry || o.PackDirectory is not null
            || o.MaxIterations is not null || o.MaxTokens is not null || o.MaxSeconds is not null
            || o.ReadDirectory is not null || o.Reference is not null || o.Edit || o.Adopt);

    /// <summary>Whether an option that shapes a cycle, or a need, was passed to a verb that starts none.</summary>
    private static bool ShapesACycleOrNeed(ForgeCommandOptions o, int needWords) =>
        ShapesACycle(o) || needWords > 0;

    /// <summary>Whether the verb acts on a promoted team folder: <c>reopen</c>, <c>schedule</c>, <c>unschedule</c>, <c>rename</c>.</summary>
    private static bool ActsOnATeamFolder(ForgeCommandOptions o) =>
        o.ReopenDirectory is not null || ActsOnASchedule(o) || o.RenameDirectory is not null;

    /// <summary>Whether the verb is <c>schedule</c> or <c>unschedule</c>.</summary>
    private static bool ActsOnASchedule(ForgeCommandOptions o) =>
        o.ScheduleDirectory is not null || o.UnscheduleDirectory is not null;

    /// <summary>Whether any option that shapes a cycle was passed.</summary>
    private static bool ShapesACycle(ForgeCommandOptions o) =>
        o.Format is not null || o.CrewDecision is not null || o.NoDecision || o.Auto || o.Dry || o.PackDirectory is not null
        || o.SettingsPath is not null || o.MaxIterations is not null
        || o.MaxTokens is not null || o.MaxSeconds is not null;

    /// <summary>Applies <see cref="ReconcileRules"/>, then folds the need words into the need.</summary>
    private static ForgeCommandOptions Reconcile(ForgeCommandOptions options, List<string> needWords)
    {
        foreach (var (broken, error) in ReconcileRules)
        {
            if (broken(options, needWords.Count))
                return options with { Error = error };
        }

        return options with { Need = needWords.Count > 0 ? string.Join(' ', needWords) : null };
    }

    private static bool TryTakeValue(string[] args, ref int i, bool verbatim, out string value)
    {
        if (i + 1 < args.Length && (verbatim || !args[i + 1].StartsWith('-')))
        {
            value = args[++i];
            return true;
        }

        value = "";
        return false;
    }
}

/// <summary>
/// <c>orkeon forge</c> — the Atelier (SPEC-ORKEON-FORGE): need → generated crew →
/// sandboxed test → diagnosis → verdict → promotion, the interview carried by the pack
/// crew and the cycle by the engine. <c>--dry</c> stops after Validate;
/// <c>--read &lt;dir&gt;</c> points the trial's <c>/workspace</c> at a folder of documents;
/// <c>promote &lt;slug&gt; --to &lt;dir&gt;</c> ships a Ready session as an ordinary folder;
/// <c>reopen &lt;dir&gt;</c> finds or rebuilds the session of a promoted folder (FORGE-09);
/// <c>schedule &lt;dir&gt; [--check]</c> and <c>unschedule &lt;dir&gt;</c> install, check and remove
/// its schedule with the operating system's own scheduler; <c>rename &lt;dir&gt; --name
/// &lt;name&gt;</c> renames the team, all of it or nothing.
/// </summary>
internal static class ForgeCommand
{
    /// <summary>Exit code for a session/usage error, aligned on the CLI's contract.</summary>
    private const int ExitError = 1;

    /// <summary>Exit code for an unexpected runtime failure, aligned on the CLI's contract.</summary>
    private const int ExitRuntimeError = 2;

    /// <summary>Exit code of an interrupted run, aligned on the CLI's contract.</summary>
    private const int ExitCancelled = 130;

    /// <summary>Dispatches <c>forge</c> subcommands.</summary>
    /// <param name="console">The terminal the verb writes, reads and takes its interrupt key from.</param>
    /// <param name="args">The arguments after <c>forge</c>.</param>
    /// <param name="workingDirectoryOverride">The workspace; the process working directory when null.</param>
    /// <param name="scheduleHost">The operating system the schedule verbs act on; this machine's when null.</param>
    public static async Task<int> DispatchAsync(
        IRunnerConsole console, string[] args, string? workingDirectoryOverride = null, ForgeScheduleHost? scheduleHost = null)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(args);

        var workspace = workingDirectoryOverride ?? Directory.GetCurrentDirectory();
        var options = ForgeCommandOptions.Parse(args);

        if (options.Error is { } parseError)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {parseError}").ConfigureAwait(false);
            return ExitError;
        }

        if (options.List)
            return await ListAsync(console, workspace).ConfigureAwait(false);

        // Inside the guard: a model call that fails (a provider that cannot be reached, a CLI that is
        // not installed) is exit 2 with its sentence, never an unhandled exception (#473).
        if (options.Rephrase)
            return await GuardedAsync(console, () => ForgeRephraseVerb.RunAsync(console, workspace, options)).ConfigureAwait(false);

        if (options.PromoteSlug is not null)
            return await PromoteAsync(console, workspace, options, scheduleHost).ConfigureAwait(false);

        if (options.ScheduleDirectory is not null || options.UnscheduleDirectory is not null)
        {
            // Under the same guard as a reopen: the verbs write forge.json and schedule/, and a
            // disk that refuses must come back as an exit code, never as an unhandled exception.
            return await GuardedAsync(console, () => Task.FromResult(Schedule(console, options, scheduleHost ?? ForgeScheduleHost.ForCurrentMachine())))
                .ConfigureAwait(false);
        }

        if (options.RenameDirectory is not null)
        {
            // Under the same guard as the schedule verbs: the rename undoes what it did itself
            // when a step fails, and anything it did not foresee must still come back as an exit
            // code, never as an unhandled exception.
            return await GuardedAsync(console, () => Task.FromResult(Rename(console, workspace, options, scheduleHost ?? ForgeScheduleHost.ForCurrentMachine())))
                .ConfigureAwait(false);
        }

        if (options.ReopenDirectory is not null)
        {
            // Under the same guard as adoption, for the same reason: the rebuild writes a
            // session, and a disk that refuses must come back as an exit code with a
            // closed event stream.
            return await GuardedAsync(console, () => ReopenAsync(console, workspace, options)).ConfigureAwait(false);
        }

        if (options.Format is { } requestedFormat && !IsKnownFormat(requestedFormat))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: unknown format '{requestedFormat}' — use yaml or script.")
                .ConfigureAwait(false);
            return ExitError;
        }

        if (options.CrewDecision is { } requestedMode && !ForgeCrewDecision.IsKnown(requestedMode))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: unknown crew decision mode '{requestedMode}' — use none, optional or required.")
                .ConfigureAwait(false);
            return ExitError;
        }

        return await RunOrAdoptAsync(console, workspace, options).ConfigureAwait(false);
    }

    /// <summary>
    /// The refusal of a <c>required</c> crew's trial with <paramref name="hostCircuit"/> off. A missing key has its own
    /// remedy, which the off reason already names (the variable to set): turning the circuit on would change nothing.
    /// </summary>
    internal static string UnavailableDecisionMessage(DecisionCircuit hostCircuit) =>
        $"The crew's decision mode is 'required' and {hostCircuit.OffReason}: "
        + (hostCircuit.Cause == DecisionCircuitCause.NoKey
            ? "give the decision provider its key before its trial."
            : "configure a decision model, or set Orkeon:Decision:Enabled=true, before its trial.");

    /// <summary>
    /// <c>FORGE-DECISION-UNAVAILABLE</c> (#431): a <c>required</c> crew's trial with the host's decision circuit off
    /// (<c>Orkeon:Decision:Enabled=false</c>, no decision model) is refused on stderr, and with <c>--events</c> on the
    /// stream too, exit 1; <c>--dry</c>, which stops before the trial, only warns. Null when the cycle may go on.
    /// Both come after <c>session.started</c>, as <c>forge reopen</c> orders its warning; a refusal closes the stream
    /// with <c>session.finished</c> — on the status the session keeps when resumed, <c>failed</c> for a new one,
    /// which the caller deletes.
    /// </summary>
    private static async Task<int?> RefuseUnavailableDecisionAsync(
        IRunnerConsole console, ForgeEventWriter events, ForgeSession session, DecisionCircuit hostCircuit, ForgeCommandOptions options,
        bool resumed)
    {
        if (session.Document.CrewDecision != ForgeCrewDecision.Required || hostCircuit.Enabled)
            return null;

        var cause = ForgeCrewDecision.CauseName(hostCircuit);
        var message = UnavailableDecisionMessage(hostCircuit);
        if (options.Dry)
        {
            events.WarningAfterStart(ForgeCrewDecision.UnavailableCode, message);
            return null;
        }

        events.SessionStarted(session, resumed);
        if (options.Events)
            events.ErrorWithCause(ForgeCrewDecision.UnavailableCode, message, recoverable: false, terminal: true, cause, hostCircuit.Detail);
        events.SessionFinished(resumed ? StatusWord(session) : "failed", ExitError);
        await console.ErrorOutput.WriteLineAsync($"orkeon forge: {message} ({ForgeCrewDecision.UnavailableCode})").ConfigureAwait(false);
        return ExitError;
    }

    private static bool IsKnownFormat(string format) =>
        string.Equals(format, ForgeSession.FormatYaml, StringComparison.OrdinalIgnoreCase) || ForgeSession.IsScriptFormat(format);

    /// <summary>
    /// A verb at the CLI boundary: what it did not foresee becomes exit 2, like <c>orkeon run</c>,
    /// never an unhandled exception.
    /// </summary>
    private static async Task<int> GuardedAsync(IRunnerConsole console, Func<Task<int>> verb)
    {
        try
        {
            return await verb().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // the CLI boundary: anything unexpected becomes exit 2, like `orkeon run`
        catch (Exception ex)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {Explain(ex)}").ConfigureAwait(false);
            return ExitRuntimeError;
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// An adoption or a cycle, inside the guard: adoption writes the history and the session file,
    /// and a disk that refuses either must come back as the CLI's own exit code with a closed
    /// event stream — not as an unhandled exception that leaves a client waiting forever for a
    /// session.finished that will never come.
    /// </summary>
    private static async Task<int> RunOrAdoptAsync(IRunnerConsole console, string workspace, ForgeCommandOptions options)
    {
        try
        {
            return options.Adopt
                ? await AdoptAsync(console, workspace, options).ConfigureAwait(false)
                : await RunCycleAsync(console, workspace, options).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await console.ErrorOutput.WriteLineAsync("orkeon forge: interrupted — the session is saved and resumable.")
                .ConfigureAwait(false);
            return ExitCancelled;
        }
        catch (RunnerSettingsException ex)
        {
            // A setting the engine host refuses is a refusal like the others, exit 1 (GAP-35) —
            // not the unexpected error it fell into. The cycle answers the refusal of its own host
            // where it builds it (RefuseSettingsAsync, #475), with the error event and the session
            // it knows; adoption builds no host. This is the net under both: the sentence, exit 1.
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {ex.Message}").ConfigureAwait(false);
            return ExitError;
        }
#pragma warning disable CA1031 // the CLI boundary: anything unexpected becomes exit 2, like `orkeon run`
        catch (Exception ex)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {Explain(ex)}").ConfigureAwait(false);
            return ExitRuntimeError;
        }
#pragma warning restore CA1031
    }

    private static async Task<int> RunCycleAsync(IRunnerConsole console, string workspace, ForgeCommandOptions options)
    {
        // A read folder that does not exist is a typo, and the cheapest refusal there is:
        // before the session is even opened, so a mistyped path leaves no stray session
        // behind and no host boots to discover an absent mount base the hard way.
        var readRoot = options.ReadDirectory is { } readDirectory ? Path.GetFullPath(readDirectory) : null;
        if (await RefuseMissingReadRootAsync(console, readRoot).ConfigureAwait(false))
            return ExitError;

        // A reference that names no use case is refused the same way, and just as early:
        // before the session is opened and before any host boots, so a
        // mistyped id leaves no stray session behind and no model is ever asked.
        var reference = LoadReference(options.Reference, out var unknownReference);
        if (unknownReference is not null)
            return await RefuseReferenceAsync(console, options, unknownReference).ConfigureAwait(false);

        // Open or create the session first: it is cheap, offline, and `resume` must be
        // able to say "no such session" before any host boots.
        var resumed = options.ResumeSlug is not null;
        var (session, openExitCode) = await OpenSessionAsync(console, workspace, options, reference).ConfigureAwait(false);
        if (session is null)
            return openExitCode;

        // A resume composes with the reference the session recorded (D-01): the parser refuses
        // another one there.
        if (resumed)
            reference = await RecordedReferenceAsync(console, session).ConfigureAwait(false);

        // The engine host: same settings chain as `orkeon run` (explicit --settings →
        // next to the workspace → global), the read folder readable, the session writable,
        // and the forge's own services on top.
        var settingsPath = RunnerSettings.ResolveSettingsPath(options.SettingsPath, workspace, console.ErrorOutput);
        var box = new ForgeSubmissionBox();
        var tally = new ForgeUsageTally();
        var observer = new ForgeRunObserver();

        // The sandbox's write surface: /output lands inside the session, snapshotted per
        // run by the test stage. Everything else the crew sees is read-only.
        Directory.CreateDirectory(OutputDirectoryOf(session));

        if (!TryPlanMounts(console, workspace, readRoot, session, settingsPath, out var mountPlan, out var mountWarnings))
            return 1;

        // Disposing the renderer never touches the console output — it only wraps it.
        using var renderer = options.Events ? null : new ForgeTerminalRenderer(console.Output);
        var events = new ForgeEventWriter(renderer ?? console.Output);
        AnnounceWarnings(events, session, mountWarnings);

        // A settings file the host refuses (#475) is judged here, where the host is built: the
        // mount plan the build needs is the session's own, so the session is opened first, and a
        // new one is deleted with the refusal.
        using var host = TryBuildEngineHost(console, settingsPath, mountPlan, box, tally, observer, out var settingsRefusal);
        if (host is null)
            return await RefuseSettingsAsync(console, options, session, resumed, settingsRefusal!).ConfigureAwait(false);

        // No Llm section = no interview. Refuse with the remedy, before spending a turn —
        // the silent echo degrade that is acceptable for `orkeon run` would make the
        // assistant babble its own prompts back at the user.
        if (!host.Services.GetRequiredService<IConfiguration>().GetSection(ConfigurationKeys.LlmSection).Exists())
        {
            await console.ErrorOutput.WriteLineAsync(
                "orkeon forge: no LLM is configured (FORGE-LLM-UNAVAILABLE) — run `orkeon init`, or pass --settings.")
                .ConfigureAwait(false);
            return ExitError;
        }

        // The forge's own System One circuit (#435), resolved once for this process and never stored: --no-decision
        // turns it off without touching the host, so the trial below keeps hostCircuit whatever the switch says.
        // Resolved first, since session.started names it, even on the refusal below.
        var systemOne = ForgeSystemOne.Resolve(options.NoDecision, host.Services);
        events.SystemOne = systemOne;

        // A required crew cannot be tried without System One (#431): refused before the interview, while a dry run,
        // which stops before the trial, is only warned. A new session refused is deleted, so no session that never
        // started is left to list or resume; a refused resume keeps its session.
        var hostCircuit = DecisionCircuit.Of(host.Services);
        if (await RefuseUnavailableDecisionAsync(console, events, session, hostCircuit, options, resumed).ConfigureAwait(false) is { } refusal)
        {
            DiscardRefused(host, session, resumed);
            return refusal;
        }

        // The sandbox catalogue, built once: what the blueprint prompt shows is exactly what the
        // validation enforces (SPEC §9.1) — one list, two consumers.
        var crewTools = ForgeSandbox.SelectCrewTools(host.Services.GetServices<IBaseTool>(), session.Document.CrewDecision, hostCircuit);
        var knownTools = crewTools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

        var packPath = ForgePack.Ensure(session.Directory, options.PackDirectory);
        // The interview's scoped ports (act's prune, #461) come from one scope of the session's life, left before the host.
        using var assistantScope = host.Services.CreateScope();
        var assistant = new ForgeCrewAssistant(
            host.Services, session, packPath, reference: reference, language: options.Language, crewTools: crewTools,
            scopeServices: assistantScope.ServiceProvider);

        observer.Attach(events, withCalls: options.Events);
        var channel = ChannelOf(console, options);

        // The dry-pause edit (v3 W-10): the wizard's Composer step shows the proposed
        // agents while the engine is off — amending one is a resume that carries the
        // blueprint over the channel, validated in full, then a deterministic re-render.
        // The arbitration keeps its own edit decision; this path only exists BEFORE the
        // trial of the current iteration, so it charges none — unless a budget stop between
        // the two passes of that trial kept one (#431): the edit then charges a new cycle.
        if (options.Edit
            && await ApplyEditedBlueprintAsync(console, session, channel, events, knownTools).ConfigureAwait(false) is { } editExitCode)
        {
            return editExitCode;
        }

        // The amendment announced the session itself, before the exchange.
        var announce = !options.Edit;

        var engine = new ForgeEngine(
            session,
            events,
            [
                BriefStageOf(assistant, channel, options, resumed, host, systemOne),
                new BlueprintStage(assistant, systemOne),
                new RenderStage(),
                new ValidateStage(knownTools),
                new TestStage(new ForgeCrewTestBench(host.Services, workspace: workspace, readRoot: readRoot,
                    mailAuthor: new ForgeTrialMailAuthor(host.Services.GetService<Orkeon.Domain.SharedKernel.ILlmProvider>())),
                    observer, hostCircuit, systemOne),
                new DiagnoseStage(new LlmForgeJudge(host.Services.GetService<Orkeon.Domain.SharedKernel.ILlmProvider>()), systemOne),
                // A resume that lands AT the arbitration (a reopen, or an interruption
                // there) re-announces the stored verdict before asking again.
                new VerdictStage(options.Auto, channel, knownTools,
                    recallVerdict: resumed && session.State == ForgeState.Verdict),
            ]);

        var result = await engine
            .RunAsync(resumed, stopBefore: options.Dry ? ForgeState.Test : null, announce: announce)
            .ConfigureAwait(false);

        await AnnounceDryPauseAsync(console, session, options, result).ConfigureAwait(false);
        return result.ExitCode;
    }

    // A read folder that does not exist is refused in one line; true when it was.
    private static async Task<bool> RefuseMissingReadRootAsync(IRunnerConsole console, string? readRoot)
    {
        if (readRoot is null || Directory.Exists(readRoot))
            return false;

        await console.ErrorOutput.WriteLineAsync($"orkeon forge: --read names no directory: '{readRoot}'.")
            .ConfigureAwait(false);
        return true;
    }

    private static void AnnounceWarnings(ForgeEventWriter events, ForgeSession session, IEnumerable<string> mountWarnings)
    {
        foreach (var warning in mountWarnings)
            events.Warning(ForgeErrorCodes.MountAmbiguous, warning);
        // Said right after session.started, as forge reopen says it.
        if (session.CrewDecisionDerived)
            events.WarningAfterStart(ForgeCrewDecision.DerivedWarning, DerivedCrewDecisionMessage(session));
    }

    // A new session refused is deleted with its host; a refused resume keeps its session.
    private static void DiscardRefused(IDisposable host, ForgeSession session, bool resumed)
    {
        if (resumed)
            return;

        host.Dispose();
        session.DeleteQuietly();
    }

    private static IForgeUserChannel ChannelOf(IRunnerConsole console, ForgeCommandOptions options)
        => options.Events
            ? new JsonLinesUserChannel(console.Input)
            : new TerminalUserChannel(console.Input, console.Output);

    /// <summary>The use case <c>--reference</c> names, loaded; null without the option, or with <paramref name="unknown"/> set to the error message when it names none.</summary>
    private static ForgeReference? LoadReference(string? referenceId, out string? unknown)
    {
        unknown = null;
        if (referenceId is null)
            return null;

        if (!UseCaseCatalog.Embedded.TryGet(referenceId, out _))
        {
            unknown = UnknownUseCase.Message(referenceId);
            return null;
        }

        return ForgeReference.Load(referenceId);
    }

    /// <summary>
    /// The cycle's mount plan, once the settings are known to let it stand — false when they do
    /// not, the refusal already written in one line.
    /// <para>
    /// Forge accepts no --mount: its three roots are its own CliMounts, and the host places
    /// a CliMount by virtual root against the settings — a settings entry
    /// on /workspace, /forge or /output is replaced for the trial, and logged as such. So
    /// they are NOT reserved here, and must not be: /output is an ordinary mount for a run,
    /// and the name a team's write folder usually has, so a settings file naming it is the
    /// normal case, not a mistake. Refusing it — as the guard that
    /// predated D-01 did — stopped the wizard's first trial on the very folder the user had
    /// just associated. The one root the forge does not mount itself is /sandbox: the file
    /// system registers it internally in every host, a settings entry there still reaches
    /// the registry's duplicate check, and only this guard turns that crash into one line.
    /// </para>
    /// <para>
    /// The forge's three CliMounts replace every settings entry of /workspace, /forge and
    /// /output — a machine with two /output entries (VFS-90) forges unchanged. Any other
    /// root declared twice with nothing to pick one is refused here, in one line.
    /// </para>
    /// </summary>
    private static bool TryPlanMounts(IRunnerConsole console,
        string workspace, string? readRoot, ForgeSession session, string? settingsPath,
        out RunnerMountPlan mountPlan, out IReadOnlyList<string> warnings)
    {
        mountPlan = BuildMountPlan(workspace, readRoot, session);
        warnings = [];
        // The forge takes no --mount, no --mount-id, no crew: a root declared twice is withdrawn
        // and said so (CH-12), on stderr here and as an event once the writer exists.
        if (!RunnerExecution.EnsureReservedRootsAreFree([], settingsPath, console.ErrorOutput, RunnerVirtualRoots.Sandbox)
            || !RunnerExecution.EnsureMountSelectionIsResolvable(
                mountPlan.CliMounts, [], CrewMountDeclarations.None, settingsPath, OfferedMountSelectors.None, console.ErrorOutput, out var selection))
        {
            return false;
        }

        warnings = selection.Warnings;
        return true;
    }

    /// <summary>
    /// The engine host. stdout carries the --events jsonl protocol. The default preset writes
    /// warnings there, so one line like «Access denied by registry for virtual path '.'» lands
    /// in the middle of the event stream and every consumer has to guess which lines are
    /// events. Warnings still matter — they go to stderr.
    /// </summary>
    internal static Microsoft.Extensions.Hosting.IHost BuildEngineHost(IRunnerConsole console,
        string? settingsPath, RunnerMountPlan mountPlan, ForgeSubmissionBox box, ForgeUsageTally tally, ForgeRunObserver observer) =>
        RunnerHost.Build(
            settingsPath,
            mountPlan,
            configureLogging: (_, logging) =>
            {
                logging.AddSimpleConsole(o =>
                {
                    o.SingleLine = true;
                    o.TimestampFormat = "HH:mm:ss.fff ";
                });
                logging.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
                    o => o.LogToStandardErrorThreshold = LogLevel.Trace);
                logging.SetMinimumLevel(LogLevel.Warning);
                // The host's own decisions stay visible above that floor: the LLM it resolved,
                // and a settings entry one of the forge's mounts replaced (D-01) — the trial
                // writes into the session's bench, not into the folder the settings name as
                // /output, and the log is where that is said.
                logging.AddFilter("Orkeon.Hosting.RunnerHost", LogLevel.Information);
            },
            configureServices: (_, services) =>
            {
                services.AddSingleton(console);
                AddEngineServices(services, box, tally, observer);
            },
            configureBuilder: b => EmbeddingFingerprintDefault.Apply(b, ForgeFingerprintPath));

    /// <summary>
    /// The engine host, or null with <paramref name="refusal"/> — the host's own sentence — when
    /// it refuses the settings it is built on.
    /// </summary>
    private static Microsoft.Extensions.Hosting.IHost? TryBuildEngineHost(IRunnerConsole console,
        string? settingsPath, RunnerMountPlan mountPlan, ForgeSubmissionBox box, ForgeUsageTally tally, ForgeRunObserver observer,
        out string? refusal)
    {
        refusal = null;
        try
        {
            return BuildEngineHost(console, settingsPath, mountPlan, box, tally, observer);
        }
        catch (RunnerSettingsException ex)
        {
            refusal = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// A cycle whose settings the engine host refuses (#475): <c>FORGE-SETTINGS-REFUSED</c>, exit 1.
    /// Written as an unknown <c>--reference</c> is: with <c>--events</c> the <c>error</c> — the
    /// host's sentence as its message — then <c>session.finished</c> on the stream and nothing on
    /// stderr; in the terminal the one line on stderr. No <c>session.started</c> precedes: it names
    /// the circuits of a host that was never built. A new session never started and is deleted
    /// (<c>recoverable: false</c>, closed on «failed»); a resumed one is left as it was and is
    /// resumable once the settings are fixed (<c>recoverable: true</c>, closed on the status it holds).
    /// </summary>
    private static async Task<int> RefuseSettingsAsync(
        IRunnerConsole console, ForgeCommandOptions options, ForgeSession session, bool resumed, string refusal)
    {
        if (!resumed)
            session.DeleteQuietly();

        if (!options.Events)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {refusal}").ConfigureAwait(false);
            return ExitError;
        }

        var events = new ForgeEventWriter(console.Output);
        events.Error(ForgeErrorCodes.SettingsRefused, refusal, recoverable: resumed, terminal: true);
        events.SessionFinished(resumed ? StatusWord(session) : "failed", ExitError);
        return ExitError;
    }

    /// <summary>The embedding fingerprint's default home: the session's writable mount.</summary>
    private const string ForgeFingerprintPath = "/forge/embedding-fingerprint.json";

    /// <summary>
    /// The interview stage. A run that does not stop before its trial holds that trial in this
    /// process: a folder it confirms must be one the host's path validator — fixed now, at the
    /// host's build — lets the trial read (GAP-27). A --dry run leaves the trial to a resume,
    /// which mounts and allows the confirmed folders when its own host is built (the way a resumed session
    /// does).
    /// </summary>
    private static BriefStage BriefStageOf(
        ForgeCrewAssistant assistant, IForgeUserChannel channel, ForgeCommandOptions options, bool resumed,
        Microsoft.Extensions.Hosting.IHost host, ForgeSystemOne systemOne)
    {
        var trialPathValidator = options.Dry
            ? null
            : host.Services.GetRequiredService<Orkeon.Domain.Tools.Security.IPathValidator>();
        return new BriefStage(
            assistant, channel, resumed ? null : options.Need,
            autoConfirmFolders: options.Auto, trialPathValidator: trialPathValidator, systemOne: systemOne);
    }

    /// <summary>
    /// The VFS surface of a cycle: the read folder as <c>/workspace</c> (read-only), the
    /// session as <c>/forge</c> and the session's output folder as <c>/output</c> (both
    /// writable) — the assistant's view — plus, once the session has them, the confirmed
    /// folders where the trial mounts them (<see cref="ForgeFolders.TrialMounts"/>);
    /// a confirmed folder on <c>/workspace</c> or <c>/output</c> replaces the default one. <paramref name="readRoot"/> is <c>--read</c>, resolved; null reads the
    /// workspace itself, the default. The workspace keeps every other role whatever is read:
    /// the session stays under <see cref="ForgeSession.RootFor"/> of the workspace and the
    /// settings still resolve next to it — <c>--read</c> moves the documents, not the atelier.
    /// <para>
    /// The folders the forge reads are inputs of the plan, as the script directory of
    /// <c>orkeon run</c> and the corpus of <c>orkeon rag</c> are: the path validator behind every
    /// file tool opens them without the external-mounts flag, which the forge never sets.
    /// </para>
    /// <para>
    /// Built here, apart from the host, so it can be asserted without an LLM.
    /// </para>
    /// </summary>
    internal static RunnerMountPlan BuildMountPlan(string workspace, string? readRoot, ForgeSession session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentNullException.ThrowIfNull(session);

        // The confirmed folders, when the session already has them — a resume, the
        // trial a client launches after the composition: mounted at the host's build, so a
        // directory the user bound outside the working directory is whitelisted like --read.
        // A list confirmed later in this same run reaches the trial through its scope instead
        // (ForgeTrialScope); its directories are the session's own, or --read, or the workspace.
        var folders = ForgeFolders.Confirmed(session) is { Count: > 0 } confirmed
            ? ForgeFolders.TrialMounts(session, confirmed, workspace, readRoot)
            : [];
        var claimed = folders.Select(m => m.Folder.Path).ToHashSet(StringComparer.Ordinal);

        // Quoted, like every other spec the framework builds: a session, workspace or
        // read-folder path carrying a ':' or ';' would otherwise split into the wrong
        // segments and the forge would die at host build with a grammar error about
        // a path the user never typed. /workspace and /output stay the assistant's and the
        // settings' replacement unless a confirmed folder takes them; the trial drops them.
        var mounts = new List<string>();
        if (!claimed.Contains(RunnerVirtualRoots.Workspace))
            mounts.Add($"{FileSystemMount.Quote(readRoot ?? workspace)}:{RunnerVirtualRoots.Workspace}:ro");
        mounts.Add($"{FileSystemMount.Quote(session.Directory)}:{RunnerVirtualRoots.Forge}:rw");
        if (!claimed.Contains(RunnerVirtualRoots.Output))
            mounts.Add($"{FileSystemMount.Quote(OutputDirectoryOf(session))}:{RunnerVirtualRoots.Output}:rw");
        mounts.AddRange(folders.Select(m => m.Spec));

        return new RunnerMountPlan
        {
            CliMounts = mounts,
            WithdrawsAmbiguousRoots = true,
            // The folders the forge reads and writes are its own inputs: open without the flag.
            InputDirectories =
            [
                readRoot ?? workspace,
                session.Directory,
                OutputDirectoryOf(session),
                .. folders.Select(m => m.PhysicalPath),
            ],
        };
    }

    /// <summary>
    /// What the forge adds to the runner host it builds: the submission box and the usage
    /// tally the assistant reports through, the run observer the test stage reads, the two
    /// submission tools, and what <c>orkeon run</c> adds to the RAG subsystem — a trial runs
    /// the crew <c>orkeon run</c> will run once it is promoted, so it offers the same profiles
    /// (GAP-25). Built here, apart from the cycle, so a test builds the engine host the verb runs.
    /// </summary>
    internal static void AddEngineServices(
        IServiceCollection services,
        ForgeSubmissionBox box,
        ForgeUsageTally tally,
        ForgeRunObserver observer)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(tally);
        ArgumentNullException.ThrowIfNull(observer);

        services.AddSingleton(box);
        services.AddSingleton(tally);
        services.AddSingleton<ILlmUsageSink>(tally);
        services.AddSingleton<ILlmCallObserver>(observer);
        // Registering a delta sink is what puts the assistant on the provider's
        // streaming path, and that is the point: the meter then moves with each
        // chunk instead of once a whole response has been written. The
        // OpenAI-compatible base reassembles tool_calls from stream fragments for
        // exactly this loop, so brief_submit / blueprint_submit are unaffected.
        services.AddSingleton<ILlmDeltaSink>(tally);
        services.AddSingleton<Orkeon.Application.Crew.ICrewExecutionHook>(observer);
        services.AddSingleton<IBaseTool>(new BriefSubmitTool(box));
        services.AddSingleton<IBaseTool>(new BlueprintSubmitTool(box));

        // The ONNX cross-encoder of the balanced and quality profiles: without it a forged
        // crew's rag_search on a host set to either failed its trial with "Unknown reranker
        // 'onnx'", and worked once promoted.
        RunCommand.AddCliRagServices(services);
    }

    /// <summary>Where the trial bench writes <c>/output</c>: inside the session, snapshotted per run.</summary>
    private static string OutputDirectoryOf(ForgeSession session) =>
        Path.Combine(session.Directory, TestStage.OutputDirectoryName);

    /// <summary>
    /// An unknown <c>--reference</c>: the catalogue's own typed error,
    /// <c>USECASES-UNKNOWN-ID</c>. No session exists, so the stream carries the error and closes on
    /// «failed», like a reopen that could produce none; the terminal gets the one line.
    /// </summary>
    private static async Task<int> RefuseReferenceAsync(IRunnerConsole console, ForgeCommandOptions options, string error)
    {
        if (!options.Events)
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {error}").ConfigureAwait(false);
            return ExitError;
        }

        var events = new ForgeEventWriter(console.Output);
        events.Error(UnknownUseCase.Code, error, recoverable: false, terminal: true);
        events.SessionFinished("failed", ExitError);
        return ExitError;
    }

    /// <summary>
    /// The reference a resumed session composes with: the one it recorded (D-01). A use case this
    /// build no longer carries is said on stderr and composed without — the session still resumes,
    /// and keeps its provenance as recorded.
    /// </summary>
    private static async Task<ForgeReference?> RecordedReferenceAsync(IRunnerConsole console, ForgeSession session)
    {
        if (session.Document.Reference is not { } recorded)
            return null;

        var reference = ForgeReference.Recorded(recorded);
        if (reference is null)
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: the use case '{recorded.Id}' this session was composed from is no longer in the"
                + " catalogue — the team is composed without it.")
                .ConfigureAwait(false);
        }

        return reference;
    }

    /// <summary>
    /// Opens the session <c>resume</c> names, or creates a new one — composed from
    /// <paramref name="reference"/>, when there is one. A refusal is reported on stderr and comes
    /// back as a null session carrying the exit code.
    /// </summary>
    private static async Task<(ForgeSession? Session, int ExitCode)> OpenSessionAsync(IRunnerConsole console,
        string workspace, ForgeCommandOptions options, ForgeReference? reference)
    {
        if (options.ResumeSlug is not { } slug)
            return (await CreateSessionAsync(console, workspace, options, reference).ConfigureAwait(false), 0);

        if (!ForgeSession.TryLoadBySlug(workspace, slug, out var loaded, out var loadError))
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {loadError}").ConfigureAwait(false);
            return (null, ExitError);
        }

        var session = loaded!;
        if (session.Status is ForgeSessionStatus.Failed)
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: session '{slug}' is {session.Document.Status} and cannot be resumed.")
                .ConfigureAwait(false);
            return (null, ExitError);
        }

        // The crew's decision mode is a fact of its plan, as its format is (#431): a resume cannot change it, and is
        // refused before anything is saved, so a session older than the option keeps no mode it was refused with.
        if (await RefuseCrewDecisionChangeAsync(console, session, options).ConfigureAwait(false))
            return (null, ExitError);

        // The reopen (W-09): anything that reached a verdict re-enters at the
        // arbitration — modify / re-try / re-adopt. No-op on an ordinary resume.
        session.TryReopen(DateTimeOffset.UtcNow);

        // The session's format is a fact of its artifacts: resuming cannot change it.
        if (options.Format is { } requestedFormat
            && !string.Equals(requestedFormat, session.Document.Format, StringComparison.OrdinalIgnoreCase))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: session '{slug}' was created with --format {session.Document.Format}"
                + " — the format of a session cannot change on resume.")
                .ConfigureAwait(false);
            return (null, ExitError);
        }

        // A session older than --crew-decision gets the mode its plan implies, now recorded.
        session.EnsureCrewDecision(DateTimeOffset.UtcNow);

        if (ForgeSession.IsScriptFormat(session.Document.Format) && !EsbuildAvailable(workspace, options))
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: session '{slug}' renders a script crew and esbuild was not found"
                + " (FORGE-ESBUILD-MISSING) — install the toolchain (see `orkeon doctor`) and resume again.")
                .ConfigureAwait(false);
            return (null, ExitError);
        }

        RaiseBudget(session, options);
        return (session, 0);
    }

    /// <summary>
    /// Whether <c>--crew-decision</c> names another mode than the session's (#431) — recorded, or implied by the plan
    /// of a session older than the option — refused on stderr, with nothing saved. Plain resume and adoption alike.
    /// </summary>
    private static async Task<bool> RefuseCrewDecisionChangeAsync(IRunnerConsole console, ForgeSession session, ForgeCommandOptions options)
    {
        if (options.CrewDecision is not { } requestedMode)
            return false;

        var mode = session.CrewDecisionOrDerived();
        if (ForgeCrewDecision.Normalize(requestedMode) == mode)
            return false;

        await console.ErrorOutput.WriteLineAsync(
            $"orkeon forge: session '{session.Document.Slug}' was created with --crew-decision {mode}"
            + " — the decision mode of a session cannot change on resume.")
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>The warning that a session older than <c>--crew-decision</c> was given the mode its plan implies.</summary>
    private static string DerivedCrewDecisionMessage(ForgeSession session) =>
        $"Session '{session.Document.Slug}' predates --crew-decision: its plan makes it '{session.Document.CrewDecision}', now recorded.";

    /// <summary>
    /// A brand-new session, with the budget the command line asked for and the reference it is
    /// composed from, recorded in English until the promotion knows the brief's language (D-04).
    /// </summary>
    private static async Task<ForgeSession> CreateSessionAsync(IRunnerConsole console,
        string workspace, ForgeCommandOptions options, ForgeReference? reference)
    {
        var format = options.Format ?? ForgeSession.FormatYaml;
        if (ForgeSession.IsScriptFormat(format) && !EsbuildAvailable(workspace, options))
        {
            // The clean degradation of SPEC §8.2: fall back to YAML with the remedy,
            // never a transpilation error a beginner cannot read.
            await console.ErrorOutput.WriteLineAsync(
                "orkeon forge: esbuild was not found (FORGE-ESBUILD-MISSING) — rendering YAML instead;"
                + " install the script toolchain (see `orkeon doctor`) to get a .ork.ts crew.")
                .ConfigureAwait(false);
            format = ForgeSession.FormatYaml;
        }

        return ForgeSession.Create(
            workspace,
            options.Need,
            format: format,
            crewDecision: ForgeCrewDecision.Normalize(options.CrewDecision),
            budget: new ForgeBudget
            {
                MaxIterations = options.MaxIterations ?? ForgeBudget.DefaultMaxIterations,
                MaxTokens = options.MaxTokens ?? 0,
                MaxWallSeconds = options.MaxSeconds ?? 0,
            },
            reference: reference?.RecordIn(language: null));
    }

    /// <summary>
    /// The dry-pause edit (v3 W-10): the client sends the amended blueprint over the channel,
    /// it is validated in full and the session moves back to a deterministic re-render.
    /// Returns the exit code when the amendment is refused, null when it was applied.
    /// </summary>
    private static async Task<int?> ApplyEditedBlueprintAsync(IRunnerConsole console,
        ForgeSession session,
        IForgeUserChannel channel,
        ForgeEventWriter events,
        IReadOnlyCollection<string> knownTools)
    {
        if (session.State != ForgeState.Test)
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: --edit amends a session paused before its trial; session '{session.Document.Slug}'"
                + $" is at '{ForgeEventWriter.Spell(session.State)}' — at the arbitration, use the edit decision instead.")
                .ConfigureAwait(false);
            return ExitError;
        }

        events.SessionStarted(session, resumed: true);

        // A budget stop between the two passes of an optional crew's trial (#431) kept the on pass of the crew as it
        // was: the edited crew is a new cycle, charged like the arbitration's edit, so its trial gets a run number of
        // its own and runs both passes. Refused, with nothing saved, when no cycle is left.
        var newCycle = TestStage.HasKeptPass(session);
        if (newCycle && !session.Document.Budget.CanStartIteration)
        {
            var detail =
                $"session '{session.Document.Slug}' stopped between the two passes of its trial, and an edited crew is a new"
                + $" cycle: its {session.Document.Budget.MaxIterations} iteration(s) are spent — raise --max-iterations, or resume without --edit.";
            events.Error(ForgeEngine.CodeBudgetExhausted, detail, recoverable: true, terminal: true);
            events.SessionFinished(StatusWord(session), ExitError);
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {detail} ({ForgeEngine.CodeBudgetExhausted})").ConfigureAwait(false);
            return ExitError;
        }

        var json = await channel.ReadBlueprintAsync(CancellationToken.None).ConfigureAwait(false)
            ?? throw new OperationCanceledException("The user channel closed while sending the edited blueprint.");
        if (VerdictStage.ValidateEditedBlueprint(json, knownTools, events, terminal: true, ForgeFolders.ExistingPaths(session), ForgeFolders.Of(session), session.Document.CrewDecision) is not { } edited)
        {
            // The session has not moved: it waits at the same pause, resumable again.
            events.SessionFinished("paused", ExitError);
            return ExitError;
        }

        if (newCycle)
        {
            session.Document.Budget.RegisterIteration();
            session.Document.Iteration = session.Document.Budget.ConsumedIterations;
        }

        session.SaveArtifact(ForgeSession.BlueprintFileName, edited);
        events.Emit("blueprint.ready", new { blueprint = edited, iteration = session.Document.Iteration });
        var now = DateTimeOffset.UtcNow;
        session.AppendHistory(ForgeState.Test, ForgeTrigger.BlueprintEdited, ForgeState.Render, now);
        session.SetState(ForgeState.Render);
        session.Save(now);
        return null;
    }

    /// <summary>Where a <c>--dry</c> run stopped and how to take it from there — terminal only.</summary>
    private static async Task AnnounceDryPauseAsync(IRunnerConsole console,
        ForgeSession session, ForgeCommandOptions options, ForgeEngineResult result)
    {
        if (options.Events || !options.Dry || result.Outcome != ForgeEngineOutcome.Paused)
            return;

        await console.Output.WriteLineAsync(
            $"Generated and validated under {Path.Combine(session.Directory, ForgeYamlRenderer.CrewDirectoryName)}."
            + $" Try it: orkeon forge resume {session.Document.Slug}"
            + $" — or keep it as it is, without a trial: orkeon forge resume {session.Document.Slug} --adopt")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <c>forge resume &lt;slug&gt; --adopt</c>: take the team as generated, without running
    /// a trial. Fully offline — no host, no LLM, no run directory.
    /// <para>
    /// The pause this answers is the one <c>--dry</c> leaves behind: the crew is rendered
    /// and it passed validation, and the only thing the trial would add is evidence about
    /// how it behaves. Promotion never needed that evidence — <c>verdict.json</c> is
    /// optional and the generated card already says «no verdict recorded» when there is
    /// none — so the trial was a toll, not a check. Refusing to pay it is the user's call;
    /// the session records that it was skipped rather than pretending a verdict was earned.
    /// </para>
    /// </summary>
    private static async Task<int> AdoptAsync(IRunnerConsole console, string workspace, ForgeCommandOptions options)
    {
        if (!ForgeSession.TryLoadBySlug(workspace, options.ResumeSlug!, out var session, out var loadError))
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {loadError}").ConfigureAwait(false);
            return ExitError;
        }

        // The crew's decision mode, as a plain resume reads it (#431): refused when --crew-decision names another,
        // before anything is saved; derived and recorded for a session older than the option, so the adopted crew's
        // FORGE.md, its launcher and session.started all state it.
        if (await RefuseCrewDecisionChangeAsync(console, session!, options).ConfigureAwait(false))
            return ExitError;
        session!.EnsureCrewDecision(DateTimeOffset.UtcNow);

        using var renderer = options.Events ? null : new ForgeTerminalRenderer(console.Output);
        var events = new ForgeEventWriter(renderer ?? console.Output);
        events.SessionStarted(session, resumed: true);
        if (session.CrewDecisionDerived)
            events.Warning(ForgeCrewDecision.DerivedWarning, DerivedCrewDecisionMessage(session));

        if (!session.TryAdoptWithoutTrial(DateTimeOffset.UtcNow))
        {
            var detail =
                $"session '{options.ResumeSlug}' is {session.Document.Status} at "
                + $"'{ForgeEventWriter.Spell(session.State)}' — adoption without a trial answers the "
                + "pause left by --dry, where the crew is generated and validated and nothing has run.";
            // Recoverable, and finished on the status the session ACTUALLY holds: nothing
            // moved on disk, so calling the session failed would strand a client on a
            // verdict about the session rather than about the command it just refused.
            events.Error(ForgeErrorCodes.InvalidState, detail, recoverable: true, terminal: true);
            events.SessionFinished(StatusWord(session), ExitError);
            if (!options.Events)
                await console.ErrorOutput.WriteLineAsync($"orkeon forge: {detail}").ConfigureAwait(false);
            return ExitError;
        }

        events.SessionFinished("ready", 0);
        if (!options.Events)
        {
            await console.Output.WriteLineAsync(
                $"Adopted without a trial. Ship it with: orkeon forge promote {session.Document.Slug} --to <directory>")
                .ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// <c>forge reopen &lt;team-folder&gt;</c> (FORGE-09): makes sure a session exists for a
    /// promoted team, so the atelier can be reopened on it — « Modify » in a client, or
    /// <c>forge resume</c> here. Fully offline — no host, no LLM.
    /// <para>
    /// Rule R (<see cref="ForgeTeamLink"/>) decides which session the folder is
    /// linked to: the one whose id its <c>forge.json</c> carries, unless that session's
    /// <c>promotedTo</c> names another folder still carrying the same id — then this one is a
    /// copy. A linked session is reported as it stands; nothing is moved — the resume that
    /// follows does the reopen, as it always did — except its <c>promotedTo</c>, pointed at the
    /// folder when the folder was moved or renamed since. When no session is linked (deleted,
    /// imported, forged on another machine, a copy, a folder without an id), one is
    /// <b>rebuilt</b> from the folder itself: the plan read back from <c>crew/</c>, the brief
    /// from <c>forge.json</c> when the promotion left one — derived from the plan otherwise, and
    /// said so — and the crew copied verbatim. It lands at the dry pause with <c>promotedTo</c>
    /// set and its new id written into the folder's <c>forge.json</c>, so an amendment, a trial
    /// or an adoption follow exactly as after <c>--dry</c>, the re-adoption updates the same
    /// folder in place, and the next reopen finds this session instead of rebuilding another.
    /// </para>
    /// </summary>
    private static async Task<int> ReopenAsync(IRunnerConsole console, string workspace, ForgeCommandOptions options)
    {
        var teamDirectory = Path.GetFullPath(options.ReopenDirectory!);
        using var renderer = options.Events ? null : new ForgeTerminalRenderer(console.Output);
        var events = new ForgeEventWriter(renderer ?? console.Output);

        if (!Directory.Exists(teamDirectory))
        {
            return await RefuseReopenAsync(console, events, options, $"reopen names no directory: '{teamDirectory}'.")
                .ConfigureAwait(false);
        }

        var link = ForgeTeamLink.Resolve(workspace, teamDirectory);
        if (link is { IsLinked: true, Session: { } existing })
            return await ReopenLinkedAsync(console, existing, link.Kind, teamDirectory, events, options).ConfigureAwait(false);

        // A copy gets a session of its own (D-05): the rebuild rewrites the id the copy carried,
        // so it can never reopen, nor update, its original's.
        var isCopy = link.Kind == TeamSessionLinkKind.Copy;
        ForgeRebuildResult rebuilt;
        try
        {
            rebuilt = ForgeSessionRebuilder.Rebuild(workspace, teamDirectory, DateTimeOffset.UtcNow, isCopy);
        }
        catch (InvalidOperationException ex)
        {
            return await RefuseReopenAsync(console, events, options, ex.Message).ConfigureAwait(false);
        }

        var session = rebuilt.Session;
        var recorded = rebuilt.BriefSource == ForgeBriefSource.Recorded;
        events.SessionStarted(session, resumed: false);
        if (rebuilt.CrewDecisionDerived)
        {
            events.Warning(
                ForgeCrewDecision.DerivedWarning,
                $"The crew of '{teamDirectory}' declares no decision mode: its plan makes it '{session.Document.CrewDecision}',"
                + $" and the next render writes mode: {session.Document.CrewDecision}.");
        }

        events.Emit("team.reopened", new
        {
            slug = session.Document.Slug,
            dir = session.Directory,
            path = teamDirectory,
            state = ForgeEventWriter.Spell(session.State),
            rebuilt = true,
            brief = recorded ? "recorded" : "derived",
        });
        events.SessionFinished("paused", 0);

        if (!options.Events)
        {
            var copyOf = isCopy ? link.Session!.Document.PromotedTo : null;
            await console.Output.WriteLineAsync(RebuiltSummary(session.Document.Slug, teamDirectory, recorded, copyOf))
                .ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// A reopen that found the session rule R links to the folder: reported as it stands —
    /// pointed at the folder first when the folder was moved or renamed since (case 3: the
    /// original. The session follows it, so its next promotion updates the folder where it now
    /// is — and a copy made from here on is told apart from it by this path).
    /// </summary>
    private static async Task<int> ReopenLinkedAsync(IRunnerConsole console,
        ForgeSession existing, TeamSessionLinkKind kind, string teamDirectory, ForgeEventWriter events, ForgeCommandOptions options)
    {
        var moved = kind == TeamSessionLinkKind.Moved;
        if (moved)
        {
            existing.Document.PromotedTo = teamDirectory;
            existing.Save(DateTimeOffset.UtcNow);
        }

        events.SessionStarted(existing, resumed: true);
        events.Emit("team.reopened", new
        {
            slug = existing.Document.Slug,
            dir = existing.Directory,
            path = teamDirectory,
            state = ForgeEventWriter.Spell(existing.State),
            rebuilt = false,
        });
        events.SessionFinished(StatusWord(existing), 0);
        if (!options.Events)
        {
            var since = moved ? ", since moved here — it now points here" : "";
            await console.Output.WriteLineAsync(
                $"Session '{existing.Document.Slug}' promoted this folder{since}. Reopen it: orkeon forge resume {existing.Document.Slug}")
                .ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>The terminal's line for a rebuilt session: where it came from, what the brief is, and what to do next.</summary>
    private static string RebuiltSummary(string slug, string teamDirectory, bool briefRecorded, string? copyOf)
    {
        var copy = copyOf is null ? "" : $"This folder is a copy of '{copyOf}': it gets a session of its own. ";
        var brief = briefRecorded
            ? $" with the brief {ForgeTeamRecord.FileName} recorded."
            : $" — no brief recorded here ({ForgeTeamRecord.FileName}), so the brief was derived from the plan.";
        return copy
            + $"Session '{slug}' rebuilt from {Path.Combine(teamDirectory, ForgeYamlRenderer.CrewDirectoryName)}"
            + brief
            + $" Amend it: orkeon forge resume {slug} --edit --dry · try it: orkeon forge resume {slug}"
            + $" · keep it as it is: orkeon forge resume {slug} --adopt";
    }

    /// <summary>
    /// A reopen that could not produce a session: no session started, so the stream carries the
    /// error and closes on «failed» — the verdict is on the command, there is no session to judge.
    /// </summary>
    private static async Task<int> RefuseReopenAsync(IRunnerConsole console, ForgeEventWriter events, ForgeCommandOptions options, string detail)
    {
        events.Error(ForgeErrorCodes.TeamUnreadable, detail, recoverable: false, terminal: true);
        events.SessionFinished("failed", ExitError);
        if (!options.Events)
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {detail}").ConfigureAwait(false);
        return ExitError;
    }

    /// <summary>
    /// <c>forge schedule &lt;team-folder&gt; [--check]</c> and <c>forge unschedule &lt;team-folder&gt;</c>:
    /// the operating system runs the team, the CLI — which owns the artifacts —
    /// registers, checks and removes it (<see cref="ForgeScheduler"/>). Fully offline, no session:
    /// the stream carries the <c>warning</c>s, then either the folder's <c>schedule.state</c> —
    /// exit 0 — or an <c>error</c> with the command a person can run instead — exit 1.
    /// </summary>
    private static int Schedule(IRunnerConsole console, ForgeCommandOptions options, ForgeScheduleHost host)
    {
        var verb = options.UnscheduleDirectory is not null ? "unschedule" : "schedule";
        var teamDirectory = Path.GetFullPath(options.ScheduleDirectory ?? options.UnscheduleDirectory!);
        using var renderer = options.Events ? null : new ForgeTerminalRenderer(console.Output);
        var events = new ForgeEventWriter(renderer ?? console.Output);

        if (!Directory.Exists(teamDirectory))
        {
            events.Error(ForgeErrorCodes.TeamUnreadable, $"{verb} names no directory: '{teamDirectory}'.", recoverable: false, terminal: true);
            return ExitError;
        }

        var scheduler = new ForgeScheduler(host);
        ForgeScheduleOutcome outcome;
        if (options.UnscheduleDirectory is not null)
            outcome = scheduler.Remove(teamDirectory);
        else if (options.Check)
            outcome = scheduler.Check(teamDirectory);
        else
            outcome = scheduler.Install(teamDirectory);

        foreach (var (code, message) in outcome.Warnings)
            events.Warning(code, message);

        if (outcome.Failure is { } failure)
        {
            events.Error(failure.Code, failure.Message, recoverable: true, terminal: true, failure.Command);
            return ExitError;
        }

        events.ScheduleState(outcome.Report!);
        return 0;
    }

    /// <summary>
    /// <c>forge rename &lt;team-folder&gt; --name &lt;name&gt;</c>: the team folder, the
    /// session rule R links to it, every title and generated file and the schedule the operating
    /// system runs take the new name — all of it or nothing (<see cref="ForgeTeamRenamer"/>).
    /// Fully offline, no session started. The stream carries the <c>warning</c>s,
    /// <c>session.renamed</c> when the session's folder moved, <c>schedule.state</c> when the
    /// schedule was reinstalled, then <c>team.renamed</c> — exit 0 — or one <c>error</c> — exit 1,
    /// and everything as it was.
    /// </summary>
    private static int Rename(IRunnerConsole console, string workspace, ForgeCommandOptions options, ForgeScheduleHost host)
    {
        var teamDirectory = Path.GetFullPath(options.RenameDirectory!);
        using var renderer = options.Events ? null : new ForgeTerminalRenderer(console.Output);
        var events = new ForgeEventWriter(renderer ?? console.Output);

        var outcome = ForgeTeamRenamer.Rename(workspace, teamDirectory, options.TeamName!, host);
        if (outcome.Failure is { } failure)
        {
            events.Error(failure.Code, failure.Message, failure.Recoverable, terminal: true);
            return ExitError;
        }

        foreach (var (code, message) in outcome.Warnings)
            events.Warning(code, message);

        var renamed = outcome.Result!;
        if (renamed.Session is { } session)
            events.SessionRenamed(session.From, session.To, session.Directory, session.Suffixed);
        if (renamed.Schedule is { } schedule)
            events.ScheduleState(schedule);
        events.TeamRenamed(renamed.From, renamed.Directory, renamed.Name);
        return 0;
    }

    /// <summary>
    /// The protocol's word for where a session stands, for a command that refused to move it.
    /// «failed» is reserved for a session that actually broke; a session that is merely not
    /// where the command applies is still exactly as resumable as it was a moment ago.
    /// </summary>
    private static string StatusWord(ForgeSession session) => session.Status switch
    {
        ForgeSessionStatus.Ready => "ready",
        ForgeSessionStatus.Abandoned => "abandoned",
        ForgeSessionStatus.Promoted => "promoted",
        ForgeSessionStatus.Failed => "failed",
        _ => "paused",
    };

    /// <summary>
    /// <c>forge promote &lt;slug&gt; --to &lt;dir&gt; [--name &lt;team&gt;]</c> (SPEC §11): ships a
    /// Ready session as an ordinary folder. Fully offline — no host, no LLM. A failed write
    /// leaves the session Ready and retryable; only success moves it to Promoted, with the
    /// transition recorded in the history like any other.
    /// <para>
    /// The team's name, when given, titles the session, <c>FORGE.md</c> and <c>forge.json</c>;
    /// once the promotion is written the session folder follows the team folder's name
    /// (<see cref="ForgeSessionFolder"/>) — a move the disk refuses is a warning, and
    /// the command still succeeds: the promotion stands, the id links the two.
    /// </para>
    /// </summary>
    private static async Task<int> PromoteAsync(IRunnerConsole console, string workspace, ForgeCommandOptions options, ForgeScheduleHost? scheduleHost)
    {
        if (!ForgeSession.TryLoadBySlug(workspace, options.PromoteSlug!, out var session, out var loadError))
        {
            await console.ErrorOutput.WriteLineAsync($"orkeon forge: {loadError}").ConfigureAwait(false);
            return ExitError;
        }

        if (session!.Status != ForgeSessionStatus.Ready)
        {
            await console.ErrorOutput.WriteLineAsync(
                $"orkeon forge: session '{options.PromoteSlug}' is {session.Document.Status} — only a ready session can be promoted.")
                .ConfigureAwait(false);
            return ExitError;
        }

        using var renderer = options.Events ? null : new ForgeTerminalRenderer(console.Output);
        var events = new ForgeEventWriter(renderer ?? console.Output);
        events.SessionStarted(session, resumed: true);

        // The team's name titles the session before the folder is written, so FORGE.md and
        // forge.json carry it from their first line (D-02). In memory only until the promotion
        // succeeds: a refused one saves nothing, and the session keeps the title it had.
        if (options.TeamName is { } teamName)
            session.Document.Title = teamName;

        // Quietly: promotion is offline by design and needs the path only to reference it
        // from the launch scripts. Warning that no model is configured would be a false
        // alarm on a command that never talks to one — a missing settings file simply means
        // the generated launcher carries no --settings line.
        var settingsPath = RunnerSettings.ResolveSettingsPath(options.SettingsPath, workspace, null);
        ForgePromotionResult result;
        var now = DateTimeOffset.UtcNow;
        try
        {
            result = ForgePromoter.Promote(
                session,
                Path.GetFullPath(options.Destination!),
                options.Schedule,
                settingsPath,
                options.WithSettings,
                ForgePromoter.DetectPlatform(),
                now);

            session.AppendHistory(ForgeState.Ready, ForgeTrigger.Promote, ForgeState.Promoted, now);
            session.SetState(ForgeState.Promoted);
            session.SetStatus(ForgeSessionStatus.Promoted);
            session.Document.PromotedTo = result.Destination;
            session.Save(now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            events.Error(ForgeErrorCodes.PromoteFailed, ex.Message, recoverable: true, terminal: true);
            events.SessionFinished("ready", ExitError);
            return ExitError;
        }

        events.Emit("promoted", result.ScheduleDirectory is null
            ? new { path = result.Destination, launcher = result.Launcher, updated = result.Updated }
            : (object)new
            {
                path = result.Destination,
                launcher = result.Launcher,
                schedule = result.ScheduleDirectory,
                install = result.InstallCommand,
                updated = result.Updated,
            });

        // A re-adoption that drops the schedule touches no OS: the registration this
        // folder installed keeps running the team, and saying so is the promotion's whole part.
        if (options.Schedule is null
            && ForgeScheduler.StillInstalled(result.Destination, scheduleHost?.Adapter.Family ?? ForgePromoter.DetectPlatform()) is { } stillInstalled)
        {
            events.Warning(ForgeErrorCodes.ScheduleStillInstalled, stillInstalled);
        }

        // A run.cmd that launches nothing — the command is longer than cmd holds — is
        // said, and the promotion stands: run.sh is complete, and run.cmd says why each time it is
        // run. On stderr too when stdout carries the stream: a person reads stderr.
        if (result.WindowsLauncherTooLong is { } tooLong)
        {
            var warning = ForgePromoter.LauncherTooLongWarning(tooLong);
            events.Warning(ForgeErrorCodes.LauncherTooLong, warning);
            if (options.Events)
                await console.ErrorOutput.WriteLineAsync($"orkeon forge: {warning}").ConfigureAwait(false);
        }

        // The promotion is written: the session folder follows the team's (D-02). Outside the
        // guard above on purpose — nothing that happens from here may read as a failed
        // promotion: a move the disk refuses is a warning on the stream, and the command succeeds.
        ForgeSessionFolder.FollowTeam(session, result.Destination, events, now);
        events.SessionFinished("ready", 0);
        return 0;
    }

    /// <summary>
    /// A resume may raise the budget — that is the whole point of resuming a
    /// budget-exhausted session. Consumption always carries over: raising the ceiling
    /// never refunds what was spent.
    /// </summary>
    private static void RaiseBudget(ForgeSession session, ForgeCommandOptions options)
    {
        if (options.MaxIterations is null && options.MaxTokens is null && options.MaxSeconds is null)
            return;

        var current = session.Document.Budget;
        session.Document.Budget = new ForgeBudget
        {
            MaxIterations = options.MaxIterations ?? current.MaxIterations,
            MaxTokens = options.MaxTokens ?? current.MaxTokens,
            MaxWallSeconds = options.MaxSeconds ?? current.MaxWallSeconds,
            ConsumedIterations = current.ConsumedIterations,
            ConsumedTokens = current.ConsumedTokens,
            ConsumedPromptTokens = current.ConsumedPromptTokens,
            ConsumedCompletionTokens = current.ConsumedCompletionTokens,
            ConsumedEstimatedTokens = current.ConsumedEstimatedTokens,
            ConsumedWallSeconds = current.ConsumedWallSeconds,
        };

        if (session.Status == ForgeSessionStatus.BudgetExhausted)
            session.SetStatus(ForgeSessionStatus.Active);
    }

    /// <summary>
    /// Whether the esbuild binary resolves through the transpiler's own chain (config →
    /// env → bundled → repo-local → PATH) — the exact resolution `orkeon run` will use,
    /// not a parallel probe that could drift. The config step reads the same settings file
    /// the session's host will read.
    /// </summary>
    private static bool EsbuildAvailable(string workspace, ForgeCommandOptions options)
    {
        try
        {
            var settingsPath = RunnerSettings.ResolveSettingsPath(options.SettingsPath, workspace, null);
            using var transpiler = Orkeon.Scripting.Toolchain.EsbuildTranspiler.Create(
                RunnerSettings.ReadConfiguration(settingsPath));
            transpiler.ResolveBinary();
            return true;
        }
        catch (Orkeon.Scripting.Toolchain.EsbuildNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Prints the workspace's sessions, most recently touched first.</summary>
    private static async Task<int> ListAsync(IRunnerConsole console, string workspace)
    {
        var sessions = ForgeSession.List(workspace);
        if (sessions.Count == 0)
        {
            await console.Output.WriteLineAsync($"No forge session under {ForgeSession.RootFor(workspace)}.")
                .ConfigureAwait(false);
            return 0;
        }

        await console.Output.WriteLineAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"{"SLUG",-34} {"STATE",-10} {"STATUS",-16} {"FORMAT",-7} UPDATED")).ConfigureAwait(false);

        foreach (var session in sessions)
        {
            await console.Output.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"{session.Slug,-34} {SpellState(session.State),-10} {session.Status,-16} {session.Format,-7} {session.UpdatedAt}"))
                .ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>States print in the protocol's lowercase spelling; unknown strings pass through.</summary>
    private static string SpellState(string state) =>
        Enum.TryParse<ForgeState>(state, out var parsed) ? ForgeEventWriter.Spell(parsed) : state;

    /// <summary>
    /// Turns an exception into a line the reader can act on.
    /// <para>
    /// A bare <see cref="TimeoutException"/> carries the framework's default sentence — «The
    /// operation has timed out.» — which names nothing and suggests nothing. On this path it
    /// means the scripting engine's wall-clock ceiling ended an assistant turn, LLM latency
    /// included, so say which knob raises it.
    /// </para>
    /// </summary>
    private static string Explain(Exception exception) => exception switch
    {
        TimeoutException => "the assistant's turn ran past the scripting engine's time limit. "
            + "The session is saved — resume it, or raise "
            + "Orkeon:Scripting:Limits:ExecutionTimeout if the model is simply slow.",
        _ => exception.Message,
    };

}
