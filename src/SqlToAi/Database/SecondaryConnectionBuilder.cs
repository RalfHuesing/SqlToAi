using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlToAi.Configuration;
using SqlToAi.Domain;

namespace SqlToAi.Database;

internal sealed record SecondaryConnectionSettings(
    string? Server,
    string? Database,
    string? UserId,
    string? Password,
    bool IntegratedSecurity,
    bool TrustServerCertificate,
    int CommandTimeoutSeconds);

internal sealed record ProviderSourceResolution(string Endpoint, string SourceDatabase, bool IsDedicated);

// Without a dedicated secondary server the owner's primary endpoint, authentication, TLS and connect timeout are used.
// A dedicated secondary server always uses its own explicit raw database, authentication and TLS settings and never
// falls back to the primary endpoint or the target database.
internal static class SecondaryConnectionBuilder
{
    internal const string AnonymizationRulesApplicationName = "SqlToAi-AnonymizationRules";
    internal const string MetadataApplicationName = "SqlToAi-Metadata";

    internal static ProviderSourceResolution ResolveSource(
        NamedServerOptions ownerServer,
        IProviderConnectionOptions provider,
        string targetDatabaseName,
        string applicationName)
    {
        // An explicit provider Database is a raw database name and is preserved exactly, including
        // significant whitespace (" " is a real raw name); only null or empty means it was omitted.
        // A supplied name is never silently rerouted to another source, and on a dedicated server
        // any non-empty explicit database satisfies the dedicated requirement (concept Must 8).
        bool hasExplicitDatabase = !string.IsNullOrEmpty(provider.Database);

        if (string.IsNullOrWhiteSpace(provider.Server))
        {
            string sourceDatabase = hasExplicitDatabase ? provider.Database! : targetDatabaseName;
            return new ProviderSourceResolution(ownerServer.Server, sourceDatabase, IsDedicated: false);
        }

        if (!hasExplicitDatabase)
        {
            throw new InvalidOperationException(
                $"{applicationName} SQL connection error: a dedicated secondary server requires an explicitly configured database.");
        }

        return new ProviderSourceResolution(provider.Server, provider.Database!, IsDedicated: true);
    }

    public static DbConnection CreateForOwner(
        DatabaseTargetContext target,
        AccessLevel loginLevel,
        NamedServerOptions ownerServer,
        IProviderConnectionOptions provider,
        string applicationName,
        IDatabaseConnectionFactory fallbackConnectionFactory,
        Func<DbConnection>? dedicatedConnectionFactory = null)
    {
        ProviderSourceResolution source = ResolveSource(ownerServer, provider, target.DatabaseName, applicationName);

        if (!source.IsDedicated)
        {
            return string.Equals(source.SourceDatabase, target.DatabaseName, StringComparison.Ordinal)
                ? fallbackConnectionFactory.CreateTargetConnection(target, loginLevel)
                : fallbackConnectionFactory.CreateTargetConnection(new DatabaseTargetContext(target.ServerAlias, source.SourceDatabase), loginLevel);
        }

        // Offline-test seam: substitutes only the physical dedicated connection; the dedicated vs.
        // fallback decision still runs through ResolveSource. Production code passes null.
        if (dedicatedConnectionFactory is not null)
        {
            return dedicatedConnectionFactory();
        }

        var settings = new SecondaryConnectionSettings(
            provider.Server,
            source.SourceDatabase,
            provider.UserId,
            provider.Password,
            provider.IntegratedSecurity,
            provider.TrustServerCertificate,
            provider.CommandTimeoutSeconds);

        return BuildDedicatedConnection(settings, applicationName, source.SourceDatabase);
    }

    private static DbConnection BuildDedicatedConnection(
        SecondaryConnectionSettings settings,
        string applicationName,
        string targetDb)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = settings.Server,
            InitialCatalog = !string.IsNullOrEmpty(targetDb)
                ? targetDb
                : throw new InvalidOperationException($"{applicationName} SQL connection error: Database name must be explicitly specified."),
            ApplicationName = applicationName,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = settings.TrustServerCertificate,
            ConnectTimeout = settings.CommandTimeoutSeconds
        };

        ApplyCredentials(builder, settings, applicationName);

        return new SqlConnection(builder.ConnectionString);
    }

    private static void ApplyCredentials(SqlConnectionStringBuilder builder, SecondaryConnectionSettings settings, string applicationName)
    {
        if (settings.IntegratedSecurity)
        {
            builder.IntegratedSecurity = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.UserId) || string.IsNullOrWhiteSpace(settings.Password))
        {
            throw new InvalidOperationException($"{applicationName} SQL authentication error: 'IntegratedSecurity' is false, but 'UserId' or 'Password' is not configured.");
        }
        builder.UserID = settings.UserId;
        builder.Password = settings.Password;
    }
}
