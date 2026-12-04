using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IIndexSuggestionService
{
    Task<Result<string>> SuggestIndexesAsync(
        IndexSuggestionArgs args,
        CancellationToken cancellationToken = default);

    Task<Result<string>> SuggestIndexesAsync(
        string databaseName,
        string? tableName = null,
        double? minScore = null,
        int? top = null,
        CancellationToken cancellationToken = default);
}
