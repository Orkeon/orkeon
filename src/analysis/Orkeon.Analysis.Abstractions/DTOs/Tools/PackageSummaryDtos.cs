using System.Collections.Immutable;
using Orkeon.Domain.Attributes;

namespace Orkeon.Analysis.Abstractions.DTOs.Tools;

public sealed record PackageSummaryRequest
{
    [FieldSchema(Description = "FQN of the package (an entry of codebase_map at L1_Package).", IsRequired = true)]
    public string Fqn { get; init; } = "";

    [FieldSchema(Description = "Return the public exports of the package.", IsRequired = false, Default = true)]
    public bool IncludePublicExports { get; init; } = true;

    [FieldSchema(Description = "Return the packages this one depends on.", IsRequired = false, Default = true)]
    public bool IncludeDependencies { get; init; } = true;

    [FieldSchema(Description = "Also return external_dependencies: the import targets that resolve to no indexed module, as dependency_graph names them (ext::dotnet::…; for TypeScript ext::npm:: and the module specifier as written, a sibling workspace package imported by name included). Not package ids: for those, include_declared.", IsRequired = false, Default = false)]
    public bool IncludeExternal { get; init; }

    [FieldSchema(Description = "Also return declared_dependencies: the packages the manifest declares (PackageReference of a csproj, dependency groups of a package.json), name and version as written. Read from the file, never resolved or fetched; MSBuild is not evaluated (no Condition, no imported file).", IsRequired = false, Default = false)]
    public bool IncludeDeclared { get; init; }

    [FieldSchema(Description = "Most exports returned, at least 1 (default 50); truncated says when more exist.", IsRequired = false, Default = 50)]
    public int MaxExports { get; init; } = 50;
}

public sealed record PackageSummaryResponse
{
    public required string Fqn { get; init; }
    public string? Name { get; init; }

    /// <summary>True when a list below was cut at <c>max_items</c>.</summary>
    public bool Truncated { get; init; }

    public int FileCount { get; init; }
    public int SymbolCount { get; init; }
    public ImmutableArray<string> EntryPoints { get; init; } = [];
    public ImmutableArray<string> PublicExports { get; init; } = [];
    /// <summary>The indexed packages this one imports from. An import no indexed package holds is not here.</summary>
    public ImmutableArray<string> Dependencies { get; init; } = [];

    /// <summary>
    /// With <c>include_external</c>: the import targets of the package's modules that resolve to no indexed module,
    /// by their <c>ext::</c> FQN as <c>dependency_graph</c> names them. Not package ids: for TypeScript the name is
    /// the module specifier as written (<c>ext::npm::lodash/fp</c>, <c>ext::npm::node:fs</c>), which in a workspace
    /// includes a sibling package imported by name. Package ids and versions are in <see cref="DeclaredDependencies"/>.
    /// </summary>
    public ImmutableArray<string> ExternalDependencies { get; init; } = [];

    /// <summary>
    /// With <c>include_declared</c>: what the manifest declares. For a csproj, in the order the items are written; for
    /// a <c>package.json</c>, group by group in the fixed order <c>dependencies</c>, <c>devDependencies</c>,
    /// <c>peerDependencies</c>, <c>optionalDependencies</c>, each in the order the file writes it.
    /// </summary>
    public ImmutableArray<PackageDeclaredDependency> DeclaredDependencies { get; init; } = [];

    /// <summary>
    /// With <c>include_declared</c>: why <c>declared_dependencies</c> is empty when no manifest was read (absent,
    /// refused by the mounts, unreadable, malformed), or why versions are missing when the
    /// <c>Directory.Packages.props</c> found could not be read. Names virtual paths only.
    /// </summary>
    public string? DeclaredNote { get; init; }

    public string? SummaryShort { get; init; }
}

/// <summary>One package a manifest declares (#501).</summary>
public sealed record PackageDeclaredDependency
{
    /// <summary>The name as the manifest writes it (a package id, an npm name).</summary>
    public required string Name { get; init; }

    /// <summary>The version or range as written; for a csproj without one, the one <c>Directory.Packages.props</c> gives. Null when none is given.</summary>
    public string? Version { get; init; }

    /// <summary>For a <c>package.json</c>, the group that declares it (<c>dependencies</c>, <c>devDependencies</c>, <c>peerDependencies</c>, <c>optionalDependencies</c>).</summary>
    public string? Group { get; init; }

    /// <summary>
    /// The FQN of the indexed package of that name in the manifest's own ecosystem: for a csproj, the csproj package
    /// of that name ignoring case; for a <c>package.json</c>, the npm package whose own <c>package.json</c> declares
    /// that exact <c>name</c> (the index names an npm package after its folder, not after that name). Null when no
    /// indexed package matches, and null as well when two or more do: an ambiguous name is never resolved to one of
    /// them picked by order.
    /// </summary>
    public string? Fqn { get; init; }
}
