namespace SqlToAi.Anonymization;

public sealed record AnonymizationRule(string DatabasePattern, string SchemaPattern, string TablePattern, string ColumnPattern, bool Anonymize);
