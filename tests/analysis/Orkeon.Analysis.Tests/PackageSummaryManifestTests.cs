using Orkeon.Analysis.Abstractions;
using Orkeon.Analysis.Abstractions.DTOs.Tools;
using Orkeon.Analysis.Abstractions.Interfaces;
using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Analysis.Adapters;
using Orkeon.Analysis.Core;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Tools.Analysis;

namespace Orkeon.Analysis.Tests;

/// <summary>
/// #501: <c>package_summary</c> over a tree the real indexer built: the marker it records, the manifest path the tool
/// reads and the <c>ext::</c> names of the import edges line up with what <c>include_declared</c> and
/// <c>include_external</c> return.
/// </summary>
public class PackageSummaryManifestTests
{
    private const string Root = TestFixtures.TestVirtualRoot;

    private static async Task<(PackageSummaryResponse Response, IReadOnlyDictionary<string, RaggableNode> Packages)> SummarizeAsync(
        string dir, ILanguageAdapter adapter, string packagePath)
    {
        var fs = TestFixtures.CreateFs(dir);
        var builder = new RaggableTreeBuilder(adapter, fs);
        var result = await builder.BuildAsync(Root, new IndexCodebaseRequest { RootPath = Root }, CancellationToken.None);
        var store = new InMemoryRaggableStore(result.Tree, new FakeFileSystemService());
        var packages = result.Tree.Nodes
            .Where(n => n.Level == NodeLevel.L1_Package)
            .ToDictionary(n => n.VirtualFilePath, StringComparer.Ordinal);
        using var tool = new PackageSummaryTool(store, fs);
        var response = await tool.ExecuteTypedForTest(
            new PackageSummaryRequest { Fqn = packages[packagePath].Fqn, IncludeDeclared = true, IncludeExternal = true },
            CancellationToken.None);
        return (response, packages);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task A_csproj_reads_its_references_with_the_central_versions_and_its_external_usings()
    {
        var dir = await TestFixtures.WriteDirectoryAsync([
            ("Directory.Packages.props", "<Project><ItemGroup><PackageVersion Include=\"Newtonsoft.Json\" Version=\"13.0.3\" /></ItemGroup></Project>"),
            ("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"),
            ("Lib/Alpha.cs", "namespace Demo.Core;\npublic class Alpha { }\n"),
            ("App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="newtonsoft.json" />
                    <PackageReference Include="lib" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """),
            ("App/Program.cs", "using Newtonsoft.Json;\nusing Demo.Core;\nnamespace Demo.App;\npublic class Program { public Alpha Make() => JsonConvert.DeserializeObject<Alpha>(\"{}\"); }\n"),
        ]);
        try
        {
            var (app, packages) = await SummarizeAsync(dir, new CSharpAdapter(), $"{Root}/App");

            Assert.Equal("csproj", packages[$"{Root}/App"].Tags["marker"]);
            Assert.Null(app.DeclaredNote);
            Assert.Equal(
                [
                    new PackageDeclaredDependency { Name = "newtonsoft.json", Version = "13.0.3" },
                    new PackageDeclaredDependency { Name = "lib", Version = "1.0.0", Fqn = packages[$"{Root}/Lib"].Fqn },
                ],
                app.DeclaredDependencies);
            Assert.Equal([packages[$"{Root}/Lib"].Fqn], app.Dependencies);
            Assert.Contains(app.ExternalDependencies, e => e.StartsWith("ext::dotnet::Newtonsoft.Json", StringComparison.Ordinal));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task An_npm_workspace_matches_a_scoped_sibling_by_its_manifest_name_and_lists_it_as_an_external_import()
    {
        var dir = await TestFixtures.WriteDirectoryAsync([
            ("packages/core/package.json", """{ "name": "@acme/core" }"""),
            ("packages/core/index.ts", "export function core(): number { return 1; }\n"),
            ("packages/react/package.json", """{ "name": "react-shim" }"""),
            ("packages/react/index.ts", "export function shim(): number { return 2; }\n"),
            ("packages/web/package.json", """
                { "name": "@acme/web", "dependencies": { "@acme/core": "workspace:*", "react": "^19.0.0" } }
                """),
            ("packages/web/index.ts", "import { core } from \"@acme/core\";\nimport React from \"react\";\nexport function web(): number { return core(); }\n"),
        ]);
        try
        {
            var (web, packages) = await SummarizeAsync(dir, new TypeScriptAdapter(), $"{Root}/packages/web");

            Assert.Equal("npm", packages[$"{Root}/packages/web"].Tags["marker"]);
            // The index names an npm package after its folder, not after the name its package.json declares.
            Assert.Equal("core", packages[$"{Root}/packages/core"].Name);
            Assert.Null(web.DeclaredNote);
            Assert.Equal(
                [
                    new PackageDeclaredDependency { Name = "@acme/core", Version = "workspace:*", Group = "dependencies", Fqn = packages[$"{Root}/packages/core"].Fqn },
                    new PackageDeclaredDependency { Name = "react", Version = "^19.0.0", Group = "dependencies" },
                ],
                web.DeclaredDependencies);
            // A sibling imported by name resolves to no file: it is an external import target, not an indexed dependency.
            Assert.Equal(["ext::npm::@acme/core", "ext::npm::react"], web.ExternalDependencies);
            Assert.Empty(web.Dependencies);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
