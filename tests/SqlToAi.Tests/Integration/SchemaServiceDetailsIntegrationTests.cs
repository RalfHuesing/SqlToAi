using SqlToAi.Domain;

namespace SqlToAi.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(SqlServerCollectionFixture.Name)]
public sealed class SchemaServiceDetailsIntegrationTests
{
    private readonly SqlServerFixture _fx;
    private readonly string _target;

    public SchemaServiceDetailsIntegrationTests(SqlServerFixture fx)
    {
        _fx = fx;
        _target = TestConstants.QualifiedDatabaseName;
    }

    [Fact]
    public async Task ResolveDdlUnavailableNoteAsync_ProbesViewDefinitionOnRealServer()
    {
        var target = new SqlToAi.Database.DatabaseTargetResolver(_fx.Options).Resolve(_target).Value;
        await using var connection = _fx.ConnectionFactory.CreateTargetConnection(target, AccessLevel.ReadWrite);
        await SqlToAi.Database.PrimaryConnection.OpenTargetAsync(connection, target, AccessLevel.ReadWrite, TestContext.Current.CancellationToken);

        string byName = await SqlToAi.Database.DetailSchemaRenderer.ResolveDdlUnavailableNoteAsync(connection, "dbo.FakeProjects", null, TestContext.Current.CancellationToken);
        int objectId = await SqlToAi.Database.DatabaseCommandExecutor.QueryFirstOrDefaultAsync(
            connection, "SELECT OBJECT_ID('dbo.FakeProjects')", static row => row.GetInt32(0), TestContext.Current.CancellationToken);
        string byId = await SqlToAi.Database.DetailSchemaRenderer.ResolveDdlUnavailableNoteAsync(connection, "dbo.FakeProjects", objectId, TestContext.Current.CancellationToken);
        string missing = await SqlToAi.Database.DetailSchemaRenderer.ResolveDdlUnavailableNoteAsync(connection, "dbo.DoesNotExist", null, TestContext.Current.CancellationToken);

        Assert.NotEqual(SqlToAi.Database.DetailSchemaRenderer.DdlUnavailableNote, byName);
        Assert.Equal(byName, byId);
        Assert.Equal(SqlToAi.Database.DetailSchemaRenderer.DdlUnavailableNote, missing);
    }

    [Fact]
    public async Task GetSchemaForeignKeysAsync_ShouldReturnResult_ForTable()
    {
        var result = await _fx.SchemaService.GetSchemaForeignKeysAsync(_target, "dbo.FakeProjects", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotNull(result.Value);
    }

    [Fact]
    public async Task GetSchemaForeignKeysAsync_ShouldMergeCompositeKeyColumns_IntoSingleRow()
    {
        var result = await _fx.SchemaService.GetSchemaForeignKeysAsync(_target, "dbo.FakeAddressCommunications", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));

        int occurrences = result.Value.Split("FK_FakeAddressCommunications_FakeAddresses", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, occurrences);

        string? fkLine = result.Value.Split('\n').FirstOrDefault(l => l.Contains("FK_FakeAddressCommunications_FakeAddresses", StringComparison.Ordinal));
        Assert.NotNull(fkLine);
        Assert.Contains("Adresse", fkLine, StringComparison.Ordinal);
        Assert.Contains("Mandant", fkLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSchemaIndexesAsync_ShouldReturnAtLeastOneIndex()
    {
        var result = await _fx.SchemaService.GetSchemaIndexesAsync(_target, "dbo.FakeProjects", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotEmpty(result.Value);
    }

    [Fact]
    public async Task GetSchemaConstraintsAsync_ShouldNotFail()
    {
        var result = await _fx.SchemaService.GetSchemaConstraintsAsync(_target, "dbo.FakeProjects", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotNull(result.Value);
    }

    [Fact]
    public async Task GetRoutineParametersAsync_ShouldReturnParameters_ForKnownProcedure()
    {
        var result = await _fx.SchemaService.GetRoutineParametersAsync(_target, "dbo.spFakeSysTan", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotEmpty(result.Value);
    }

    [Fact]
    public async Task GetObjectReferencesAsync_ShouldReturnResult_ForKnownTable()
    {
        var result = await _fx.SchemaService.GetObjectReferencesAsync(_target, "dbo.FakeProjects", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, IntegrationAssertions.FormatFailure(result));
        Assert.NotNull(result.Value);
    }

    [Fact]
    public async Task GetSchemaForeignKeysAsync_ShouldFail_WhenObjectIsRoutine()
    {
        var result = await _fx.SchemaService.GetSchemaForeignKeysAsync(_target, "dbo.spFakeSysTan", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidDetailQueryTypeCode, result.Error.Code);
    }

    [Fact]
    public async Task GetSchemaIndexesAsync_ShouldFail_WhenObjectIsRoutine()
    {
        var result = await _fx.SchemaService.GetSchemaIndexesAsync(_target, "dbo.spFakeSysTan", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidDetailQueryTypeCode, result.Error.Code);
    }

    [Fact]
    public async Task GetSchemaConstraintsAsync_ShouldFail_WhenObjectIsRoutine()
    {
        var result = await _fx.SchemaService.GetSchemaConstraintsAsync(_target, "dbo.spFakeSysTan", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailure);
        Assert.Equal(SqlToAiError.InvalidDetailQueryTypeCode, result.Error.Code);
    }
}
