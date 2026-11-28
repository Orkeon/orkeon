using Orkeon.Analysis.Abstractions;
using Orkeon.Analysis.Abstractions.DTOs.Tools;

namespace Orkeon.Tools.Analysis.Tests;

public class PackageSummaryToolTests
{
    private static readonly string[] ModulePaths =
        ["/src/a/Program.cs", "/src/a/main.go", "/src/a/__main__.py", "/src/a/DomainEvent.cs", "/src/a/Bm25Index.cs", "/src/a/MainWindow.g.cs"];

    [Fact]
    public void Has_stable_tool_contract()
    {
        using var tool = new PackageSummaryTool(TestGraph.Store([], []));
        Assert.Equal("package_summary", tool.Name);
        Assert.False(string.IsNullOrWhiteSpace(tool.Description));
    }

    [Fact]
    public async Task Throws_fqn_not_found_for_unknown_package()
    {
        using var tool = new PackageSummaryTool(TestGraph.Store([], []));

        await Assert.ThrowsAsync<FqnNotFoundException>(() =>
            tool.ExecuteTypedForTest(
                new PackageSummaryRequest { Fqn = "root::missing" },
                CancellationToken.None));
    }

    [Fact]
    public async Task Summarizes_package_file_and_symbol_counts_with_exports()
    {
        var pkg = TestGraph.Package("root::a", "/src/a");
        var module = TestGraph.Module("/src/a/index.ts", parentId: pkg.Id);
        var symbol = TestGraph.Symbol(
            "root::a::Service", "/src/a/index.ts",
            kind: UniversalNodeKind.Class, parentId: module.Id);
        TestGraph.Link(pkg, module);
        TestGraph.Link(module, symbol);
        var store = TestGraph.Store([pkg, module, symbol], []);
        using var tool = new PackageSummaryTool(store);

        var resp = await tool.ExecuteTypedForTest(
            new PackageSummaryRequest { Fqn = "root::a", IncludePublicExports = true },
            CancellationToken.None);

        Assert.Equal("root::a", resp.Fqn);
        Assert.Equal(1, resp.FileCount);
        Assert.Equal(1, resp.SymbolCount);
        Assert.Contains("root::a::Service", resp.PublicExports);
        Assert.Contains("/src/a/index.ts", resp.EntryPoints);
    }

    [Fact]
    public async Task Omits_exports_and_dependencies_when_not_requested()
    {
        var pkg = TestGraph.Package("root::a", "/src/a");
        var module = TestGraph.Module("/src/a/util.ts", parentId: pkg.Id);
        TestGraph.Link(pkg, module);
        var store = TestGraph.Store([pkg, module], []);
        using var tool = new PackageSummaryTool(store);

        var resp = await tool.ExecuteTypedForTest(
            new PackageSummaryRequest
            {
                Fqn = "root::a",
                IncludePublicExports = false,
                IncludeDependencies = false,
            },
            CancellationToken.None);

        Assert.Empty(resp.PublicExports);
        Assert.Empty(resp.Dependencies);
    }

    [Fact]
    public async Task Reports_the_packages_its_modules_import()
    {
        var pkgA = TestGraph.Package("root::a", "/src/a");
        var pkgB = TestGraph.Package("root::b", "/src/b");
        var a1 = TestGraph.Module("/src/a/one.ts", parentId: pkgA.Id);
        var a2 = TestGraph.Module("/src/a/two.ts", parentId: pkgA.Id);
        var b1 = TestGraph.Module("/src/b/one.ts", parentId: pkgB.Id);
        var external = TestGraph.Module("ext::lodash", language: "external");
        TestGraph.Link(pkgA, a1, a2);
        TestGraph.Link(pkgB, b1);
        var store = TestGraph.Store(
            [pkgA, pkgB, a1, a2, b1, external],
            [
                TestGraph.Edge(a1, b1, EdgeKind.Imports),
                TestGraph.Edge(a2, b1, EdgeKind.Imports),
                TestGraph.Edge(a1, a2, EdgeKind.Imports),
                TestGraph.Edge(a2, external, EdgeKind.Imports),
            ]);
        using var tool = new PackageSummaryTool(store);

        var resp = await tool.ExecuteTypedForTest(
            new PackageSummaryRequest
            {
                Fqn = "root::a",
                IncludePublicExports = false,
                IncludeDependencies = true,
            },
            CancellationToken.None);

        Assert.Equal(["root::b"], resp.Dependencies);
    }

    // #501: an import no indexed package holds is returned apart, on demand, by its ext:: FQN.
    private static (PackageSummaryTool Tool, Orkeon.Analysis.Abstractions.Models.RaggableNode Package) WithExternalImports()
    {
        var pkgA = TestGraph.Package("root::a", "/src/a");
        var pkgB = TestGraph.Package("root::b", "/src/b");
        var a1 = TestGraph.Module("/src/a/one.ts", parentId: pkgA.Id);
        var b1 = TestGraph.Module("/src/b/one.ts", parentId: pkgB.Id);
        var lodash = TestGraph.Module("ext::npm::lodash", language: "external");
        var react = TestGraph.Module("ext::npm::react", language: "external");
        TestGraph.Link(pkgA, a1);
        TestGraph.Link(pkgB, b1);
        var store = TestGraph.Store(
            [pkgA, pkgB, a1, b1, lodash, react],
            [
                TestGraph.Edge(a1, b1, EdgeKind.Imports),
                TestGraph.Edge(a1, react, EdgeKind.Imports),
                TestGraph.Edge(a1, lodash, EdgeKind.Imports),
            ]);
        return (new PackageSummaryTool(store), pkgA);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Leaves_external_imports_out_unless_asked()
    {
        var (tool, _) = WithExternalImports();
        using (tool)
        {
            var resp = await tool.ExecuteTypedForTest(new PackageSummaryRequest { Fqn = "root::a" }, CancellationToken.None);

            Assert.Equal(["root::b"], resp.Dependencies);
            Assert.Empty(resp.ExternalDependencies);
            Assert.Empty(resp.DeclaredDependencies);
            Assert.Null(resp.DeclaredNote);
        }
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Returns_external_imports_apart_when_include_external()
    {
        var (tool, _) = WithExternalImports();
        using (tool)
        {
            var resp = await tool.ExecuteTypedForTest(
                new PackageSummaryRequest { Fqn = "root::a", IncludeExternal = true, IncludeDependencies = false },
                CancellationToken.None);

            Assert.Empty(resp.Dependencies);
            Assert.Equal(["ext::npm::lodash", "ext::npm::react"], resp.ExternalDependencies);
        }
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public void Says_in_its_description_that_dependencies_are_indexed_packages_only()
    {
        using var tool = new PackageSummaryTool(TestGraph.Store([], []));

        Assert.Contains("indexed packages only", tool.Description, StringComparison.Ordinal);
        Assert.Contains("include_external", tool.Description, StringComparison.Ordinal);
        Assert.Contains("include_declared", tool.Description, StringComparison.Ordinal);
        // #501 review: external names are import targets as dependency_graph names them, not package ids.
        Assert.Contains("no indexed module", tool.Description, StringComparison.Ordinal);
        Assert.Contains("module specifier", tool.Description, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Returns_what_the_manifest_declares_with_the_fqn_of_an_indexed_package()
    {
        var app = TestGraph.Package("root::App", "/src/App");
        app.TagsMutable["marker"] = "csproj";
        var shared = TestGraph.Package("root::Shared.Kit", "/src/Shared.Kit");
        shared.TagsMutable["marker"] = "csproj";
        var files = new Orkeon.Tests.Shared.FileSystem.FakeFileSystemService()
            .AddFile("/src/App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="Shared.Kit" Version="2.1.0" />
                    <PackageReference Include="Newtonsoft.Json" />
                  </ItemGroup>
                </Project>
                """)
            .AddFile("/src/Directory.Packages.props", """
                <Project><ItemGroup><PackageVersion Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>
                """);
        using var tool = new PackageSummaryTool(TestGraph.Store([app, shared], []), files);

        var resp = await tool.ExecuteTypedForTest(
            new PackageSummaryRequest { Fqn = "root::App", IncludeDeclared = true }, CancellationToken.None);

        Assert.Null(resp.DeclaredNote);
        Assert.Equal(
            [
                new PackageDeclaredDependency { Name = "Shared.Kit", Version = "2.1.0", Fqn = "root::Shared.Kit" },
                new PackageDeclaredDependency { Name = "Newtonsoft.Json", Version = "13.0.3" },
            ],
            resp.DeclaredDependencies);
    }

    private static Orkeon.Analysis.Abstractions.Models.RaggableNode Marked(string fqn, string directory, string marker)
    {
        var package = TestGraph.Package(fqn, directory);
        package.TagsMutable["marker"] = marker;
        return package;
    }

    private static async Task<PackageSummaryResponse> DeclaredAsync(
        Orkeon.Tests.Shared.FileSystem.FakeFileSystemService files, string fqn, params Orkeon.Analysis.Abstractions.Models.RaggableNode[] packages)
    {
        using var tool = new PackageSummaryTool(TestGraph.Store(packages, []), files);
        return await tool.ExecuteTypedForTest(
            new PackageSummaryRequest { Fqn = fqn, IncludeDeclared = true, IncludeDependencies = false, IncludePublicExports = false },
            CancellationToken.None);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Matches_a_csproj_dependency_ignoring_case_among_csproj_packages_only()
    {
        var files = new Orkeon.Tests.Shared.FileSystem.FakeFileSystemService().AddFile("/src/App/App.csproj", """
            <Project><ItemGroup>
              <PackageReference Include="shared.kit" Version="1.0.0" />
              <PackageReference Include="utils" Version="1.0.0" />
            </ItemGroup></Project>
            """);

        var resp = await DeclaredAsync(files, "root::App",
            Marked("root::App", "/src/App", "csproj"),
            Marked("root::Shared.Kit", "/src/Shared.Kit", "csproj"),
            Marked("root::web::utils", "/src/web/utils", "npm"));

        Assert.Equal(
            [
                new PackageDeclaredDependency { Name = "shared.kit", Version = "1.0.0", Fqn = "root::Shared.Kit" },
                new PackageDeclaredDependency { Name = "utils", Version = "1.0.0" },
            ],
            resp.DeclaredDependencies);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Matches_an_npm_dependency_by_the_name_the_package_json_declares_not_by_its_folder()
    {
        var files = new Orkeon.Tests.Shared.FileSystem.FakeFileSystemService()
            .AddFile("/src/packages/web/package.json", """
                { "name": "@acme/web", "dependencies": { "@acme/core": "workspace:*", "react": "^19.0.0", "Utils": "1.0.0" } }
                """)
            .AddFile("/src/packages/core/package.json", """{ "name": "@acme/core" }""")
            .AddFile("/src/packages/react/package.json", """{ "name": "react-shim" }""")
            .AddFile("/src/Utils/Utils.csproj", "<Project />");

        var resp = await DeclaredAsync(files, "root::web",
            Marked("root::web", "/src/packages/web", "npm"),
            Marked("root::core", "/src/packages/core", "npm"),
            Marked("root::react", "/src/packages/react", "npm"),
            Marked("root::Utils", "/src/Utils", "csproj"));

        Assert.Equal(
            [
                new PackageDeclaredDependency { Name = "@acme/core", Version = "workspace:*", Group = "dependencies", Fqn = "root::core" },
                new PackageDeclaredDependency { Name = "react", Version = "^19.0.0", Group = "dependencies" },
                new PackageDeclaredDependency { Name = "Utils", Version = "1.0.0", Group = "dependencies" },
            ],
            resp.DeclaredDependencies);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Leaves_the_fqn_out_when_two_indexed_packages_answer_to_the_name()
    {
        var files = new Orkeon.Tests.Shared.FileSystem.FakeFileSystemService().AddFile("/src/App/App.csproj", """
            <Project><ItemGroup><PackageReference Include="Kit" Version="1.0.0" /></ItemGroup></Project>
            """);

        var resp = await DeclaredAsync(files, "root::App",
            Marked("root::App", "/src/App", "csproj"),
            Marked("root::one::Kit", "/src/one/Kit", "csproj"),
            Marked("root::two::kit", "/src/two/kit", "csproj"));

        Assert.Equal([new PackageDeclaredDependency { Name = "Kit", Version = "1.0.0" }], resp.DeclaredDependencies);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Says_why_nothing_is_declared_when_built_without_a_file_system()
    {
        var app = TestGraph.Package("root::App", "/src/App");
        app.TagsMutable["marker"] = "csproj";
        using var tool = new PackageSummaryTool(TestGraph.Store([app], []));

        var resp = await tool.ExecuteTypedForTest(
            new PackageSummaryRequest { Fqn = "root::App", IncludeDeclared = true }, CancellationToken.None);

        Assert.Empty(resp.DeclaredDependencies);
        Assert.Contains("no file system", resp.DeclaredNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reports_only_modules_named_after_an_entry_point_as_entry_points()
    {
        var pkg = TestGraph.Package("root::a", "/src/a");
        var modules = ModulePaths.Select(path => TestGraph.Module(path, parentId: pkg.Id)).ToArray();
        TestGraph.Link(pkg, modules);
        var store = TestGraph.Store([pkg, .. modules], []);
        using var tool = new PackageSummaryTool(store);

        var resp = await tool.ExecuteTypedForTest(
            new PackageSummaryRequest { Fqn = "root::a", IncludePublicExports = false, IncludeDependencies = false },
            CancellationToken.None);

        Assert.Equal(["/src/a/Program.cs", "/src/a/__main__.py", "/src/a/main.go"], resp.EntryPoints.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ShouldRefuseMaxExportsBelowOne_WhenValidated(int value)
    {
        using var tool = new PackageSummaryTool(TestGraph.Store([], []));

        var error = tool.ValidateTypedForTest(new PackageSummaryRequest { Fqn = "root::a" } with { MaxExports = value });

        Assert.Equal($"max_exports must be at least 1 (got {value}); omit it for the default of 50", error);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void ShouldAcceptMaxExportsFromOne_WhenValidated(int value)
    {
        using var tool = new PackageSummaryTool(TestGraph.Store([], []));

        var error = tool.ValidateTypedForTest(new PackageSummaryRequest { Fqn = "root::a" } with { MaxExports = value });

        Assert.Null(error);
    }
}
