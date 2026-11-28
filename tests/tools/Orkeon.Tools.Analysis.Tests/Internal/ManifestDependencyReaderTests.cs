using Orkeon.Analysis.Abstractions.DTOs.Tools;
using Orkeon.Analysis.Abstractions.Models;
using Orkeon.Domain.FileSystem;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Tools.Analysis.Internal;

namespace Orkeon.Tools.Analysis.Tests.Internal;

/// <summary>#501: what a csproj or a package.json declares, read as written through the file system service.</summary>
public sealed class ManifestDependencyReaderTests
{
    private static RaggableNode Package(string name, string directory, string? marker)
    {
        var package = TestGraph.Package("root::" + name, directory);
        if (marker is not null) package.TagsMutable["marker"] = marker;
        return package;
    }

    private static Task<DeclaredManifest> ReadAsync(RaggableNode package, FakeFileSystemService files)
        => ManifestDependencyReader.ReadAsync(package, files.TryReadAllTextAsync, TestContext.Current.CancellationToken);

    private static PackageDeclaredDependency Dep(string name, string? version = null, string? group = null)
        => new() { Name = name, Version = version, Group = group };

    [Fact]
    public async Task Reads_the_package_references_of_a_csproj_in_the_order_written()
    {
        var files = new FakeFileSystemService().AddFile("/src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Zeta" Version="1.0.0" />
                <PackageReference Include="Alpha">
                  <Version>[2.0,3.0)</Version>
                </PackageReference>
                <ProjectReference Include="..\Lib\Lib.csproj" />
                <PackageReference Update="Ignored" Version="9" />
              </ItemGroup>
            </Project>
            """);

        var read = await ReadAsync(Package("App", "/src/App", "csproj"), files);

        Assert.Null(read.Note);
        Assert.Equal([Dep("Zeta", "1.0.0"), Dep("Alpha", "[2.0,3.0)")], read.Dependencies);
    }

    [Fact]
    public async Task Takes_a_missing_version_from_the_nearest_central_file_above_the_project()
    {
        var files = new FakeFileSystemService()
            .AddFile("/src/apps/App/App.csproj", """
                <Project><ItemGroup>
                  <PackageReference Include="Central" />
                  <PackageReference Include="Overridden" VersionOverride="5.0.0" />
                  <PackageReference Include="Unpinned" />
                </ItemGroup></Project>
                """)
            .AddFile("/src/apps/Directory.Packages.props", """
                <Project><ItemGroup>
                  <PackageVersion Include="central" Version="1.2.3" />
                  <PackageVersion Include="Overridden" Version="4.0.0" />
                </ItemGroup></Project>
                """)
            .AddFile("/src/Directory.Packages.props", """
                <Project><ItemGroup><PackageVersion Include="Unpinned" Version="0.0.1" /></ItemGroup></Project>
                """);

        var read = await ReadAsync(Package("App", "/src/apps/App", "csproj"), files);

        Assert.Equal([Dep("Central", "1.2.3"), Dep("Overridden", "5.0.0"), Dep("Unpinned")], read.Dependencies);
    }

    [Fact]
    public async Task Reads_the_dependency_groups_of_a_package_json()
    {
        var files = new FakeFileSystemService().AddFile("/src/web/package.json", """
            {
              "name": "web",
              "dependencies": { "react": "^19.0.0", "@scope/kit": "workspace:*" },
              "devDependencies": { "typescript": "~7.0.0" },
              "peerDependencies": { "react-dom": ">=18" },
              "optionalDependencies": { "fsevents": "2.3.3" }
            }
            """);

        var read = await ReadAsync(Package("web", "/src/web", "npm"), files);

        Assert.Null(read.Note);
        Assert.Equal(
            [
                Dep("react", "^19.0.0", "dependencies"),
                Dep("@scope/kit", "workspace:*", "dependencies"),
                Dep("typescript", "~7.0.0", "devDependencies"),
                Dep("react-dom", ">=18", "peerDependencies"),
                Dep("fsevents", "2.3.3", "optionalDependencies"),
            ],
            read.Dependencies);
    }

    [Theory]
    [InlineData("csproj", "/src/App/App.csproj", "<Project><ItemGroup>", "not well-formed XML")]
    [InlineData("npm", "/src/App/package.json", "{ \"dependencies\": ", "not well-formed JSON")]
    [InlineData("npm", "/src/App/package.json", "[]", "not a JSON object")]
    public async Task Says_why_when_the_manifest_cannot_be_parsed(string marker, string path, string content, string expected)
    {
        var files = new FakeFileSystemService().AddFile(path, content);

        var read = await ReadAsync(Package("App", "/src/App", marker), files);

        Assert.Empty(read.Dependencies);
        Assert.Contains(expected, read.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("csproj", "manifest /src/App/App.csproj was not found")]
    [InlineData("npm", "manifest /src/App/package.json was not found")]
    [InlineData("cargo", "manifest kind 'cargo' is not read")]
    [InlineData(null, "recorded no manifest")]
    public async Task Says_why_when_no_manifest_is_read(string? marker, string expected)
    {
        var read = await ReadAsync(Package("App", "/src/App", marker), new FakeFileSystemService());

        Assert.Empty(read.Dependencies);
        Assert.Contains(expected, read.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Says_the_manifest_is_not_readable_when_the_mounts_refuse_it()
    {
        Task<string?> Refuse(string path, CancellationToken ct) => throw new FileAccessDeniedException(path, "outside the mounts");

        var read = await ManifestDependencyReader.ReadAsync(Package("App", "/src/App", "npm"), Refuse, TestContext.Current.CancellationToken);

        Assert.Empty(read.Dependencies);
        Assert.Contains("not readable under the mounts", read.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("unauthorized")]
    [Trait("BR", "ISSUE-501")]
    public async Task Says_the_manifest_could_not_be_read_when_the_read_fails(string failure)
    {
        Task<string?> Fail(string path, CancellationToken ct) => failure == "io"
            ? throw new IOException("/physical/secret/App.csproj is locked")
            : throw new UnauthorizedAccessException("/physical/secret/App.csproj");

        foreach (var marker in new[] { "csproj", "npm" })
        {
            var read = await ManifestDependencyReader.ReadAsync(Package("App", "/src/App", marker), Fail, TestContext.Current.CancellationToken);

            Assert.Empty(read.Dependencies);
            Assert.Contains("could not be read", read.Note, StringComparison.Ordinal);
            Assert.DoesNotContain("/physical", read.Note, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Lets_a_cancellation_through()
    {
        Task<string?> Cancelled(string path, CancellationToken ct) => throw new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => ManifestDependencyReader.ReadAsync(Package("App", "/src/App", "csproj"), Cancelled, TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Keeps_the_references_and_says_so_when_the_central_file_cannot_be_read()
    {
        var files = new FakeFileSystemService().AddFile("/src/App/App.csproj", """
            <Project><ItemGroup><PackageReference Include="Central" /></ItemGroup></Project>
            """);
        Task<string?> Read(string path, CancellationToken ct) => path.EndsWith("Directory.Packages.props", StringComparison.Ordinal)
            ? throw new IOException("/physical/Directory.Packages.props")
            : files.TryReadAllTextAsync(path, ct);

        var read = await ManifestDependencyReader.ReadAsync(Package("App", "/src/App", "csproj"), Read, TestContext.Current.CancellationToken);

        Assert.Equal([Dep("Central")], read.Dependencies);
        Assert.Contains("could not be read", read.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("/physical", read.Note, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Reads_an_include_list_as_several_items()
    {
        var files = new FakeFileSystemService()
            .AddFile("/src/App/App.csproj", """
                <Project><ItemGroup>
                  <PackageReference Include=" Alpha ; Beta;;" />
                  <PackageReference Include="Gamma;Delta" Version="3.0.0" />
                </ItemGroup></Project>
                """)
            .AddFile("/src/Directory.Packages.props", """
                <Project><ItemGroup><PackageVersion Include="Alpha;Beta" Version="1.0.0" /></ItemGroup></Project>
                """);

        var read = await ReadAsync(Package("App", "/src/App", "csproj"), files);

        Assert.Equal([Dep("Alpha", "1.0.0"), Dep("Beta", "1.0.0"), Dep("Gamma", "3.0.0"), Dep("Delta", "3.0.0")], read.Dependencies);
    }

    [Fact]
    [Trait("BR", "ISSUE-501")]
    public async Task Reads_the_name_an_npm_package_declares_and_null_when_it_cannot()
    {
        var files = new FakeFileSystemService()
            .AddFile("/src/packages/core/package.json", """{ "name": "@acme/core" }""")
            .AddFile("/src/packages/bad/package.json", "{ \"name\": ")
            .AddFile("/src/packages/anon/package.json", "{}");
        Task<string?> Read(string path, CancellationToken ct) => path.StartsWith("/src/packages/locked/", StringComparison.Ordinal)
            ? throw new IOException("locked")
            : files.TryReadAllTextAsync(path, ct);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("@acme/core", await ManifestDependencyReader.ReadPackageNameAsync(Package("core", "/src/packages/core", "npm"), Read, ct));
        Assert.Null(await ManifestDependencyReader.ReadPackageNameAsync(Package("bad", "/src/packages/bad", "npm"), Read, ct));
        Assert.Null(await ManifestDependencyReader.ReadPackageNameAsync(Package("anon", "/src/packages/anon", "npm"), Read, ct));
        Assert.Null(await ManifestDependencyReader.ReadPackageNameAsync(Package("locked", "/src/packages/locked", "npm"), Read, ct));
        Assert.Null(await ManifestDependencyReader.ReadPackageNameAsync(Package("gone", "/src/packages/gone", "npm"), Read, ct));
    }
}
