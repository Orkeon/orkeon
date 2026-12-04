using System.Reflection;
using System.Text.RegularExpressions;
using Orkeon.Constants.Protocol;
using Orkeon.Tests.Shared.Produced;

namespace Orkeon.Scripting.Cli.Tests.Forge;

/// <summary>
/// #530: the forge's event kinds are declared once, in <see cref="ForgeEventKinds"/>, and used where they are
/// written and read. The forge emits exactly <see cref="ForgeEventKinds.All"/>, through the constants; the CLI's stdin
/// channel reads exactly <see cref="ForgeEventKinds.Inbound"/>. A kind renamed, added or spelled as a literal on one
/// side fails here instead of being skipped by the other side.
/// </summary>
public sealed partial class ForgeEventKindsTieTests
{
    private const string Library = "src/scripting/Orkeon.Forge";
    private const string Channel = "src/scripting/Orkeon.Scripting.Cli/Commands/Forge/ForgeUserChannels.cs";

    [GeneratedRegex(@"\bEmit\(\s*ForgeEventKinds\.(\w+)")]
    private static partial Regex EmittedConstant();

    [GeneratedRegex(@"\bEmit\(\s*""")]
    private static partial Regex EmittedLiteral();

    [GeneratedRegex(@"kind\.GetString\(\),\s*ForgeEventKinds\.(\w+)")]
    private static partial Regex ReadConstant();

    [GeneratedRegex(@"kind\.GetString\(\),\s*""")]
    private static partial Regex ReadLiteral();

    /// <summary>The value of each <see cref="ForgeEventKinds"/> constant, by its name.</summary>
    private static readonly Dictionary<string, string> s_kinds = typeof(ForgeEventKinds)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.IsLiteral)
        .ToDictionary(field => field.Name, field => (string)field.GetRawConstantValue()!, StringComparer.Ordinal);

    private static List<(string Path, string Text)> Sources(string folder)
    {
        var root = ProducedFile.RepositoryRoot();
        return [.. RepositoryFiles.Under([folder], path => path.EndsWith(".cs", StringComparison.Ordinal))
            .Select(path => (path, File.ReadAllText(Path.Combine(root, path))))];
    }

    private static string[] Kinds(IEnumerable<string> constantNames) =>
        [.. constantNames.Select(name => s_kinds[name]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    [Fact]
    public void TheForge_ShouldEmitEveryKindOfAll_AndNoOther_ThroughTheConstants()
    {
        var sources = Sources(Library);
        Assert.True(sources.Count > 40, $"only {sources.Count} files under {Library}: the guard reads the wrong folder.");

        Assert.Empty(sources.Where(file => EmittedLiteral().IsMatch(file.Text)).Select(file => file.Path));
        var emitted = Kinds(sources.SelectMany(file => EmittedConstant().Matches(file.Text).Select(match => match.Groups[1].Value)));

        Assert.Equal([.. ForgeEventKinds.All.Order(StringComparer.Ordinal)], emitted);
    }

    [Fact]
    public void TheStdinChannel_ShouldReadEveryKindOfInbound_AndNoOther_ThroughTheConstants()
    {
        var text = File.ReadAllText(Path.Combine(ProducedFile.RepositoryRoot(), Channel));

        Assert.DoesNotMatch(ReadLiteral(), text);
        var read = Kinds(ReadConstant().Matches(text).Select(match => match.Groups[1].Value));

        Assert.Equal([.. ForgeEventKinds.Inbound.Order(StringComparer.Ordinal)], read);
    }

    [Fact]
    public void FoldersFilled_ShouldGoBothWays()
    {
        Assert.Contains(ForgeEventKinds.FoldersFilled, ForgeEventKinds.All);
        Assert.Contains(ForgeEventKinds.FoldersFilled, ForgeEventKinds.Inbound);
    }
}
