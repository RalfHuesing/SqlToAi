using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;

namespace SqlToAi.Tests.TestSupport;

internal static class TestTargets
{
    internal static IOptions<SqlToAiOptions> BoundOptions => Options.Create(new SqlToAiOptions().WithNamedServers(ServerAlias));

    public const string ServerAlias = "test";

    public const string AlternateServerAlias = "prod";

    public static SqlToAiOptions WithNamedServers(this SqlToAiOptions options, params string[] aliases)
    {
        foreach (string alias in aliases)
        {
            // The endpoint address is irrelevant to offline tests: mock factories never dial it.
            options.Servers[alias] = new NamedServerOptions
            {
                Server = ".\\SQLTEST",
                MetadataProvider = new MetadataProviderOptions { Enabled = true },
                AnonymizationRules = new AnonymizationRulesOptions { Enabled = true }
            };
        }
        return options;
    }

    public static DatabaseTargetContext ResolveTarget(SqlToAiOptions options, string qualifiedTarget)
    {
        Result<DatabaseTargetContext> resolved = new DatabaseTargetResolver(options).Resolve(qualifiedTarget);
        return resolved.IsSuccess
            ? resolved.Value
            : throw new InvalidOperationException($"Test target '{qualifiedTarget}' did not resolve: {resolved.Error.Message}");
    }
}
