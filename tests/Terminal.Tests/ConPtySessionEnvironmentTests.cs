using Terminal.Sessions;

namespace Terminal.Tests;

public sealed class ConPtySessionEnvironmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildAdvertisesTrueColorWithoutOverrides(bool emptyOverrides)
    {
        string[] variables = ConPtyProcessEnvironment.Build(
            emptyOverrides ? new Dictionary<string, string?>() : null);

        Assert.Contains("COLORTERM=truecolor", variables);
    }

    [Theory]
    [InlineData("")]
    [InlineData("24bit")]
    [InlineData("ansi")]
    public void BuildReplacesInheritedColorCapability(string inheritedColor)
    {
        string[] variables = ConPtyProcessEnvironment.Build(
            new Dictionary<string, string> { ["colorterm"] = inheritedColor }, null);

        Assert.Equal("colorterm=truecolor", Assert.Single(variables));
    }

    [Theory]
    [InlineData("24bit")]
    [InlineData("")]
    [InlineData(null)]
    public void BuildRespectsExplicitColorCapabilityOverride(string? color)
    {
        string[] variables = ConPtyProcessEnvironment.Build(
            new Dictionary<string, string> { ["COLORTERM"] = "inherited" },
            new Dictionary<string, string?> { ["colorterm"] = color });

        if (color is null)
            Assert.Empty(variables);
        else
            Assert.Equal("COLORTERM=" + color, Assert.Single(variables));
    }

    [Fact]
    public void BuildEnvironmentVariablesAddsOverrides()
    {
        string[] variables = ConPtyProcessEnvironment.Build(
            new Dictionary<string, string?>
            {
                ["GIT_CONFIG_COUNT"] = "1",
                ["GIT_CONFIG_KEY_0"] = "core.quotepath",
                ["GIT_CONFIG_VALUE_0"] = "false"
            });

        Assert.Contains("GIT_CONFIG_COUNT=1", variables);
        Assert.Contains("GIT_CONFIG_KEY_0=core.quotepath", variables);
        Assert.Contains("GIT_CONFIG_VALUE_0=false", variables);
    }

    [Fact]
    public void BuildEnvironmentVariablesCanRemoveInheritedVariables()
    {
        const string variableName = "TERMINAL_TEST_REMOVE_ME";
        Environment.SetEnvironmentVariable(variableName, "present");
        try
        {
            string[] variables = ConPtyProcessEnvironment.Build(
                new Dictionary<string, string?>
                {
                    [variableName] = null
                });

            Assert.DoesNotContain(variables, item => item.StartsWith(variableName + "=", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, null);
        }
    }

    [Fact]
    public void BuildMergesOverridesCaseInsensitivelyAndSortsTheResult()
    {
        var inherited = new Dictionary<string, string>
        {
            ["Path"] = "inherited",
            ["ALPHA"] = "first"
        };
        var overrides = new Dictionary<string, string?>
        {
            ["PATH"] = "overridden",
            ["ZULU"] = "last"
        };

        string[] variables = ConPtyProcessEnvironment.Build(inherited, overrides);

        Assert.Equal(["ALPHA=first", "COLORTERM=truecolor", "Path=overridden", "ZULU=last"], variables);
    }

    [Fact]
    public void BuildIgnoresInvalidOverrideNames()
    {
        var inherited = new Dictionary<string, string> { ["VALID"] = "inherited" };
        var overrides = new Dictionary<string, string?>
        {
            [""] = "empty",
            ["INVALID=NAME"] = "invalid",
            ["VALID"] = "overridden"
        };

        string[] variables = ConPtyProcessEnvironment.Build(inherited, overrides);

        Assert.Equal(["COLORTERM=truecolor", "VALID=overridden"], variables);
    }
}
