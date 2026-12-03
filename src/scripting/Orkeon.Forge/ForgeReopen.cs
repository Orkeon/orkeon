using Orkeon.Constants.FileSystem;
using Orkeon.Domain.FileSystem;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orkeon.Infrastructure.Configuration;
using Orkeon.Infrastructure.Serialization;

namespace Orkeon.Forge;

/// <summary>
/// <c>forge.json</c> — the machine-readable twin of <c>FORGE.md</c>, written by
/// <c>forge promote</c> next to the crew (FORGE-09). It carries what the crew files cannot:
/// the brief the team was built against, and the session's identity — its id above all, which
/// rule R reads to link the folder to its session. <c>forge reopen</c> reads it to
/// rebuild a faithful session; without it, the brief is derived from the plan. Nothing secret
/// goes in it — the folder is made to be shared.
/// </summary>
internal sealed record ForgeTeamRecord
{
    /// <summary>File name, next to <c>FORGE.md</c>.</summary>
    public const string FileName = "forge.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Contract version of the file.</summary>
    [JsonPropertyName("v")]
    public int Version { get; init; } = 1;

    /// <summary>
    /// The id of the session the folder is linked to: copied by the promotion,
    /// rewritten by a rebuild. Kept as the text the file holds — a record hand-edited into an
    /// id that does not parse stays readable, brief and all, and simply links to nothing.
    /// </summary>
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    /// <summary><see cref="Id"/>, parsed; null when absent or not an id.</summary>
    [JsonIgnore]
    public Guid? SessionId => Guid.TryParse(Id, out var id) ? id : null;

    /// <summary>Slug of the session the folder is linked to — a rebuild asks for the same one.</summary>
    [JsonPropertyName("slug")]
    public string? Slug { get; init; }

    /// <summary>Display name of the team, as the session titled it.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; init; }

    /// <summary>Render format of the promoted crew (<c>yaml</c> or <c>script</c>).</summary>
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    /// <summary>The crew's decision mode (#431): <c>none</c>, <c>optional</c> or <c>required</c>; null in an older record.</summary>
    [JsonPropertyName("crewDecision")]
    public string? CrewDecision { get; init; }

    /// <summary>When the folder was promoted (UTC, ISO-8601).</summary>
    [JsonPropertyName("promotedAt")]
    public string? PromotedAt { get; init; }

    /// <summary>The brief the team was built against, when the session held one.</summary>
    [JsonPropertyName("brief")]
    public ForgeBrief? Brief { get; init; }

    /// <summary>
    /// The use case the team was composed from, titled in the brief's language;
    /// a rebuilt session takes it back. Null for a team composed from nothing.
    /// </summary>
    [JsonPropertyName("reference")]
    public ForgeReferenceRecord? Reference { get; init; }

    /// <summary>
    /// The schedule the folder declares; null when it declares none. What
    /// <c>forge schedule</c> installed of it is this machine's, recorded beside the artifacts in
    /// <c>schedule/installed.json</c> — never here: the record travels with the folder.
    /// </summary>
    [JsonPropertyName("schedule")]
    public ForgeTeamSchedule? Schedule { get; init; }

    /// <summary>
    /// Writes the record into <paramref name="destination"/> (overwriting a previous promotion's).
    /// <paramref name="schedule"/> is the promotion's <c>--schedule</c>, the schedule the record
    /// declares. What a previous <c>forge schedule</c> installed is not this record's: it stays in
    /// <c>schedule/installed.json</c>, which a re-adoption keeps whatever it says, because the
    /// registration is still there — a re-adoption touches no operating system, and the names are
    /// the only way back to it (D-03).
    /// </summary>
    public static void Write(string destination, ForgeSession session, ForgeBrief? brief, DateTimeOffset now, ForgeSchedule? schedule = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(session);

        Save(session.Files, destination, new ForgeTeamRecord
        {
            Id = session.Document.Id?.ToString(),
            Slug = session.Document.Slug,
            Title = session.Document.Title,
            Format = session.Document.Format,
            CrewDecision = session.Document.CrewDecision,
            PromotedAt = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Brief = brief,
            Reference = session.Document.Reference,
            Schedule = ForgeTeamSchedule.Of(schedule?.Expression),
        });
    }

    /// <summary>
    /// Replaces the <c>schedule</c> block of <paramref name="teamDirectory"/>'s record, everything
    /// else kept; null removes it. A folder without a readable record gets one holding the block
    /// alone — and one without a record and without a block is left as it is.
    /// </summary>
    public static void SaveSchedule(string teamDirectory, ForgeTeamSchedule? schedule, ForgeFiles? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        files ??= ForgeFiles.Default;

        var recorded = TryRead(teamDirectory, files);
        if (recorded is null && schedule is null)
            return;

        Save(files, teamDirectory, (recorded ?? new ForgeTeamRecord()) with { Schedule = schedule });
    }

    /// <summary>
    /// Links <paramref name="teamDirectory"/> to the session a rebuild just gave it:
    /// the record takes that session's id and slug and keeps everything else the promotion
    /// recorded. A folder without a readable record gets one holding the session's identity
    /// alone — no brief, so a later rebuild still says its brief was derived, never recorded.
    /// </summary>
    public static void Relink(string teamDirectory, ForgeSession session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        ArgumentNullException.ThrowIfNull(session);

        var id = session.Document.Id?.ToString();
        Save(session.Files, teamDirectory, TryRead(teamDirectory, session.Files) is { } recorded
            ? recorded with { Id = id, Slug = session.Document.Slug }
            : new ForgeTeamRecord
            {
                Id = id,
                Slug = session.Document.Slug,
                Title = session.Document.Title,
                Format = session.Document.Format,
            });
    }

    /// <summary>
    /// Renames the team in <paramref name="teamDirectory"/>'s record: its title, and the
    /// slug of its session — the one it is linked to, or the one a rebuild will name after the
    /// team — everything else kept, the id above all. A folder without a readable record is left
    /// as it is: a rename invents no record.
    /// </summary>
    public static void Retitle(string teamDirectory, string title, string slug, ForgeFiles? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        files ??= ForgeFiles.Default;

        if (TryRead(teamDirectory, files) is { } recorded)
            Save(files, teamDirectory, recorded with { Title = title, Slug = slug });
    }

    /// <summary>
    /// The id of the session <paramref name="teamDirectory"/>'s record names — rule R's reader.
    /// Null when the folder, its record or the id is absent or unreadable; never a throw.
    /// </summary>
    public static Guid? ReadSessionId(string teamDirectory, ForgeFiles? files = null) => TryRead(teamDirectory, files)?.SessionId;

    private static void Save(ForgeFiles files, string teamDirectory, ForgeTeamRecord record) =>
        files.WriteAllText(Path.Combine(teamDirectory, FileName), JsonSerializer.Serialize(record, SerializerOptions));

    /// <summary>Reads the record of <paramref name="teamDirectory"/>; null when absent or unreadable — never fatal.</summary>
    public static ForgeTeamRecord? TryRead(string teamDirectory, ForgeFiles? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        files ??= ForgeFiles.Default;

        var path = Path.Combine(teamDirectory, FileName);
        try
        {
            if (!files.FileExists(path))
                return null;
            return JsonSerializer.Deserialize<ForgeTeamRecord>(files.ReadAllText(path), SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or FileAccessDeniedException)
        {
            return null;
        }
    }
}

/// <summary>
/// Reads a team's <c>crew/</c> back into the blueprint it describes — the inverse of
/// <see cref="ForgeBlueprintCompiler.Compile"/> + <see cref="ForgeYamlRenderer.Render"/>,
/// over the very DTOs the loader deserializes. Both layouts the loader accepts are read: the
/// per-entity one the forge renders (<c>config.yaml</c> + <c>agents/</c> + <c>tasks/</c>) and
/// the single-file one (<c>agents:</c>/<c>tasks:</c> inline). What the blueprint has no
/// field for — guardrails, per-agent LLM overrides, a hand-written <c>mounts:</c> — is not
/// carried, exactly as a re-render would not carry it; the caller says so.
/// </summary>
internal static class ForgeTeamReader
{
    /// <summary>The extensions a crew definition file may carry.</summary>
    private static readonly string[] YamlExtensions = [".yaml", ".yml"];

    /// <summary>
    /// Reads the plan under <paramref name="crewDirectory"/>. False with the reasons when
    /// the folder holds no readable YAML crew, or when what it holds is not a structurally
    /// valid plan (<see cref="ForgeBlueprint.Validate"/>) — the caller lists them, the user
    /// fixes the files. Never an exception for a malformed file.
    /// </summary>
    public static bool TryRead(
        string crewDirectory, out ForgeBlueprint? blueprint, out IReadOnlyList<string> errors, IReadOnlyCollection<string> existingPaths) =>
        TryRead(crewDirectory, out blueprint, out errors, existingPaths, out _);

    /// <summary>
    /// <see cref="TryRead(string, out ForgeBlueprint?, out IReadOnlyList{string}, IReadOnlyCollection{string})"/>, with
    /// the crew's decision mode (#431): the one its <c>decision:</c> block declares, else the one its plan implies
    /// (<see cref="ForgeCrewDecision.Derive"/>).
    /// </summary>
    public static bool TryRead(
        string crewDirectory, out ForgeBlueprint? blueprint, out IReadOnlyList<string> errors, IReadOnlyCollection<string> existingPaths,
        out string crewDecision) =>
        TryRead(crewDirectory, out blueprint, out errors, existingPaths, out crewDecision, out _);

    /// <summary>
    /// <see cref="TryRead(string, out ForgeBlueprint?, out IReadOnlyList{string}, IReadOnlyCollection{string}, out string)"/>,
    /// with whether the mode was derived (#431): true when the crew declares no mode and its plan makes it
    /// <see cref="ForgeCrewDecision.Required"/>, so the next render writes <c>mode: required</c>.
    /// </summary>
    public static bool TryRead(
        string crewDirectory, out ForgeBlueprint? blueprint, out IReadOnlyList<string> errors, IReadOnlyCollection<string> existingPaths,
        out string crewDecision, out bool crewDecisionDerived, ForgeFiles? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(crewDirectory);
        files ??= ForgeFiles.Default;
        blueprint = null;
        crewDecision = ForgeCrewDecision.None;
        crewDecisionDerived = false;

        if (!files.DirectoryExists(crewDirectory))
        {
            errors = [$"'{crewDirectory}' does not exist."];
            return false;
        }

        if (files.FileExists(Path.Combine(crewDirectory, ForgeScriptRenderer.ScriptFileName)))
        {
            errors =
            [
                $"'{crewDirectory}' holds a script crew ({ForgeScriptRenderer.ScriptFileName}), which cannot be read back into a plan"
                + " — only a YAML crew can be reopened.",
            ];
            return false;
        }

        var settingsPath = new[] { ConventionalNames.CrewSettingsFile, ConventionalNames.CrewSettingsFallbackFile }
            .Select(name => Path.Combine(crewDirectory, name))
            .FirstOrDefault(files.FileExists);
        if (settingsPath is null)
        {
            errors =
            [
                $"'{crewDirectory}' holds no {ConventionalNames.CrewSettingsFile}"
                + $" (nor {ConventionalNames.CrewSettingsFallbackFile}).",
            ];
            return false;
        }

        var serializer = new YamlDotNetSerializer();
        var problems = new List<string>();
        var crew = Read<CrewYamlConfig>(files, serializer, settingsPath, problems) ?? new CrewYamlConfig();

        // Inline entries first (single-file layout), then one file per entity; an entity
        // spelled in both places keeps the inline one. An agents: in a folder's settings is refused by the loader.
        var fileOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var agents = ReadEntities(files, serializer, crewDirectory, "agents", crew.Agents, problems, fileOf);
        var tasks = ReadEntities(files, serializer, crewDirectory, "tasks", crew.Tasks, problems, fileOf);

        if (problems.Count > 0)
        {
            errors = problems;
            return false;
        }

        var candidate = ToBlueprint(crew, crewDirectory, agents, tasks);

        // A crew promoted before the hand-off rule still reopens: the rule is enforced at the next validation. The binary
        // deliverable rule is not skipped: the error names the file to fix (#392).
        // The crew's decision mode (#431): the one its settings declare, else the one its plan implies.
        var declared = crew.Decision?.Mode is { } mode && ForgeCrewDecision.IsKnown(mode) ? mode : null;
        var declaresMode = declared is not null;
        crewDecision = declared is not null
            ? ForgeCrewDecision.Normalize(declared)
            : ForgeCrewDecision.Derive(candidate);
        var structural = candidate.Validate(existingPaths, enforceHandOffs: false, crewDecision: crewDecision);
        if (structural.Count > 0)
        {
            errors = [.. structural.Select(error => $"{OriginOf(error, fileOf, Path.GetFileName(settingsPath))}: {error}")];
            return false;
        }

        blueprint = candidate;
        crewDecisionDerived = !declaresMode && crewDecision == ForgeCrewDecision.Required;
        errors = [];
        return true;
    }

    private static ForgeBlueprint ToBlueprint(
        CrewYamlConfig crew, string crewDirectory, Dictionary<string, AgentYamlConfig> agents, Dictionary<string, TaskYamlConfig> tasks)
        => new()
        {
            Crew = new ForgeBlueprintCrew
            {
                Name = crew.Name ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(crewDirectory) ?? crewDirectory)),
                Goal = crew.Goal,
                Process = crew.Process,
                Verbose = crew.Verbose,
                Memory = crew.Memory,
            },
            Agents = agents.Select(pair => new ForgeBlueprintAgent
            {
                Key = pair.Key,
                Role = pair.Value.Role,
                Goal = pair.Value.Goal,
                Backstory = pair.Value.Backstory,
                Tools = pair.Value.Tools is { Count: > 0 } tools ? [.. tools] : null,
                AllowDelegation = pair.Value.AllowDelegation,
                MaxIterations = pair.Value.MaxIter,
            }).ToList(),
            Tasks = tasks.Select(pair => new ForgeBlueprintTask
            {
                Key = pair.Key,
                Description = pair.Value.Description,
                ExpectedOutput = pair.Value.ExpectedOutput,
                Agent = pair.Value.Agent,
                Dependencies = pair.Value.Dependencies is { Count: > 0 } deps ? [.. deps] : null,
                Deliverable = pair.Value.Deliverable?.Path,
                Tools = pair.Value.Tools is { Count: > 0 } taskTools ? [.. taskTools] : null,
                Decision = pair.Value.Decision is { } decision ? ForgeBlueprintDecisions.FromYaml(decision) : null,
                When = pair.Value.When is { Count: > 0 } when ? ForgeBlueprintDecisions.FromYaml(when) : null,
            }).ToList(),
            Manager = crew.ManagerAgent,
            Rationale = "Plan read back from the team's crew files: what they describe, not what an assistant proposed.",
        };

    /// <summary>The entities of one kind: the inline ones first, then one file per entity; an entity spelled in both places keeps the inline one.</summary>
    private static Dictionary<string, T> ReadEntities<T>(
        ForgeFiles files, YamlDotNetSerializer serializer, string crewDirectory, string folder, IEnumerable<KeyValuePair<string, T>>? inline,
        List<string> problems, Dictionary<string, string> fileOf)
        where T : class
    {
        var entities = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var (key, entity) in inline ?? [])
            entities[key] = entity;
        foreach (var (key, path) in EntityFiles(files, Path.Combine(crewDirectory, folder)))
        {
            if (!entities.ContainsKey(key) && Read<T>(files, serializer, path, problems) is { } entity)
            {
                entities[key] = entity;
                fileOf[$"{folder}/{key}"] = $"{folder}/{Path.GetFileName(path)}";
            }
        }

        return entities;
    }

    /// <summary>The file an entity error comes from: its own file for an entity read from one, else the settings file.</summary>
    private static string OriginOf(string error, Dictionary<string, string> fileOf, string settingsFile)
    {
        var match = EntityError.Match(error);
        return match.Success && fileOf.TryGetValue($"{match.Groups[1].Value}/{match.Groups[2].Value}", out var file)
            ? file
            : settingsFile;
    }

    private static readonly System.Text.RegularExpressions.Regex EntityError =
        new(@"^(tasks|agents)\[\d+\] \('([^']*)'\)", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The entity files of <paramref name="directory"/>, key = file stem, in a stable order.</summary>
    private static IEnumerable<(string Key, string Path)> EntityFiles(ForgeFiles forgeFiles, string directory)
    {
        if (!forgeFiles.DirectoryExists(directory))
            yield break;

        var files = forgeFiles.EnumerateFiles(directory)
            .Where(path => YamlExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal)
            .ThenBy(path => path, StringComparer.Ordinal);

        foreach (var path in files)
            yield return (Path.GetFileNameWithoutExtension(path), path);
    }

    /// <summary>One YAML file as <typeparamref name="T"/>; a malformed one becomes a problem line, never a throw.</summary>
    private static T? Read<T>(ForgeFiles files, YamlDotNetSerializer serializer, string path, List<string> problems)
        where T : class
    {
        try
        {
            var text = files.ReadAllText(path);
            return string.IsNullOrWhiteSpace(text) ? null : serializer.Deserialize<T>(text);
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or InvalidOperationException or IOException
                                       or UnauthorizedAccessException or FileAccessDeniedException)
        {
            problems.Add($"'{path}' could not be read as a crew file: {ex.Message}");
            return null;
        }
    }
}

/// <summary>Where the rebuilt session's brief came from — said on the wire and in the terminal.</summary>
internal enum ForgeBriefSource
{
    /// <summary>The brief recorded by the promotion (<c>forge.json</c>), verbatim.</summary>
    Recorded,

    /// <summary>No record: a minimal brief derived from the plan itself.</summary>
    Derived,
}

/// <summary>
/// What a rebuild produced: the session, where its brief came from, and whether its crew decision mode was derived from the plan
/// because the crew declares none (#431).
/// </summary>
internal sealed record ForgeRebuildResult(ForgeSession Session, ForgeBriefSource BriefSource, bool CrewDecisionDerived = false);

/// <summary>
/// Rebuilds a forge session from a promoted team folder (FORGE-09): the plan read back from
/// <c>crew/</c>, the brief from <c>forge.json</c> when the promotion left one, derived from
/// the plan otherwise; the crew copied as it is, so what the session tries is what the folder
/// runs. The session lands at the dry pause — Test, Active, nothing run — with
/// <c>promotedTo</c> pointing back at the folder, and the folder's <c>forge.json</c> carrying
/// the new session's id, so the next reopen finds it and a later promotion
/// updates the folder in place.
/// </summary>
internal static class ForgeSessionRebuilder
{
    /// <summary>
    /// Rebuilds a session for <paramref name="teamDirectory"/> under <paramref name="workspace"/>.
    /// Throws <see cref="InvalidOperationException"/> with the reasons when the folder holds no
    /// plan the forge can read — the command maps it to exit 1.
    /// </summary>
    /// <param name="workspace">The workspace the session is created under.</param>
    /// <param name="teamDirectory">The team folder to rebuild a session for.</param>
    /// <param name="now">The instant stamped on the session.</param>
    /// <param name="isCopy">
    /// Whether rule R found the folder to be a copy: its record names its original's session,
    /// which still holds that slug, so the new session is named after the copy's own folder.
    /// </param>
    /// <param name="files">The file system the folder is read and the session written through; the machine's when null.</param>
    public static ForgeRebuildResult Rebuild(
        string workspace, string teamDirectory, DateTimeOffset now, bool isCopy = false, ForgeFiles? files = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(teamDirectory);
        files ??= ForgeFiles.Default;

        var crewDirectory = Path.Combine(teamDirectory, ForgeYamlRenderer.CrewDirectoryName);
        var record = ForgeTeamRecord.TryRead(teamDirectory, files);
        if (!ForgeTeamReader.TryRead(
                crewDirectory, out var blueprint, out var errors, ForgeFolders.ExistingPaths(record?.Brief?.Folders),
                out var crewDecision, out var crewDecisionDerived, files))
        {
            throw new InvalidOperationException(
                $"'{teamDirectory}' holds no crew the forge can read back into a plan:"
                + string.Concat(errors.Select(error => $"\n  - {error}")));
        }

        var briefSource = record?.Brief is { } recorded && recorded.Validate().Count == 0
            ? ForgeBriefSource.Recorded
            : ForgeBriefSource.Derived;
        var brief = briefSource == ForgeBriefSource.Recorded ? record!.Brief! : DeriveBrief(blueprint!);

        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(teamDirectory));
        var session = ForgeSession.Create(
            workspace,
            requestedSlug: !isCopy && record?.Slug is { Length: > 0 } slug ? slug : folderName,
            format: ForgeSession.FormatYaml,
            now: now,
            crewDecision: crewDecision,
            files: files);

        // Verbatim, not re-rendered: a hand edit in the folder is what the team runs today,
        // and the trial must try that. The first amendment re-renders from the plan — and
        // loses what the plan has no field for, as every amendment always did.
        ForgePromoter.CopyDirectory(crewDirectory, Path.Combine(session.Directory, ForgeYamlRenderer.CrewDirectoryName), files);

        session.SaveArtifact(ForgeSession.BriefFileName, brief);
        session.SaveArtifact(ForgeSession.BlueprintFileName, blueprint!);
        // The team's folders, confirmed already: the ones its record's brief lists,
        // else what its plan addresses — the list the trial, the re-adoption and a client share.
        session.SaveArtifact(ForgeFolders.FileName, new ForgeFolderList { Folders = ForgeFolders.Of(session), Filled = true });
        session.Document.Title = record?.Title is { Length: > 0 } title ? title : blueprint!.Crew?.Name;
        // The use case the team was composed from: a reopen keeps it, like a resume.
        session.Document.Reference = record?.Reference;
        session.Document.PromotedTo = ForgeFiles.FullPath(teamDirectory);
        session.AppendHistory(ForgeState.Brief, ForgeTrigger.Rebuilt, ForgeState.Test, now);
        session.SetState(ForgeState.Test);
        session.SetStatus(ForgeSessionStatus.Active);
        session.Save(now);

        // The folder takes the new session's id — a copy's rewritten (D-05), a gone session's
        // replaced, a record written where there was none — so the next reopen finds this
        // session rather than rebuilding another. Last, once the session is whole: a record
        // naming a half-built session would be found, and resumed.
        try
        {
            ForgeTeamRecord.Relink(teamDirectory, session);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessDeniedException)
        {
            // A session no folder names would be rebuilt again at every reopen; none is left
            // behind instead, and the refusal is the command's to report.
            session.DeleteQuietly();
            throw;
        }

        return new ForgeRebuildResult(session, briefSource, crewDecisionDerived);
    }

    /// <summary>
    /// The smallest brief the cycle accepts, from the plan alone: the crew's goal, one
    /// blocking criterion on it, one advisory criterion per task with an expected output.
    /// The diagnosis judges against these — coarse, but honest about where they come from.
    /// </summary>
    private static ForgeBrief DeriveBrief(ForgeBlueprint blueprint)
    {
        var acceptance = new List<ForgeAcceptanceCriterion>
        {
            new()
            {
                Id = "A1",
                Statement = $"The crew accomplishes its goal: {blueprint.Crew?.Goal}",
                Kind = "must",
            },
        };

        var index = 2;
        foreach (var task in blueprint.Tasks ?? [])
        {
            if (string.IsNullOrWhiteSpace(task.ExpectedOutput))
                continue;

            acceptance.Add(new ForgeAcceptanceCriterion
            {
                Id = string.Create(CultureInfo.InvariantCulture, $"A{index++}"),
                Statement = $"Task '{task.Key}' delivers: {task.ExpectedOutput}",
                Kind = "should",
            });
        }

        var lastOutput = (blueprint.Tasks ?? []).LastOrDefault(task => !string.IsNullOrWhiteSpace(task.ExpectedOutput));
        return new ForgeBrief
        {
            Goal = blueprint.Crew?.Goal,
            Context = "Brief derived from the team's crew files by `forge reopen`: no interview recorded this team's need.",
            ExpectedOutput = lastOutput is null ? null : new ForgeExpectedOutput { Description = lastOutput.ExpectedOutput },
            Acceptance = acceptance,
        };
    }
}
