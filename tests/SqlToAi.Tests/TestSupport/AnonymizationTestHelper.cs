using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;

namespace SqlToAi.Tests.TestSupport;

internal static class AnonymizationTestHelper
{
    public static SqlToAiOptions BuildTokenizationOptions(bool enabled = true)
    {
        var options = new SqlToAiOptions().WithNamedServers(TestTargets.ServerAlias);
        options.Anonymizer.Enabled = true;
        options.Anonymizer.Tokenization.Enabled = enabled;
        return options;
    }

    public static AnonymizationDependencies Dependencies(
        IOptions<SqlToAiOptions> options,
        TokenVault? vault = null,
        IAnonymizationRuleProvider? ruleProvider = null,
        bool withTokenResolver = false)
    {
        vault ??= new TokenVault();
        return new AnonymizationDependencies(
            new Anonymizer(options, vault),
            ruleProvider,
            withTokenResolver ? new QueryTokenResolver(vault, options) : null);
    }
}
