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
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Returns_what_the_manifest_declares_with_the_fqn_of_an_indexed_package()
    {
        var app = TestGraph.Package("root::App", "/src/App");
        app.TagsMutable["marker"] = "csproj";
        var shared = TestGraph.Package("root::Shared.Kit", "/src/Shared.Kit");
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
