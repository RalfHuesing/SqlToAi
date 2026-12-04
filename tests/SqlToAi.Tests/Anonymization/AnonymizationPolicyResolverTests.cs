using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Anonymization;

public sealed class AnonymizationPolicyResolverTests
{
    private static readonly DatabaseTargetContext Target = new("primary", "Db");

    private static AnonymizationPolicyResolver BuildResolver(
        SqlToAiOptions? options = null,
        bool centralExcluded = false,
        FakeRuleProvider? ruleProvider = null)
    {
        options ??= new SqlToAiOptions().WithNamedServers(Target.ServerAlias);
        return new AnonymizationPolicyResolver(Options.Create(options), ruleProvider ?? new FakeRuleProvider(centralExcluded));
    }

    [Fact]
    public async Task WillAnonymizeAsync_ShouldReturnFalse_WhenGloballyDisabled()
    {
        var options = new SqlToAiOptions().WithNamedServers(Target.ServerAlias);
        options.Anonymizer.Enabled = false;
        var resolver = BuildResolver(options);

        bool result = await resolver.WillAnonymizeAsync(Target, AccessLevel.ReadOnlyAnonymized.AsAccess(),"Table", "Column", TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Fact]
    public async Task WillAnonymizeAsync_ShouldReturnFalse_WhenCentralRuleExcludes()
    {
        var resolver = BuildResolver(centralExcluded: true);

        bool result = await resolver.WillAnonymizeAsync(Target, AccessLevel.ReadOnlyAnonymized.AsAccess(),"FakeConsultants", "Phone", TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Fact]
    public async Task WillAnonymizeAsync_ShouldReturnTrue_WhenNothingExcludesTheColumn()
    {
        var resolver = BuildResolver();

        bool result = await resolver.WillAnonymizeAsync(Target, AccessLevel.ReadOnlyAnonymized.AsAccess(),"Customers", "LastName", TestContext.Current.CancellationToken);

        Assert.True(result);
    }

    [Theory]
    [InlineData(AccessLevel.ReadWrite)]
    [InlineData(AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.SchemaOnly)]
    [InlineData(AccessLevel.None)]
    public async Task WillAnonymizeAsync_ShouldReturnFalse_WhenAccessLevelDoesNotRequireAnonymization(AccessLevel accessLevel)
    {
        var ruleProvider = new FakeRuleProvider(false);
        var resolver = BuildResolver(ruleProvider: ruleProvider);

        bool result = await resolver.WillAnonymizeAsync(Target, accessLevel.AsAccess(),"Customers", "LastName", TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Empty(ruleProvider.Levels);
    }

    [Theory]
    [InlineData(AccessLevel.ReadWriteAnonymized)]
    [InlineData(AccessLevel.ReadOnlyAnonymized)]
    public async Task WillAnonymizeAsync_ShouldReturnTrue_WhenAccessLevelRequiresAnonymization(AccessLevel accessLevel)
    {
        var resolver = BuildResolver();

        bool result = await resolver.WillAnonymizeAsync(Target, accessLevel.AsAccess(),"Customers", "LastName", TestContext.Current.CancellationToken);

        Assert.True(result);
    }

    [Theory]
    [InlineData(AccessLevel.ReadWriteAnonymized)]
    [InlineData(AccessLevel.ReadOnlyAnonymized)]
    public async Task WillAnonymizeAsync_ForwardsTheCallersLevelToTheRuleLookup(AccessLevel accessLevel)
    {
        var ruleProvider = new FakeRuleProvider(false);
        var resolver = BuildResolver(ruleProvider: ruleProvider);

        await resolver.WillAnonymizeAsync(Target, accessLevel.AsAccess(),"Customers", "LastName", TestContext.Current.CancellationToken);
        await resolver.WillAnonymizeAsync(Target, accessLevel.AsAccess(),new SqlToAi.Database.SchemaObjectIdentity(1, "dbo", "Customers", SqlToAi.Database.SchemaObjectKind.Table), "LastName", TestContext.Current.CancellationToken);

        Assert.Equal([accessLevel, accessLevel], ruleProvider.Levels);
    }

    // -------------------------------------------------------------------------
    // Tests: IsTokenizationActive
    // -------------------------------------------------------------------------

    [Fact]
    public void IsTokenizationActive_ShouldBeFalse_WhenTokenizationDisabled()
    {
        var options = new SqlToAiOptions().WithNamedServers(Target.ServerAlias);
        options.Anonymizer.Tokenization.Enabled = false;
        var resolver = BuildResolver(options);

        Assert.False(resolver.IsTokenizationActive);
    }

    [Fact]
    public void IsTokenizationActive_ShouldBeTrue_WhenEnabled()
    {
        var options = new SqlToAiOptions().WithNamedServers(Target.ServerAlias);
        options.Anonymizer.Tokenization.Enabled = true;
        var resolver = BuildResolver(options);

        Assert.True(resolver.IsTokenizationActive);
    }

    internal sealed class FakeRuleProvider(bool excluded) : IAnonymizationRuleProvider
    {
        public List<AccessLevel> Levels { get; } = [];

        public Task<bool> IsExcludedAsync(DatabaseTargetContext target, AccessLevel loginLevel, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default)
        {
            Levels.Add(loginLevel);
            return Task.FromResult(excluded);
        }
    }
}
