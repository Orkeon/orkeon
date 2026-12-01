using Orkeon.Host.Gateway;

namespace Orkeon.Host.Tests;

public sealed class TeamsChannelOptionsValidationTests
{
    private const string Guid1 = "11111111-1111-1111-1111-111111111111";
    private const string SecretVariable = "ORKEON_TEST_TEAMS_VALIDATION_SECRET";

    private static TeamsChannelOptions Valid() => new()
    {
        AppId = Guid1,
        TenantId = Guid1,
        AllowedUserIds = [Guid1],
        SecretEnvironmentVariable = SecretVariable,
        ProgressInterval = TimeSpan.FromSeconds(1),
    };

    [Fact]
    public void Validate_NullAllowedUserId_IsRefused()
    {
        var options = Valid() with { AllowedUserIds = [Guid1, null!] };
        var ex = Assert.Throws<HostConfigurationException>(options.Validate);
        Assert.Contains("Teams:AllowedUserIds contains ''", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_NullServiceHost_IsRefused()
    {
        Environment.SetEnvironmentVariable(SecretVariable, "secret");
        var options = Valid() with { ServiceHosts = ["smba.trafficmanager.net", null!] };
        var ex = Assert.Throws<HostConfigurationException>(options.Validate);
        Assert.Contains("Teams:ServiceHosts contains ''", ex.Message, StringComparison.Ordinal);
    }
}
