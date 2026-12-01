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
        var ex = RefusalWithSecret(Valid() with { ServiceHosts = ["smba.trafficmanager.net", null!] });
        Assert.Contains("Teams:ServiceHosts contains ''", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_NullSharePointName_IsRefused()
    {
        var ex = RefusalWithSecret(Valid() with { SharePointNames = ["contoso", null!] });
        Assert.Contains("Teams:SharePointNames contains ''", ex.Message, StringComparison.Ordinal);
    }

    private static HostConfigurationException RefusalWithSecret(TeamsChannelOptions options)
    {
        Environment.SetEnvironmentVariable(SecretVariable, "secret");
        try
        {
            return Assert.Throws<HostConfigurationException>(options.Validate);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SecretVariable, null);
        }
    }
}
