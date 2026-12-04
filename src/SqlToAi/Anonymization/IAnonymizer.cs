using SqlToAi.Domain;

namespace SqlToAi.Anonymization;

public sealed record AnonymizationColumnContext(string? TableName, string? OriginColumnName, string? SchemaName);

public interface IAnonymizer
{
    string Anonymize(string columnName, string originalValue);

    string Anonymize(string originalValue, AnonymizationColumnContext context);

    string Tokenize(string originalValue, AnonymizationColumnContext context, DatabaseTargetContext target);
}
