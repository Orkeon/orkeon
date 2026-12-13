using Orkeon.Domain.Attributes;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools.Protocol;
using Orkeon.Tests.Shared.FileSystem;
using Orkeon.Tools.Abstractions.Base;

namespace Orkeon.Tools.Abstractions.Tests.Base;

public class FileToolBaseTests
{
    [Fact]
    public async Task EnsureDirectoryExistsAsync_ShouldCreateDirectory_WhenItDoesNotExist()
    {
        var fs = new FakeFileSystemService();
        using var tool = new TestFileToolBase(fs);

        await tool.TestEnsureDirectoryExistsAsync("/workspace/output/report.txt", TestContext.Current.CancellationToken);

        Assert.True(await fs.ExistsAsync("/workspace/output", CancellationToken.None));
    }

    [Fact]
    public async Task EnsureDirectoryExistsAsync_ShouldBeIdempotent_WhenDirectoryAlreadyExists()
    {
        var fs = new FakeFileSystemService();
        fs.AddDirectory("/workspace/output");
        using var tool = new TestFileToolBase(fs);

        // Should not throw when called twice
        await tool.TestEnsureDirectoryExistsAsync("/workspace/output/file.txt", TestContext.Current.CancellationToken);
        await tool.TestEnsureDirectoryExistsAsync("/workspace/output/file.txt", TestContext.Current.CancellationToken);

        Assert.True(await fs.ExistsAsync("/workspace/output", CancellationToken.None));
    }

    [Fact]
    public async Task EnsureDirectoryExistsAsync_ShouldDoNothing_WhenPathHasNoDirectory()
    {
        var fs = new FakeFileSystemService();
        using var tool = new TestFileToolBase(fs);

        // Should not throw for top-level file with no directory component
        var exception = await Record.ExceptionAsync(
            () => tool.TestEnsureDirectoryExistsAsync("file.txt", TestContext.Current.CancellationToken));
        Assert.Null(exception);
    }

    [Fact]
    public void Category_ShouldBeTheContractCategory_WhenTheContractDeclaresOne()
    {
        using var tool = new CategorisedFileTool(new FakeFileSystemService());

        Assert.Equal("File System", tool.Category);
    }

    [Fact]
    public void Category_ShouldFallBackToFileOperations_WhenTheContractDeclaresNone()
    {
        using var uncategorised = new UncategorisedFileTool(new FakeFileSystemService());
        using var withoutContract = new TestFileToolBase(new FakeFileSystemService());

        Assert.Equal("File Operations", uncategorised.Category);
        Assert.Equal("File Operations", withoutContract.Category);
    }
}

[ToolContract("categorised_file_tool", Category = "File System")]
internal sealed class CategorisedFileTool(IFileSystemService fs) : TestFileToolBase(fs);

[ToolContract("uncategorised_file_tool")]
internal sealed class UncategorisedFileTool(IFileSystemService fs) : TestFileToolBase(fs);

internal class TestFileToolBase : FileToolBase
{
    public TestFileToolBase(IFileSystemService fs) : base(fs) { }

    public Task TestEnsureDirectoryExistsAsync(string virtualFilePath, CancellationToken ct = default)
        => EnsureDirectoryExistsAsync(virtualFilePath, ct);

    protected override Task<ToolCallResponse> ExecuteCoreAsync(ToolCallRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ToolCallResponse(true, null, null));
}
