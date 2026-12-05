using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orkeon.Constants.FileSystem;
using Orkeon.Domain.FileSystem;
using Orkeon.Forge;

namespace Orkeon.Forge.UseCases;

/// <summary>What one export wrote: the answer <see cref="UseCaseExporter.Export(UseCaseCatalog, UseCase, string, string)"/> gives its host.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed record UseCaseExport
{
    /// <summary>The use case written.</summary>
    public required UseCase UseCase { get; init; }

    /// <summary>The team folder, absolute.</summary>
    public required string Destination { get; init; }

    /// <summary>The team's name: the title in <see cref="Language"/>, else the id.</summary>
    public required string Name { get; init; }

    /// <summary>The language the name and the description were read in.</summary>
    public required string Language { get; init; }

    /// <summary>
    /// Every file written, relative to the folder with forward slashes, in writing order: the
    /// crew first, the sample data, the sidecar last.
    /// </summary>
    public required IReadOnlyList<string> Files { get; init; }

    /// <summary>The folders created empty for a mount to land in, relative: <c>output</c>.</summary>
    public required IReadOnlyList<string> Folders { get; init; }
}

/// <summary>
/// An export the gallery's rules refuse before a byte is written (#526): an id the catalogue does not know
/// (<see cref="UseCaseErrorCodes.UnknownId"/>), a reference-only use case
/// (<see cref="UseCaseErrorCodes.NotImportable"/>), or a destination that is a file or a folder holding something
/// (<see cref="UseCaseErrorCodes.DestinationNotEmpty"/>). The message is the sentence said to the user. The library
/// throws it with that code alone; one built by a conventional constructor (the exception conventions) carries
/// <see cref="UseCaseErrorCodes.Failed"/>, the code of an export that failed, not of a refusal (#536 point 6).
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public sealed class UseCaseExportRefusedException : InvalidOperationException
{
    /// <summary>
    /// Creates the refusal with <see cref="UseCaseErrorCodes.Failed"/> as its code. The three conventional constructors
    /// exist for the exception conventions only: every refusal of the gallery names its own code
    /// (<see cref="UseCaseExportRefusedException(string, string)"/>).
    /// </summary>
    public UseCaseExportRefusedException()
    {
        Code = UseCaseErrorCodes.Failed;
    }

    /// <summary>Creates the refusal with <see cref="UseCaseErrorCodes.Failed"/> as its code.</summary>
    /// <param name="message">The sentence said to the user.</param>
    public UseCaseExportRefusedException(string message)
        : base(message)
    {
        Code = UseCaseErrorCodes.Failed;
    }

    /// <summary>Creates the refusal with <see cref="UseCaseErrorCodes.Failed"/> as its code.</summary>
    /// <param name="message">The sentence said to the user.</param>
    /// <param name="innerException">The cause.</param>
    public UseCaseExportRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = UseCaseErrorCodes.Failed;
    }

    /// <summary>Creates the refusal under <paramref name="code"/>.</summary>
    /// <param name="code">One of <see cref="UseCaseErrorCodes"/>.</param>
    /// <param name="message">The sentence said to the user.</param>
    public UseCaseExportRefusedException(string code, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    /// <summary>The error code, one of <see cref="UseCaseErrorCodes"/>.</summary>
    public string Code { get; }
}

/// <summary>
/// Writes one use case as a team folder — the shape of a promoted team, less
/// what only a workshop session can say. <c>crew/</c> holds the example's crew file byte for
/// byte; <c>data/</c> its sample data; a folder stands behind each team-relative mount of the
/// manifest (<c>output/</c> for every crew that writes files); and <c>team.json</c> names
/// the team, describes it and records those mounts the way a team sidecar records its own
/// (<c>./data:/data:ro</c>). No <c>forge.json</c> and no launchers: no session made this team,
/// and <c>forge reopen</c> rebuilds one from <c>crew/</c> the first time the team is modified.
/// Only the manifest's mounts are recorded — an input folder the manifest does not declare is
/// not invented here.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ForgeDiagnostics.Experimental, UrlFormat = ForgeDiagnostics.ExperimentalUrl)]
public static class UseCaseExporter
{
    /// <summary>The team folder's sub-folder holding the crew — the layout <c>forge promote</c> writes.</summary>
    public const string CrewDirectoryName = ForgeYamlRenderer.CrewDirectoryName;

    /// <summary>The sample data's folder, in an example and in its team alike.</summary>
    public const string DataDirectoryName = "data";

    /// <summary>What a team-relative physical segment starts with — the sidecar convention.</summary>
    public const string RelativePrefix = "./";

    private static readonly JsonSerializerOptions SidecarOptions = new()
    {
        WriteIndented = true,
        // A local file people open, never HTML: a title keeps its accents and its characters.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The crew file's name under <c>crew/</c>: <c>config.yaml</c>, the settings file of a YAML
    /// crew directory — or the scripting convention for a script crew.
    /// </summary>
    public static string TeamCrewFileName(UseCase useCase)
    {
        ArgumentNullException.ThrowIfNull(useCase);
        return useCase.Format == UseCase.ScriptFormat ? ForgeScriptRenderer.ScriptFileName : ConventionalNames.CrewSettingsFile;
    }

    /// <summary>
    /// Refuses a reference-only use case (<see cref="UseCaseErrorCodes.NotImportable"/>): it stays searchable and
    /// readable, never exported. <see cref="Export(UseCaseCatalog, UseCase, string, string)"/> checks it first; a caller
    /// may check it before it has a destination.
    /// </summary>
    /// <exception cref="UseCaseExportRefusedException">The use case is reference only.</exception>
    public static void EnsureExportable(UseCase useCase)
    {
        ArgumentNullException.ThrowIfNull(useCase);
        if (!useCase.Importable)
        {
            throw new UseCaseExportRefusedException(UseCaseErrorCodes.NotImportable,
                $"'{useCase.Id}' is reference only: its crew depends on files the catalogue does not carry, so it cannot be exported as a team"
                + " — it stays searchable and readable.");
        }
    }

    /// <summary>
    /// Writes the use case <paramref name="useCase"/> names into <paramref name="destination"/> — absolute, and a folder
    /// that does not exist yet or is empty — on the machine's own disk. Only <paramref name="useCase"/>'s
    /// <see cref="UseCase.Id"/> is read: the export decides and copies from <paramref name="catalog"/>'s own sheet of that
    /// id, whatever else the record says — one from another load of the same manifest, or read back from JSON, exports the
    /// same; one a <c>with</c> made importable is still refused. Refused with a <see cref="UseCaseExportRefusedException"/>
    /// before anything is created: an id the catalogue does not know (<see cref="UseCaseErrorCodes.UnknownId"/>), a
    /// reference-only use case, a file or a folder that holds something. Whatever stops the export halfway, it takes back
    /// what it wrote, then lets the error through unchanged: no half team is left to be imported. The take-back is best
    /// effort — its own failure is never reported in place of the export's.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is relative, or an argument is empty.</exception>
    /// <exception cref="UseCaseExportRefusedException">The gallery's rules refuse the export; nothing was written.</exception>
    /// <exception cref="IOException">The disk failed halfway — full, or a file held by another process; what was written
    /// is taken back.</exception>
    /// <exception cref="UnauthorizedAccessException">The process may not write there; what was written is taken back.</exception>
    /// <exception cref="InvalidOperationException">A file the sheet names is missing from the catalogue's files; what was
    /// written is taken back.</exception>
    public static UseCaseExport Export(UseCaseCatalog catalog, UseCase useCase, string destination, string language) =>
        Export(catalog, useCase, destination, language, ForgeFiles.Default);

    /// <summary>
    /// <see cref="Export(UseCaseCatalog, UseCase, string, string)"/> through <paramref name="fileSystem"/>: the host's
    /// own roots, <paramref name="destination"/> a host path it maps. A destination outside every mount it gives is
    /// refused with a <see cref="FileAccessDeniedException"/>, nothing written.
    /// <para>
    /// The promises hold only as far as <paramref name="fileSystem"/> lets them. It must grant, on the destination, Read
    /// (and list every entry: a scope that hides unreadable entries makes a folder that holds something look empty),
    /// Write and Create to export, and Delete to take a failed export back — without Delete, a half team stays behind,
    /// and the export's own error is still the one thrown.
    /// </para>
    /// </summary>
    /// <exception cref="FileAccessDeniedException"><paramref name="fileSystem"/> does not map the destination, or refuses
    /// a right the export needs; what was written is taken back as far as Delete is granted.</exception>
    /// <exception cref="UseCaseExportRefusedException">The gallery's rules refuse the export; nothing was written.</exception>
    public static UseCaseExport Export(
        UseCaseCatalog catalog, UseCase useCase, string destination, string language, IFileSystemService fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        return Export(catalog, useCase, destination, language, new ForgeFiles(fileSystem));
    }

    private static UseCaseExport Export(UseCaseCatalog catalog, UseCase useCase, string destination, string language, ForgeFiles forgeFiles)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(useCase);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        if (!Path.IsPathFullyQualified(destination))
            throw new ArgumentException($"'{destination}' is relative: an export needs an absolute destination.", nameof(destination));

        var sheet = OwnSheet(catalog, useCase.Id);
        EnsureExportable(sheet);
        if (DestinationRefusal(forgeFiles, destination) is { } refusal)
            throw new UseCaseExportRefusedException(UseCaseErrorCodes.DestinationNotEmpty, refusal);

        var existed = forgeFiles.DirectoryExists(destination);
        try
        {
            return Write(forgeFiles, catalog, sheet, destination, language);
        }
        catch
        {
            // Any failure, whatever its type - a host file system may throw its own: no half team stays.
            TakeBack(forgeFiles, destination, existed);
            throw;
        }
    }

    /// <summary>
    /// The catalogue's own sheet of <paramref name="id"/> — what the export decides and copies from, never the caller's
    /// record (#531): an unknown id is refused before anything is created.
    /// </summary>
    private static UseCase OwnSheet(UseCaseCatalog catalog, string? id) =>
        !string.IsNullOrWhiteSpace(id) && catalog.TryGet(id, out var sheet)
            ? sheet
            : throw new UseCaseExportRefusedException(UnknownUseCase.Code, UnknownUseCase.Message(id ?? string.Empty));

    private static UseCaseExport Write(ForgeFiles forgeFiles, UseCaseCatalog catalog, UseCase useCase, string destination, string language)
    {
        forgeFiles.CreateDirectory(destination);
        var files = new List<string>();

        // The crew as the example has it — its bytes, never a re-serialization.
        var crewFile = $"{CrewDirectoryName}/{TeamCrewFileName(useCase)}";
        Copy(forgeFiles, catalog, useCase.Id, useCase.CrewFileName, Path.Combine(destination, CrewDirectoryName, TeamCrewFileName(useCase)));
        files.Add(crewFile);

        foreach (var dataPath in catalog.FilesOf(useCase.Id).Select(file => file.Path).Where(IsData))
        {
            Copy(forgeFiles, catalog, useCase.Id, dataPath, Path.Combine([destination, .. dataPath.Split('/')]));
            files.Add(dataPath);
        }

        // A mount whose folder is missing is fatal when the runner builds its host: the folder
        // behind every team-relative mount exists before the first launch.
        var folders = new List<string>();
        foreach (var folder in useCase.Mounts.Select(TeamFolderOf).OfType<string>())
        {
            var path = Path.Combine([destination, .. folder.Split('/')]);
            if (forgeFiles.DirectoryExists(path))
                continue;

            forgeFiles.CreateDirectory(path);
            folders.Add(folder);
        }

        var name = useCase.TitleIn(language) is { Length: > 0 } title ? title : useCase.Id;
        var description = useCase.ProblemIn(language);
        var sidecar = new Sidecar(
            name,
            description.Length > 0 ? description : null,
            useCase.Mounts.Count > 0 ? useCase.Mounts : null);
        forgeFiles.WriteAllText(
            Path.Combine(destination, ConventionalNames.TeamSidecarFile),
            JsonSerializer.Serialize(sidecar, SidecarOptions));
        files.Add(ConventionalNames.TeamSidecarFile);

        return new UseCaseExport
        {
            UseCase = useCase,
            Destination = destination,
            Name = name,
            Language = language,
            Files = files,
            Folders = folders,
        };
    }

    /// <summary>
    /// The folder a team-relative mount names — <c>data</c> for <c>./data:/data:ro</c> — or null
    /// for anything else: an absolute or unreadable entry, and a <c>./</c> segment that would
    /// leave the team (<c>./../x</c>) or names no folder. A client reading the sidecar applies the same rule.
    /// </summary>
    internal static string? TeamFolderOf(string mount)
    {
        if (FileSystemMount.TryGetBasePath(mount) is not { } physical
            || !physical.StartsWith(RelativePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var folder = physical[RelativePrefix.Length..].Replace('\\', '/');
        return folder.Length > 0
            && !Path.IsPathRooted(folder)
            && folder.Split('/').All(segment => segment.Length > 0 && segment is not ("." or ".."))
            ? folder
            : null;
    }

    /// <summary>Why a destination cannot take an export: a file, or a folder that holds something. Null when it can.</summary>
    private static string? DestinationRefusal(ForgeFiles files, string destination)
    {
        if (files.FileExists(destination))
            return $"'{destination}' is a file — export into a folder that does not exist yet, or an empty one.";
        if (files.DirectoryExists(destination) && files.EnumerateEntries(destination).Any())
            return $"'{destination}' is not empty — export into a folder that does not exist yet, or an empty one: an export never merges.";
        return null;
    }

    private static bool IsData(string path) =>
        path.StartsWith(DataDirectoryName + "/", StringComparison.Ordinal);

    private static void Copy(ForgeFiles files, UseCaseCatalog catalog, string id, string source, string target)
    {
        files.CreateDirectory(Path.GetDirectoryName(target)!);
        using var input = catalog.OpenFile(id, source);

        // Streamed, as 1.5.0 did: a large data file is never held whole in memory.
        using var output = files.Service.OpenWriteStreamAsync(files.Virtual(target)).ConfigureAwait(false).GetAwaiter().GetResult();
        input.CopyTo(output);
    }

    /// <summary>
    /// Undoes a failed export: the folder it created goes, and a folder that was there — empty,
    /// by the caller's check — is emptied again. Best effort: the first error is the one reported.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification =
        "Best effort under the export's own failure, which is rethrown: an error of the take-back must not replace it.")]
    private static void TakeBack(ForgeFiles files, string destination, bool existed)
    {
        try
        {
            if (!files.DirectoryExists(destination))
                return;

            if (!existed)
            {
                files.DeleteDirectory(destination, recursive: true);
                return;
            }

            foreach (var directory in files.EnumerateDirectories(destination))
                files.DeleteDirectory(directory, recursive: true);
            foreach (var file in files.EnumerateFiles(destination))
                files.DeleteFile(file);
        }
        catch (Exception)
        {
            // The export's own failure is what the user needs to read, not this one.
        }
    }

    /// <summary>
    /// <c>team.json</c>, under the names the team sidecar's readers expect: those readers live
    /// outside Orkeon and share no type with this library, so the shape is pinned by a golden test.
    /// </summary>
    private sealed record Sidecar(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("mounts")] IReadOnlyList<string>? Mounts);
}
