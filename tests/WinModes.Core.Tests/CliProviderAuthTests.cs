using WinModes.Core.Usage;

namespace WinModes.Core.Tests;

public sealed class CliProviderAuthTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"winmodes-cli-auth-{Guid.NewGuid():N}");

    public CliProviderAuthTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ClaudeCredentials_GiveAccessTokenAndPlanHint()
    {
        var path = Path.Combine(_folder, ".credentials.json");
        File.WriteAllText(path, """
            {"claudeAiOauth":{"accessToken":"claude-access","refreshToken":"r","expiresAt":1893456000000,"subscriptionType":"max","rateLimitTier":"default_claude_max_5x"}}
            """);

        var tokens = CliProviderAuth.TryReadClaude(_folder);

        Assert.NotNull(tokens);
        Assert.Equal("claude-access", tokens.AccessToken);
        Assert.Equal("Max 5x", tokens.PlanHint);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1893456000000), tokens.ExpiresAt);
        Assert.True(CliProviderAuth.HasClaude(_folder));
    }

    [Fact]
    public void ClaudeCredentials_MissingOrDamaged_GiveNothing()
    {
        Assert.Null(CliProviderAuth.TryReadClaude(_folder));
        File.WriteAllText(Path.Combine(_folder, ".credentials.json"), """{"mcpOAuth":{}}""");
        Assert.Null(CliProviderAuth.TryReadClaude(_folder));
        File.WriteAllText(Path.Combine(_folder, ".credentials.json"), "not-json");
        Assert.Null(CliProviderAuth.TryReadClaude(_folder));
    }

    [Fact]
    public void CodexAuth_GivesAccessTokenAndAccountId()
    {
        File.WriteAllText(Path.Combine(_folder, "auth.json"), """
            {"auth_mode":"chatgpt","tokens":{"access_token":"codex-access","refresh_token":"r","account_id":"acct-1"}}
            """);

        var tokens = CliProviderAuth.TryReadCodex(_folder);

        Assert.Equal("codex-access", tokens!.AccessToken);
        Assert.Equal("acct-1", tokens.AccountId);
        Assert.True(CliProviderAuth.HasCodex(_folder));
    }

    [Fact]
    public void CodexAuth_WithoutAccessToken_GivesNothing()
    {
        File.WriteAllText(Path.Combine(_folder, "auth.json"), """{"tokens":{"refresh_token":"only"}}""");
        Assert.Null(CliProviderAuth.TryReadCodex(_folder));
        Assert.False(CliProviderAuth.HasCodex(_folder));
    }

    [Theory]
    [InlineData("pro", null, "Pro")]
    [InlineData("claude_max", "default_claude_max_20x", "Max 20x")]
    [InlineData("team", "", "Team")]
    public void ClaudePlanHint_MapsSubscriptionType(string type, string? tier, string expected) =>
        Assert.Equal(expected, CliProviderAuth.ClaudePlanHint(type, tier));

    [Fact]
    public void Paths_UseConfigHomes()
    {
        Assert.Equal(Path.Combine(_folder, ".credentials.json"), CliProviderAuth.ClaudeCredentialsPath(_folder));
        Assert.Equal(Path.Combine(_folder, "auth.json"), CliProviderAuth.CodexAuthPath(_folder));
    }
}
