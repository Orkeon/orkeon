using Orkeon.Application.Interfaces.Security;

namespace Orkeon.Application.Tests.Interfaces.Security;

/// <summary>
/// Which calls a <see cref="ToolPermissionRule"/> covers: its tool, without regard to case, and, when it names an
/// argument, the calls whose argument matches its pattern whole, <c>*</c> standing for any run of characters.
/// </summary>
public sealed class ToolPermissionRuleTests
{
    private static readonly Dictionary<string, object?> NoArguments = new();

    private static ToolPermissionRule Rule(string tool = "shell_command", string? argument = null, string? pattern = null)
        => new() { Effect = ToolPermissionEffect.Allow, ToolName = tool, Argument = argument, Pattern = pattern };

    private static Dictionary<string, object?> Command(object? value) => new() { ["command"] = value };

    [Fact]
    public void ShouldCoverEveryCallOfItsTool_WhenItNamesNoArgument()
    {
        Assert.True(Rule().Matches("shell_command", Command("anything")));
        Assert.True(Rule().Matches("SHELL_COMMAND", NoArguments));
        Assert.False(Rule().Matches("file_write", NoArguments));
    }

    [Theory]
    [InlineData("npm test*", "npm test", true)]
    [InlineData("npm test*", "npm test --watch", true)]
    [InlineData("npm test*", "npm run test", false)]
    [InlineData("*test*", "npm run test:unit", true)]
    [InlineData("git log", "git log", true)]
    [InlineData("git log", "git log -1", false)]
    [InlineData("a*b*c", "aXbYbZc", true)]
    [InlineData("a*b*c", "aXbYbZ", false)]
    [InlineData("NPM*", "npm test", false)]
    [InlineData("*", "", true)]
    public void ShouldMatchTheArgumentWhole_WithStarForAnyRun(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Rule(argument: "command", pattern: pattern).Matches("shell_command", Command(value)));
    }

    [Fact]
    public void ShouldNotCoverACall_WhenTheArgumentItNamesIsAbsentOrNull()
    {
        var rule = Rule(argument: "command", pattern: "*");

        Assert.False(rule.Matches("shell_command", NoArguments));
        Assert.False(rule.Matches("shell_command", Command(null)));
    }

    [Fact]
    public void ShouldCoverAnyValue_WhenItNamesAnArgumentWithoutPattern()
    {
        Assert.True(Rule(argument: "command").Matches("shell_command", Command("ls")));
    }

    [Fact]
    public void ShouldReadAValueThatIsNotAString_ByItsText()
    {
        var rule = Rule(tool: "http_api", argument: "port", pattern: "80*");

        Assert.True(rule.Matches("http_api", new Dictionary<string, object?> { ["port"] = 8080 }));
    }

    [Fact]
    public void ShouldReadAsOneLine()
    {
        Assert.Equal("allow shell_command", Rule().ToString());
        Assert.Equal("allow shell_command command=npm test*", Rule(argument: "command", pattern: "npm test*").ToString());
        Assert.Equal(
            "deny file_write path=*",
            new ToolPermissionRule { Effect = ToolPermissionEffect.Deny, ToolName = "file_write", Argument = "path" }.ToString());
    }

    private static ToolPermissionRule Deny(string tool, string argument, string pattern)
        => new() { Effect = ToolPermissionEffect.Deny, ToolName = tool, Argument = argument, Pattern = pattern };

    // #506: the tool folds a key to snake case and ignores case, so the rule reads every spelling it binds.
    [Theory]
    [Trait("BR", "ISSUE-506")]
    [InlineData("path")]
    [InlineData("Path")]
    [InlineData("PATH")]
    public void ShouldReadTheArgument_UnderEverySpellingTheToolBinds(string key)
    {
        Assert.True(Deny("file_write", "path", "src/*").Matches("file_write", new Dictionary<string, object?> { [key] = "src/a.ts" }));
    }

    [Theory]
    [Trait("BR", "ISSUE-506")]
    [InlineData("file_path", "filePath")]
    [InlineData("file_path", "FilePath")]
    [InlineData("file_path", "FILE_PATH")]
    [InlineData("filePath", "file_path")]
    public void ShouldFoldTheRulesArgumentAndTheCallsKeyAlike(string ruleArgument, string callKey)
    {
        Assert.True(Deny("file_read", ruleArgument, "/secret/*").Matches("file_read", new Dictionary<string, object?> { [callKey] = "/secret/k" }));
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldCoverADoubledArgumentForADenyRuleAndNeverForAnAllowRule()
    {
        var doubled = new Dictionary<string, object?> { ["command"] = "npm test", ["Command"] = "rm x" };

        Assert.False(Rule(argument: "command", pattern: "npm test*").Matches("shell_command", doubled));
        Assert.True(Deny("shell_command", "command", "never*").Matches("shell_command", doubled));
    }

    [Fact]
    [Trait("BR", "ISSUE-506")]
    public void ShouldStillMatchOnTheValue_WhenTheKeyIsSpelledOtherwise()
    {
        var call = new Dictionary<string, object?> { ["Path"] = "docs/a.md" };

        Assert.False(Deny("file_write", "path", "src/*").Matches("file_write", call));
    }
}
