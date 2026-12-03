using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinModes.Core.Usage;

/// <summary>
/// Tokens taken from the Claude Code / Codex CLI homes on this PC — the same sources Orca uses for plan limits.
/// WinModes only reads them for usage requests; it never writes or renews those files.
/// </summary>
public sealed record CliAuthTokens(string AccessToken, string? AccountId, string? PlanHint, DateTimeOffset? ExpiresAt);

/// <summary>Reads the local CLI sign-ins so usage can be fetched without a separate WinModes OAuth session.</summary>
public static partial class CliProviderAuth
{
    private const int MaxCredentialsBytes = 1 << 20;

    /// <summary>Claude Code config home. Honours <c>CLAUDE_CONFIG_DIR</c> when the config home is moved.</summary>
    public static string DefaultClaudeConfigDir
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            return string.IsNullOrWhiteSpace(home)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
                : home.Trim().TrimEnd('\\', '/');
        }
    }

    public static string ClaudeCredentialsPath(string? configDir = null) =>
        Path.Combine(configDir ?? DefaultClaudeConfigDir, ".credentials.json");

    public static string CodexAuthPath(string? codexHome = null) =>
        Path.Combine(codexHome ?? Subscriptions.DefaultCodexHome, "auth.json");

    /// <summary>True when Claude Code has a usable OAuth access token on disk.</summary>
    public static bool HasClaude(string? configDir = null) => TryReadClaude(configDir) is not null;

    /// <summary>True when Codex has a usable ChatGPT access token on disk.</summary>
    public static bool HasCodex(string? codexHome = null) => TryReadCodex(codexHome) is not null;

    /// <summary>
    /// Reads <c>~/.claude/.credentials.json</c> (<c>claudeAiOauth</c>), the same file Claude Code and Orca use.
    /// </summary>
    public static CliAuthTokens? TryReadClaude(string? configDir = null)
    {
        try
        {
            if (ReadObject(ClaudeCredentialsPath(configDir)) is not { } root
                || !root.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object
                || Text(oauth, "accessToken") is not { Length: > 0 } access)
            {
                return null;
            }

            DateTimeOffset? expiresAt = null;
            if (oauth.TryGetProperty("expiresAt", out var expires) && expires.ValueKind == JsonValueKind.Number
                && expires.TryGetInt64(out var millis) && millis > 0)
            {
                expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(millis);
            }

            // Claude Code stores rateLimitTier; older dumps / profile-shaped copies may use rate_limit_tier.
            var plan = ClaudePlanHint(
                Text(oauth, "subscriptionType"),
                Text(oauth, "rateLimitTier") ?? Text(oauth, "rate_limit_tier"));
            return new CliAuthTokens(access, AccountId: null, plan, expiresAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads <c>~/.codex/auth.json</c> (<c>tokens.access_token</c> / <c>account_id</c>), the same file Codex and Orca use for <c>wham/usage</c>.
    /// </summary>
    public static CliAuthTokens? TryReadCodex(string? codexHome = null)
    {
        try
        {
            if (ReadObject(CodexAuthPath(codexHome)) is not { } root
                || !root.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object
                || Text(tokens, "access_token") is not { Length: > 0 } access)
            {
                return null;
            }

            return new CliAuthTokens(access, Text(tokens, "account_id"), PlanHint: null, ExpiresAt: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>"pro" / "claude_max" + tier → "Pro" / "Max 5x", matching what Claude Code stores locally.</summary>
    public static string? ClaudePlanHint(string? subscriptionType, string? rateLimitTier)
    {
        if (string.IsNullOrWhiteSpace(subscriptionType))
        {
            return null;
        }

        var key = subscriptionType.Trim();
        if (!key.StartsWith("claude_", StringComparison.OrdinalIgnoreCase))
        {
            key = "claude_" + key;
        }

        var plans = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude_pro"] = "Pro",
            ["claude_max"] = "Max",
            ["claude_team"] = "Team",
            ["claude_enterprise"] = "Enterprise",
        };
        if (!plans.TryGetValue(key, out var plan))
        {
            plan = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(subscriptionType.Trim().Replace('_', ' '));
        }

        var multiplier = TierMultiplier().Match(rateLimitTier ?? "");
        return multiplier.Success ? $"{plan} {multiplier.Groups[1].Value}" : plan;
    }

    private static JsonElement? ReadObject(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (info.Length is <= 0 or > MaxCredentialsBytes)
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"_(\d+x)$")]
    private static partial Regex TierMultiplier();
}
