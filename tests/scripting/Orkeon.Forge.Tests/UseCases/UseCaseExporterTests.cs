using Microsoft.Extensions.Logging.Abstractions;
using Orkeon.Domain.FileSystem;
using Orkeon.Forge;
using Orkeon.Forge.Tests.Doubles;
using Orkeon.Forge.UseCases;
using Orkeon.Tests.Shared.Doubles;
using Orkeon.Tests.Shared.Forge;
using Orkeon.Infrastructure.FileSystem;

namespace Orkeon.Forge.Tests.UseCases;

/// <summary>
/// The gallery's export rules live in the library (#526, review of PR #527): a reference-only use case is never
/// exported, and an export writes only into a folder that is absent or empty - whoever calls it.
/// </summary>
public sealed class UseCaseExporterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orkeon-forge-export-" + Guid.NewGuid().ToString("N"));
    private readonly FileSystemRegistry _registry;
    private readonly FileSystemService _fileSystem;

    public UseCaseExporterTests()
    {
        Directory.CreateDirectory(_root);
        _registry = new FileSystemRegistry(
        [
            new FileSystemMount(_root, "/workspace", FileAccessRights.ReadWrite, visibility: MountVisibility.Internal),
        ]);
        _fileSystem = new FileSystemService(
            _registry, new ForgeHostPathValidator(), NullLogger<FileSystemService>.Instance, scope: null, internalAccess: true);
    }

    public void Dispose()
    {
        _registry.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static UseCaseCatalog Catalog => UseCaseCatalog.Embedded;

    private static UseCase Importable => Catalog.UseCases.First(u => u.Importable);

    private static UseCase ReferenceOnly => Catalog.UseCases.First(u => !u.Importable);

    /// <summary>#531: the export decides from the catalogue's own sheet - a <c>with</c> making a reference-only case importable changes nothing.</summary>
    [Fact]
    public void ShouldDecideFromTheCataloguesOwnSheet_AndWriteNothingForAForgedRecord()
    {
        var destination = Path.Combine(_root, "forged");

        var refusal = Assert.Throws<UseCaseExportRefusedException>(
            () => UseCaseExporter.Export(Catalog, ReferenceOnly with { Importable = true }, destination, "en", _fileSystem));

        Assert.Equal(UseCaseErrorCodes.NotImportable, refusal.Code);
        Assert.False(Path.Exists(destination));
    }

    /// <summary>#531: a record of the same content from another load, or read back from JSON, exports like the catalogue's own.</summary>
    [Fact]
    public void ShouldExportARecordFromAnotherLoadOrFromJson_AsTheCataloguesOwnSheet()
    {
        var catalog = UseCaseCatalog.Parse(UseCaseFixtures.Manifest, UseCaseFixtures.Files());
        var otherLoad = UseCaseCatalog.Parse(UseCaseFixtures.Manifest, UseCaseFixtures.Files()).Get(UseCaseFixtures.MailDigest);
        var fromJson = System.Text.Json.JsonSerializer.Deserialize<UseCase>(System.Text.Json.JsonSerializer.Serialize(otherLoad))!;

        var first = UseCaseExporter.Export(catalog, otherLoad, Path.Combine(_root, "other-load"), "en", _fileSystem);
        var second = UseCaseExporter.Export(catalog, fromJson with { Mounts = [] }, Path.Combine(_root, "from-json"), "en", _fileSystem);

        Assert.Same(catalog.Get(UseCaseFixtures.MailDigest), first.UseCase);
        Assert.Same(catalog.Get(UseCaseFixtures.MailDigest), second.UseCase);
        // The mounts are the sheet's, not the caller's: the output folder stands behind ./output.
        Assert.Equal(first.Folders, second.Folders);
        Assert.True(Directory.Exists(Path.Combine(_root, "from-json", "output")));
    }

    /// <summary>
    /// #531 point 3: a take-back that fails in turn - the host's file system grants no Delete - still lets the export's
    /// ORIGINAL error through, never its own.
    /// </summary>
    [Fact]
    public void ShouldRethrowTheOriginalError_WhenTheTakeBackItselfIsRefused()
    {
        var noDeleteRoot = Directory.CreateDirectory(Path.Combine(_root, "no-delete")).FullName;
        using var registry = new FileSystemRegistry(
        [
            new FileSystemMount(noDeleteRoot, "/workspace", FileAccessRights.ReadWriteNoDelete, visibility: MountVisibility.Internal),
        ]);
        var noDelete = new FileSystemService(
            registry, new ForgeHostPathValidator(), NullLogger<FileSystemService>.Instance, scope: null, internalAccess: true);
        var data = $"01-enterprise/{UseCaseFixtures.MailDigest}/data/inbox.eml";
        var catalog = UseCaseCatalog.Parse(
            UseCaseFixtures.Manifest,
            new StubThrowingUseCaseFileSource(UseCaseFixtures.Files(), data, new NotSupportedException("the export's own error")));
        var destination = Path.Combine(noDeleteRoot, "halfway");

        var error = Assert.Throws<NotSupportedException>(
            () => UseCaseExporter.Export(catalog, catalog.Get(UseCaseFixtures.MailDigest), destination, "en", noDelete));

        Assert.Equal("the export's own error", error.Message);
        // Without Delete the half team stays: the documented limit, not a silent success.
        Assert.True(File.Exists(Path.Combine(destination, "crew", "config.yaml")));
    }

    /// <summary>#531: an id the catalogue does not know is refused before the destination is created.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRefuseAnUnknownId_AndLeaveTheDestinationAsItWas(bool existing)
    {
        var destination = Path.Combine(_root, "unknown");
        if (existing)
            Directory.CreateDirectory(destination);

        var refusal = Assert.Throws<UseCaseExportRefusedException>(
            () => UseCaseExporter.Export(Catalog, Importable with { Id = "99-no-such-example" }, destination, "en", _fileSystem));

        Assert.Equal(UseCaseErrorCodes.UnknownId, refusal.Code);
        Assert.Equal(UnknownUseCase.Message("99-no-such-example"), refusal.Message);
        Assert.Equal(existing, Directory.Exists(destination));
        if (existing)
            Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    /// <summary>#531: an error of a type no filter lists still takes the half team back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldTakeBackWhatItWrote_WhateverStopsIt(bool existing)
    {
        var data = $"01-enterprise/{UseCaseFixtures.MailDigest}/data/inbox.eml";
        var catalog = UseCaseCatalog.Parse(
            UseCaseFixtures.Manifest,
            new StubThrowingUseCaseFileSource(UseCaseFixtures.Files(), data, new NotSupportedException("a host's own error")));
        var destination = Path.Combine(_root, "halfway");
        if (existing)
            Directory.CreateDirectory(destination);

        var error = Assert.Throws<NotSupportedException>(
            () => UseCaseExporter.Export(catalog, catalog.Get(UseCaseFixtures.MailDigest), destination, "en", _fileSystem));

        Assert.Equal("a host's own error", error.Message);
        Assert.Equal(existing, Directory.Exists(destination));
        if (existing)
            Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    /// <summary>#531: a relative destination would land wherever the process runs; it is refused.</summary>
    [Fact]
    public void ShouldRefuseARelativeDestination()
    {
        var error = Assert.Throws<ArgumentException>(
            () => UseCaseExporter.Export(Catalog, Importable, "relative-team", "en", _fileSystem));

        Assert.Equal("destination", error.ParamName);
    }

    [Fact]
    public void ShouldRefuseAReferenceOnlyUseCase_AndWriteNothing()
    {
        var useCase = ReferenceOnly;
        var destination = Path.Combine(_root, "reference");

        var refusal = Assert.Throws<UseCaseExportRefusedException>(
            () => UseCaseExporter.Export(Catalog, useCase, destination, "en", _fileSystem));

        Assert.Equal(UseCaseErrorCodes.NotImportable, refusal.Code);
        Assert.Equal(
            $"'{useCase.Id}' is reference only: its crew depends on files the catalogue does not carry, so it cannot be exported as a team"
            + " — it stays searchable and readable.",
            refusal.Message);
        Assert.False(Path.Exists(destination));
    }

    [Fact]
    public void ShouldRefuseAFolderThatHoldsSomething_AndLeaveItAsItWas()
    {
        var destination = Directory.CreateDirectory(Path.Combine(_root, "full")).FullName;
        File.WriteAllText(Path.Combine(destination, "mine.txt"), "mine");

        var refusal = Assert.Throws<UseCaseExportRefusedException>(
            () => UseCaseExporter.Export(Catalog, Importable, destination, "en", _fileSystem));

        Assert.Equal(UseCaseErrorCodes.DestinationNotEmpty, refusal.Code);
        Assert.Equal(
            $"'{destination}' is not empty — export into a folder that does not exist yet, or an empty one: an export never merges.",
            refusal.Message);
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(destination).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void ShouldRefuseAFile()
    {
        var destination = Path.Combine(_root, "file.txt");
        File.WriteAllText(destination, "a file");

        var refusal = Assert.Throws<UseCaseExportRefusedException>(
            () => UseCaseExporter.Export(Catalog, Importable, destination, "en", _fileSystem));

        Assert.Equal(UseCaseErrorCodes.DestinationNotEmpty, refusal.Code);
        Assert.Equal($"'{destination}' is a file — export into a folder that does not exist yet, or an empty one.", refusal.Message);
        Assert.Equal("a file", File.ReadAllText(destination));
    }

    [Fact]
    public void ShouldExportIntoAnEmptyFolder()
    {
        var destination = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;

        var export = UseCaseExporter.Export(Catalog, Importable, destination, "en", _fileSystem);

        Assert.Equal(destination, export.Destination);
        Assert.True(File.Exists(Path.Combine(destination, "team.json")));
    }
}
