using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Anonymization;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Database;

public sealed class ScriptExecutionTokenTests : IDisposable
{
    private const string Token = "§§§T13§§§";
    private const string RealValue = "Ralf Huesing";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SqlToAiScriptTokens_" + Guid.NewGuid().ToString("N"));

    public ScriptExecutionTokenTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed record Fixture(
        ScriptExecutionService Script, MockQueryConnectionFactory Factory, TokenVault Vault, SqlToAiOptions Options, DatabaseTargetContext Target);

    private static Fixture Build(AccessLevel level, bool tokenResolverInScript = true, string? alsoStoreOnOtherTarget = null)
    {
        var options = AnonymizationTestHelper.BuildTokenizationOptions().WithNamedServers(TestTargets.ServerAlias, "other");
        var bound = Options.Create(options);
        var vault = new TokenVault();
        var target = TestTargets.ResolveTarget(options, TestConstants.QualifiedDatabaseName);
        vault.Store(Token, RealValue, target);
        if (alsoStoreOnOtherTarget is not null)
        {
            vault.Store("§§§T99§§§", alsoStoreOnOtherTarget, TestTargets.ResolveTarget(options, "other/" + TestConstants.DatabaseName));
        }

        var factory = new MockQueryConnectionFactory(new MockQueryRowConfig("unused"));
        var validator = new FakeQuerySafetyValidator(new QuerySafetyCheckResult(level, level is AccessLevel.ReadWrite or AccessLevel.ReadWriteAnonymized));
        var dependencies = new AnonymizationDependencies(new Anonymizer(bound, vault), TokenResolver: new QueryTokenResolver(vault, bound));
        var query = new QueryExecutionService(factory, validator, dependencies, bound, NullLogger<QueryExecutionService>.Instance);
        var script = new ScriptExecutionService(
            factory, validator, query, bound, NullLogger<ScriptExecutionService>.Instance, tokenResolverInScript ? dependencies.TokenResolver : null);
        return new Fixture(script, factory, vault, options, target);
    }

    private static ScriptExecutionRequest Request(string text) =>
        new(new SqlScriptFile("script.sql", text, "UTF-8"), TestConstants.QualifiedDatabaseName);

    [Theory]
    [InlineData(AccessLevel.ReadOnlyAnonymized, true)]
    [InlineData(AccessLevel.ReadWriteAnonymized, true)]
    [InlineData(AccessLevel.ReadOnly, false)]
    [InlineData(AccessLevel.ReadWrite, false)]
    public async Task ExecuteAsync_ResolvesTokensPerBatch_OnlyOnAnonymizedLevels(AccessLevel level, bool resolved)
    {
        var fixture = Build(level);
        string script = $"SELECT Id FROM Customers WHERE Name = '{Token}'\nGO\nSELECT Id FROM Customers WHERE Name = '{Token}' OR Name = 'x'";

        var report = await fixture.Script.ExecuteAsync(Request(script), TestContext.Current.CancellationToken);

        Assert.Equal(ScriptExecutionStatus.Success, report.Status);
        Assert.Equal(2, fixture.Factory.ExecutedReaderCommands.Count);
        string expected = resolved ? RealValue : Token;
        Assert.All(fixture.Factory.ExecutedReaderCommands, command => Assert.Contains($"Name = '{expected}'", command.CommandText));
        Assert.All(fixture.Factory.ExecutedReaderCommands, command => Assert.Equal(!resolved, command.CommandText.Contains(Token, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ExecuteAsync_KeepsOriginalBatchTextInTheReport_SoResolvedValuesNeverReachTheResponse()
    {
        var fixture = Build(AccessLevel.ReadOnlyAnonymized);
        var report = await fixture.Script.ExecuteAsync(
            Request($"SELECT Id FROM Customers WHERE Name = '{Token}'"), TestContext.Current.CancellationToken);

        string rendered = ScriptExecutionReportRenderer.Render(report);
        Assert.DoesNotContain(RealValue, rendered, StringComparison.Ordinal);
        Assert.Equal($"SELECT Id FROM Customers WHERE Name = '{Token}'", Assert.Single(report.Batches).Batch.Text);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotResolveATokenOfAnotherTarget()
    {
        var fixture = Build(AccessLevel.ReadOnlyAnonymized, alsoStoreOnOtherTarget: "foreign value");

        await fixture.Script.ExecuteAsync(
            Request("SELECT Id FROM Customers WHERE Name = '§§§T99§§§'"), TestContext.Current.CancellationToken);

        Assert.Contains("'§§§T99§§§'", Assert.Single(fixture.Factory.ExecutedReaderCommands).CommandText);
        Assert.DoesNotContain("foreign value", fixture.Factory.ExecutedReaderCommands[0].CommandText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_LeavesUnknownTokensAndTokensOutsideLiteralsUntouched()
    {
        var fixture = Build(AccessLevel.ReadOnlyAnonymized);
        string script = $"SELECT Id /* '{Token}' */ FROM Customers WHERE Name = '§§§T404§§§' -- '{Token}'";

        await fixture.Script.ExecuteAsync(Request(script), TestContext.Current.CancellationToken);

        string executed = Assert.Single(fixture.Factory.ExecutedReaderCommands).CommandText;
        Assert.Contains("'§§§T404§§§'", executed);
        Assert.DoesNotContain(RealValue, executed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WithoutAResolver_ExecutesTheTokenLiterally()
    {
        var fixture = Build(AccessLevel.ReadOnlyAnonymized, tokenResolverInScript: false);

        await fixture.Script.ExecuteAsync(
            Request($"SELECT Id FROM Customers WHERE Name = '{Token}'"), TestContext.Current.CancellationToken);

        Assert.Contains(Token, Assert.Single(fixture.Factory.ExecutedReaderCommands).CommandText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteFile_ResolvesTokensFromAUtf8FileWithAndWithoutBom(bool withBom)
    {
        var fixture = Build(AccessLevel.ReadOnlyAnonymized);
        string path = Path.Combine(_directory, withBom ? "bom.sql" : "nobom.sql");
        string text = $"SELECT Id FROM Customers WHERE Name = '{Token}'";
        await File.WriteAllBytesAsync(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: withBom).GetPreamble()
            .Concat(new UTF8Encoding(false).GetBytes(text)).ToArray(), TestContext.Current.CancellationToken);

        var file = SqlScriptFileReader.Read(path, new QueryExecutionOptions());
        Assert.True(file.IsSuccess);
        var report = await fixture.Script.ExecuteAsync(
            new ScriptExecutionRequest(file.Value, TestConstants.QualifiedDatabaseName), TestContext.Current.CancellationToken);

        Assert.Equal(ScriptExecutionStatus.Success, report.Status);
        Assert.Contains($"Name = '{RealValue}'", Assert.Single(fixture.Factory.ExecutedReaderCommands).CommandText);
    }

    [Fact]
    public async Task ExecuteAsync_ResolvesTokensInColumnIndependentBatchesOfAnonymizedTargets()
    {
        var fixture = Build(AccessLevel.ReadOnlyAnonymized);

        await fixture.Script.ExecuteAsync(
            Request($"SELECT 1 WHERE '{Token}' = 'Ralf Huesing'"), TestContext.Current.CancellationToken);

        Assert.Contains($"'{RealValue}' = '{RealValue}'", Assert.Single(fixture.Factory.ExecutedReaderCommands).CommandText);
    }
}
