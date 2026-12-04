using SqlToAi.Domain;

namespace SqlToAi.Configuration;

internal sealed record EffectiveLogin(LevelLoginOptions Login, string SettingsPath);

internal static class LevelLogins
{
    internal static readonly IReadOnlyList<AccessLevel> Levels =
    [
        AccessLevel.SchemaOnly,
        AccessLevel.ReadOnlyAnonymized,
        AccessLevel.ReadOnly,
        AccessLevel.ReadWriteAnonymized,
        AccessLevel.ReadWrite
    ];

    internal static EffectiveLogin? Resolve(SqlToAiOptions options, string serverAlias, NamedServerOptions server, AccessLevel level)
    {
        LevelLoginOptions? serverEntry = server.Logins?.Get(level);
        if (serverEntry is not null && (serverEntry.IsConfigured || !serverEntry.Enabled))
        {
            return serverEntry.IsConfigured
                ? new EffectiveLogin(serverEntry, ServerSettingsPath(serverAlias, level))
                : null;
        }

        LevelLoginOptions? globalEntry = options.Logins?.Get(level);
        return globalEntry is { IsConfigured: true }
            ? new EffectiveLogin(globalEntry, GlobalSettingsPath(level))
            : null;
    }

    internal static string ServerSettingsPath(string serverAlias, AccessLevel level) =>
        $"SqlToAi:Servers:{serverAlias}:Logins:{level}";

    internal static string GlobalSettingsPath(AccessLevel level) => $"SqlToAi:Logins:{level}";

    internal static string DescribeLoginSettings(string serverAlias, AccessLevel level) =>
        $"{ServerSettingsPath(serverAlias, level)} or {GlobalSettingsPath(level)}";
}
