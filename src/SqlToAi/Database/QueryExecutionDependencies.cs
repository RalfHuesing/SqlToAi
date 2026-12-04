using Microsoft.Extensions.Options;
using SqlToAi.Configuration;

namespace SqlToAi.Database;

internal sealed class QueryExecutionDependencies
{
    internal QueryExecutionDependencies(
        IDatabaseConnectionFactory connectionFactory,
        IQuerySafetyValidator querySafetyValidator,
        IOptions<SqlToAiOptions> options)
    {
        ConnectionFactory = connectionFactory;
        QuerySafetyValidator = querySafetyValidator;
        QueryExecutionOptions = options.Value.QueryExecution;
        TokenizationOptions = options.Value.Anonymizer.Tokenization;
        TargetResolver = new DatabaseTargetResolver(options.Value);
    }

    internal IDatabaseConnectionFactory ConnectionFactory { get; }

    internal IQuerySafetyValidator QuerySafetyValidator { get; }

    internal QueryExecutionOptions QueryExecutionOptions { get; }

    internal TokenizationOptions TokenizationOptions { get; }

    internal DatabaseTargetResolver TargetResolver { get; }
}
