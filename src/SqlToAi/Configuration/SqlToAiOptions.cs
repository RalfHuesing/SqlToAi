using SqlToAi.Domain;

namespace SqlToAi.Configuration;

public sealed class SqlToAiOptions
{
    internal string? ResolvedRootDirectory { get; set; }
    public Dictionary<string, NamedServerOptions> Servers { get; set; } = new(StringComparer.Ordinal);

    public LevelLoginsOptions Logins { get; set; } = new();

    public DiscoveryOptions Discovery { get; set; } = new();
    public AnonymizerOptions Anonymizer { get; set; } = new();
    public QueryExecutionOptions QueryExecution { get; set; } = new();
    public SchemaBatchOptions SchemaBatch { get; set; } = new();
    public ExplainQueryOptions ExplainQuery { get; set; } = new();
    public LoggingOptions Logging { get; set; } = new();
}

public sealed class NamedServerOptions
{
    public string Server { get; set; } = string.Empty;
    public bool TrustServerCertificate { get; set; }

    internal static readonly IReadOnlyList<string> SystemDatabases = ["master", "model", "msdb", "tempdb"];

    // A separate switch instead of a pre-filled list: configuration arrays merge by index across sources,
    // so an override such as ["a"] would otherwise replace only the first system database.
    public bool ExcludeSystemDatabases { get; set; } = true;

    public List<string> ExcludedDatabases { get; set; } = [];

    public int ConnectTimeoutSeconds { get; set; } = 30;

    public LevelLoginsOptions Logins { get; set; } = new();

    public MetadataProviderOptions MetadataProvider { get; set; } = new();
    public AnonymizationRulesOptions AnonymizationRules { get; set; } = new();
}

public sealed class LevelLoginOptions
{
    public bool Enabled { get; set; } = true;
    public string? UserId { get; set; } = string.Empty;
    public string? Password { get; set; } = string.Empty;
    public bool IntegratedSecurity { get; set; }

    // A sysadmin or CONTROL SERVER login bypasses the database permissions that define its level; it is rejected unless allowed here.
    public bool AllowServerAdmin { get; set; }

    public bool IsConfigured => Enabled && (IntegratedSecurity || !string.IsNullOrWhiteSpace(UserId));
}

public sealed class LevelLoginsOptions
{
    public LevelLoginOptions SchemaOnly { get; set; } = new();
    public LevelLoginOptions ReadOnlyAnonymized { get; set; } = new();
    public LevelLoginOptions ReadOnly { get; set; } = new();
    public LevelLoginOptions ReadWriteAnonymized { get; set; } = new();
    public LevelLoginOptions ReadWrite { get; set; } = new();

    public LevelLoginOptions? Get(AccessLevel level) => level switch
    {
        AccessLevel.SchemaOnly => SchemaOnly,
        AccessLevel.ReadOnlyAnonymized => ReadOnlyAnonymized,
        AccessLevel.ReadOnly => ReadOnly,
        AccessLevel.ReadWriteAnonymized => ReadWriteAnonymized,
        AccessLevel.ReadWrite => ReadWrite,
        _ => null
    };
}

public sealed class DiscoveryOptions
{
    public int CacheTtlSeconds { get; set; } = 60;

    public int CommandTimeoutSeconds { get; set; } = 30;
}

public sealed class SchemaBatchOptions
{
    public int MaxInputCount { get; set; } = 10;
    public int MaxResponseBytes { get; set; } = 65_536;
}

public sealed class ExplainQueryOptions
{
    public long MaxShowplanXmlBytes { get; set; } = 2 * 1024 * 1024;
    public int MaxOperators { get; set; } = 100;
    public int MaxDepth { get; set; } = 16;
    public int MaxResponseBytes { get; set; } = 64 * 1024;
}

public sealed class AnonymizerOptions
{
    public bool Enabled { get; set; } = true;

    public string DefaultMode { get; set; } = "ScramblePattern";

    public TokenizationOptions Tokenization { get; set; } = new();
}

public sealed class TokenizationOptions
{
    public bool Enabled { get; set; }

    public string Prefix { get; set; } = "§§§";

    public string Suffix { get; set; } = "§§§";

    // Anonymizer and the query-side token resolver must agree on this condition, so it lives here.
    public bool IsUsable =>
        Enabled
        && !string.IsNullOrEmpty(Prefix)
        && !string.IsNullOrEmpty(Suffix);
}

// An empty Server uses the owning server's primary endpoint; a dedicated Server must also carry its own Database.
internal interface IProviderConnectionOptions
{
    string Server { get; }
    string? Database { get; }
    string? UserId { get; }
    string? Password { get; }
    bool IntegratedSecurity { get; }
    bool TrustServerCertificate { get; }
    int CommandTimeoutSeconds { get; }
}

public sealed class AnonymizationRulesOptions : IProviderConnectionOptions
{
    public bool Enabled { get; set; }

    public string Server { get; set; } = string.Empty;

    public string? Database { get; set; }

    public string? UserId { get; set; }
    public string? Password { get; set; }
    public bool IntegratedSecurity { get; set; }
    public bool TrustServerCertificate { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 30;

    public string TableName { get; set; } = "dbo.AnonymizationRules";

    public int CacheTtlSeconds { get; set; } = 30;
}

public sealed class MetadataProviderOptions : IProviderConnectionOptions
{
    public bool Enabled { get; set; }
    public string Server { get; set; } = string.Empty;
    public string? Database { get; set; }
    public string? UserId { get; set; }
    public string? Password { get; set; }
    public bool IntegratedSecurity { get; set; }
    public bool TrustServerCertificate { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 30;
    public string TableMetadataQuery { get; set; } = string.Empty;
    public string ColumnMetadataQuery { get; set; } = string.Empty;
}

public sealed class QueryExecutionOptions
{
    public int DefaultRowLimit { get; set; } = 100;

    public int MaxRowLimit { get; set; } = 1000;

    public int CommandTimeoutSeconds { get; set; } = 30;

    public long MaxScriptFileSizeBytes { get; set; } = 10_485_760L;

    public DataExportOptions Export { get; set; } = new();
}

public sealed class DataExportOptions
{
    public int DefaultRowLimit { get; set; } = 10_000;
    public int MaxRowLimit { get; set; } = 50_000;
    public int CommandTimeoutSeconds { get; set; } = 120;
    public string DefaultFormat { get; set; } = "csv";
}
