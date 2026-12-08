using System.Globalization;
using Orkeon.Forge;
using Orkeon.Hosting;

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

    /// <summary>Dispatches <c>forge</c> subcommands to the forge library (#526).</summary>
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

        var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
        {
            Workspace = workspace,
            EngineHosts = new CliForgeEngineHostFactory(console, options.SettingsPath, workspace),
            OperatingSystem = scheduleHost is null ? null : ForgeOperatingSystem.Of(scheduleHost),
        });

        if (options.List)
            return await ListAsync(console, workshop).ConfigureAwait(false);

        if (options.Rephrase)
            return await ForgeRephraseVerb.RunAsync(console, workshop, options).ConfigureAwait(false);

        // Disposing the renderer never touches the console output — it only wraps it.
        using var renderer = options.Events ? null : new ForgeTerminalRenderer(console.Output);
        var notices = new ConsoleNotices(console.ErrorOutput);
        var conversation = new ForgeConversation
        {
            Events = new JsonLinesForgeEventSink(renderer ?? console.Output),
            User = options.Events ? new JsonLinesUserChannel(console.Input) : new TerminalUserChannel(console.Input, console.Output),
            Notices = notices,
            Terminal = options.Events ? null : console.Output,
        };

        ForgeOutcome outcome;
        if (options.PromoteSlug is not null)
        {
            outcome = await workshop.PromoteAsync(
                new ForgePromoteRequest
                {
                    Slug = options.PromoteSlug,
                    Destination = Path.GetFullPath(options.Destination!),
                    TeamName = options.TeamName,
                    Schedule = options.Schedule,
                    WithSettings = options.WithSettings,
                },
                conversation).ConfigureAwait(false);
            await SayRefusalAsync(console, options, notices, outcome).ConfigureAwait(false);
        }
        else if (options.ScheduleDirectory is not null || options.UnscheduleDirectory is not null)
        {
            var action = options.UnscheduleDirectory is not null ? ForgeScheduleAction.Remove
                : options.Check ? ForgeScheduleAction.Check
                : ForgeScheduleAction.Install;
            outcome = await workshop.ScheduleAsync(
                Path.GetFullPath(options.ScheduleDirectory ?? options.UnscheduleDirectory!), action, conversation).ConfigureAwait(false);
            await SayRefusalAsync(console, options, notices, outcome).ConfigureAwait(false);
        }
        else if (options.RenameDirectory is not null)
        {
            outcome = await workshop.RenameAsync(Path.GetFullPath(options.RenameDirectory), options.TeamName!, conversation)
                .ConfigureAwait(false);
            await SayRefusalAsync(console, options, notices, outcome).ConfigureAwait(false);
        }
        else if (options.ReopenDirectory is not null)
        {
            outcome = await workshop.ReopenAsync(Path.GetFullPath(options.ReopenDirectory), conversation).ConfigureAwait(false);
            await SayRefusalAsync(console, options, notices, outcome).ConfigureAwait(false);
        }
        else
        {
            // `--read` is made absolute here, outside the library's guard: a path the system cannot spell (an embedded
            // NUL) is the unexpected error it was in 1.5.0, exit 2, never an unhandled exception (#533).
            ForgeComposeRequest request;
            try
            {
                request = ComposeRequestOf(options);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                await console.ErrorOutput.WriteLineAsync($"orkeon forge: {ex.Message}").ConfigureAwait(false);
                return ForgeOutcome.ExitFailed;
            }

            outcome = await workshop.ComposeAsync(request, conversation).ConfigureAwait(false);
            await SayRefusalAsync(console, options, notices, outcome).ConfigureAwait(false);
            await UseCases.UnknownUseCaseHint.AfterComposeAsync(console.ErrorOutput, request, outcome).ConfigureAwait(false);
        }

        return outcome.ExitCode;
    }

    /// <summary>The cycle the command line asks for, its paths resolved against the working directory.</summary>
    private static ForgeComposeRequest ComposeRequestOf(ForgeCommandOptions options) => new()
    {
        Need = options.Need,
        ResumeSlug = options.ResumeSlug,
        Adopt = options.Adopt,
        Edit = options.Edit,
        Dry = options.Dry,
        Auto = options.Auto,
        Format = options.Format,
        CrewDecision = options.CrewDecision,
        NoDecision = options.NoDecision,
        Language = options.Language,
        Reference = options.Reference,
        ReadDirectory = options.ReadDirectory is { } read ? Path.GetFullPath(read) : null,
        PackDirectory = options.PackDirectory,
        MaxIterations = options.MaxIterations,
        MaxTokens = options.MaxTokens,
        MaxSeconds = options.MaxSeconds,
    };

    /// <summary>Prints the workspace's sessions, most recently touched first.</summary>
    private static async Task<int> ListAsync(IRunnerConsole console, ForgeWorkshop workshop)
    {
        var sessions = workshop.ListSessions();
        if (sessions.Count == 0)
        {
            await console.Output.WriteLineAsync($"No forge session under {workshop.SessionsDirectory}.")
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
                $"{session.Slug,-34} {session.State,-10} {session.Status,-16} {session.Format,-7} {session.UpdatedAt}"))
                .ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// The refusal's sentence on stderr under <c>--events</c>, as 1.5.0 wrote it (#526): the library streams these
    /// refusals as an <c>error</c> event alone, and a script or a client reading stderr would no longer see them. Only
    /// the refusals 1.5.0 said as a notice whatever the output (<see cref="ForgeOutcome.SaidOutsideTheStream"/>: an
    /// unknown or corrupt session, a request it cannot act on, no LLM, no esbuild...), once - not when a notice already
    /// said it - and never on a terminal, where the refusal is the notice already.
    /// </summary>
    private static async Task SayRefusalAsync(
        IRunnerConsole console, ForgeCommandOptions options, ConsoleNotices notices, ForgeOutcome outcome)
    {
        if (!options.Events
            || outcome.ExitCode != ForgeOutcome.ExitRefused
            || !outcome.SaidOutsideTheStream
            || outcome.Message is not { Length: > 0 } message
            || notices.HasSaid(message))
        {
            return;
        }

        await console.ErrorOutput.WriteLineAsync($"{Prefix}{message}").ConfigureAwait(false);
    }

    private const string Prefix = "orkeon forge: ";

    /// <summary>The forge's notices on stderr, each one line under the verb's prefix.</summary>
    private sealed class ConsoleNotices(TextWriter errorOutput) : IForgeNotices
    {
        private readonly List<string> _said = [];

        public void Notice(string message)
        {
            lock (_said)
                _said.Add(message);
            errorOutput.WriteLine($"{Prefix}{message}");
        }

        /// <summary>
        /// Whether a notice already said <paramref name="message"/> - as it is, or followed by its code, as the
        /// decision and budget refusals say it.
        /// </summary>
        public bool HasSaid(string message)
        {
            lock (_said)
                return _said.Exists(said => said.StartsWith(message, StringComparison.Ordinal));
        }
    }
}
