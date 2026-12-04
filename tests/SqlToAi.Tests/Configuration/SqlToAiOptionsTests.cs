using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.IO;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Configuration;

public sealed class SqlToAiOptionsTests
{
    private static readonly Type TargetType = typeof(SqlToAiOptions);

    [Fact]
    public async Task SqlToAiOptions_ShouldHaveDefaultValues()
    {
        // Act
        var options = new SqlToAiOptions();

        // Assert
        Assert.NotNull(options.Servers);
        Assert.Empty(options.Servers);
        Assert.NotNull(options.Logins);
        Assert.NotNull(options.Anonymizer);

        foreach (AccessLevel level in LevelLogins.Levels)
        {
            LevelLoginOptions login = options.Logins.Get(level)!;
            Assert.True(login.Enabled);
            Assert.False(login.IsConfigured);
            Assert.False(login.IntegratedSecurity);
        }

        Assert.Null(options.Logins.Get(AccessLevel.None));
        Assert.Equal(60, options.Discovery.CacheTtlSeconds);
        Assert.False(new MetadataProviderOptions().Enabled);
        Assert.True(new NamedServerOptions().ExcludeSystemDatabases);
        Assert.Empty(new NamedServerOptions().ExcludedDatabases);
        Assert.True(options.Anonymizer.Enabled);
        Assert.Equal("ScramblePattern", options.Anonymizer.DefaultMode);
        Assert.Equal(10_485_760L, options.QueryExecution.MaxScriptFileSizeBytes);
        Assert.NotNull(options.QueryExecution.Export);
        Assert.Equal(10_000, options.QueryExecution.Export.DefaultRowLimit);
        Assert.Equal(50_000, options.QueryExecution.Export.MaxRowLimit);
        Assert.Equal(120, options.QueryExecution.Export.CommandTimeoutSeconds);
        Assert.Equal("csv", options.QueryExecution.Export.DefaultFormat);
        Assert.Equal(10, options.SchemaBatch.MaxInputCount);
        Assert.Equal(65_536, options.SchemaBatch.MaxResponseBytes);
        Assert.Equal(2 * 1024 * 1024, options.ExplainQuery.MaxShowplanXmlBytes);
        Assert.Equal(100, options.ExplainQuery.MaxOperators);
        Assert.Equal(16, options.ExplainQuery.MaxDepth);
        Assert.Equal(64 * 1024, options.ExplainQuery.MaxResponseBytes);
        Assert.Equal("log", options.Logging.Directory);
        Assert.True(options.Logging.AppLog.Enabled);
        Assert.True(options.Logging.ErrorLog.Enabled);
        Assert.Equal(30, options.Logging.AppLog.RetainedFileCount);
        Assert.Equal(90, options.Logging.ErrorLog.RetainedFileCount);

        var result = await RealAccessLevels(options)
            .GetTargetAccessLevelAsync(new DatabaseTargetContext("test", "DemoDB"), TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        Assert.Equal(AccessLevel.None, result.Value);
    }

    private static AccessLevelProvider RealAccessLevels(SqlToAiOptions options)
    {
        var bound = Options.Create(options);
        return new AccessLevelProvider(new DatabaseAccessCatalog(
            new SqlConnectionFactory(bound), bound, NullLogger<DatabaseAccessCatalog>.Instance));
    }

    [Fact]
    public async Task ShippedTemplate_UsesSafeBoundDefaults_AndDemoExampleIsExplicit()
    {
        var templateOptions = LoadOptions("appsettings.json");
        var demoOptions = LoadOptions("appsettings.integration.json");
        var defaults = new SqlToAiOptions();

        foreach (AccessLevel level in LevelLogins.Levels)
        {
            Assert.False(templateOptions.Logins.Get(level)!.IsConfigured, $"The template must not configure the {level} login.");
        }

        Assert.Equal(defaults.Discovery.CacheTtlSeconds, templateOptions.Discovery.CacheTtlSeconds);
        Assert.True(templateOptions.Servers.ContainsKey("primary"));
        var primary = templateOptions.Servers["primary"];
        Assert.Equal(string.Empty, primary.Server);
        Assert.True(primary.ExcludeSystemDatabases);
        Assert.Empty(primary.ExcludedDatabases);
        foreach (AccessLevel level in LevelLogins.Levels)
        {
            Assert.False(primary.Logins.Get(level)!.IsConfigured, $"The template must not configure a {level} login override.");
            Assert.True(primary.Logins.Get(level)!.Enabled, $"The empty {level} entry must inherit, not disable.");
        }

        Assert.False(primary.MetadataProvider.Enabled);
        Assert.False(primary.TrustServerCertificate);
        Assert.False(primary.MetadataProvider.TrustServerCertificate);
        Assert.False(primary.AnonymizationRules.TrustServerCertificate);

        Assert.True(demoOptions.Servers.ContainsKey("test"));
        var demoServer = demoOptions.Servers["test"];
        Assert.False(demoServer.TrustServerCertificate);
        Assert.Equal(defaults.Logging.AppLog.Enabled, templateOptions.Logging.AppLog.Enabled);
        Assert.Equal(defaults.Logging.ErrorLog.Enabled, templateOptions.Logging.ErrorLog.Enabled);
        Assert.Equal(defaults.SchemaBatch.MaxInputCount, templateOptions.SchemaBatch.MaxInputCount);
        Assert.Equal(defaults.SchemaBatch.MaxResponseBytes, templateOptions.SchemaBatch.MaxResponseBytes);
        Assert.Equal(defaults.ExplainQuery.MaxShowplanXmlBytes, templateOptions.ExplainQuery.MaxShowplanXmlBytes);
        Assert.Equal(defaults.ExplainQuery.MaxOperators, templateOptions.ExplainQuery.MaxOperators);
        Assert.Equal(defaults.ExplainQuery.MaxDepth, templateOptions.ExplainQuery.MaxDepth);
        Assert.Equal(defaults.ExplainQuery.MaxResponseBytes, templateOptions.ExplainQuery.MaxResponseBytes);

        var safeAccess = await RealAccessLevels(templateOptions)
            .GetTargetAccessLevelAsync(new DatabaseTargetContext("primary", "DemoDB"), TestContext.Current.CancellationToken);
        Assert.True(safeAccess.IsSuccess);
        Assert.Equal(AccessLevel.None, safeAccess.Value);

        EffectiveLogin readWrite = LevelLogins.Resolve(demoOptions, "test", demoServer, AccessLevel.ReadWrite)!;
        Assert.Equal("Agent", readWrite.Login.UserId);
        Assert.Equal("Agent!", readWrite.Login.Password);
        Assert.False(readWrite.Login.IntegratedSecurity);
        foreach (AccessLevel level in LevelLogins.Levels.Where(level => level != AccessLevel.ReadWrite))
        {
            Assert.Null(LevelLogins.Resolve(demoOptions, "test", demoServer, level));
        }
    }

    [Fact]
    public void OmittedSettings_WhenBoundThroughConfigurationKeepSafeDefaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var options = new SqlToAiOptions();
        configuration.Bind(options);

        Assert.False(options.Logins.ReadWrite.IsConfigured);
        Assert.Equal(60, options.Discovery.CacheTtlSeconds);
        Assert.True(options.Logging.AppLog.Enabled);
        Assert.True(options.Logging.ErrorLog.Enabled);
    }

    [Fact]
    public void SqlToAiOptions_ShouldBindFromConfiguration()
    {
        // Arrange
        var appSettingsJson = """
        {
          "Logins": {
            "ReadOnly": { "UserId": "global-reader", "Password": "global-secret" },
            "ReadWrite": { "IntegratedSecurity": true }
          },
          "Discovery": {
            "CacheTtlSeconds": 100
          },
          "Servers": {
            "my-server": {
              "Server": "localhost",
              "TrustServerCertificate": true,
              "ExcludedDatabases": ["Archive*"],
              "Logins": {
                "ReadOnly": { "Enabled": false },
                "ReadWrite": { "UserId": "server-writer", "Password": "server-secret" }
              },
              "MetadataProvider": {
                "TrustServerCertificate": false
              },
              "AnonymizationRules": {
                "TrustServerCertificate": true
              }
            }
          },
          "Anonymizer": {
            "Enabled": true,
            "DefaultMode": "Hash"
          },
          "QueryExecution": {
            "MaxScriptFileSizeBytes": 2048,
            "Export": {
              "DefaultRowLimit": 5000,
              "MaxRowLimit": 20000,
              "CommandTimeoutSeconds": 60,
              "DefaultFormat": "jsonl"
            }
          },
          "SchemaBatch": {
            "MaxInputCount": 3,
            "MaxResponseBytes": 4096
          }
        }
        """;

        var builder = new ConfigurationBuilder();
        builder.AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(appSettingsJson)));
        var configuration = builder.Build();

        // Act
        var options = new SqlToAiOptions();
        configuration.Bind(options);

        // Assert
        Assert.True(options.Servers.ContainsKey("my-server"));
        var server = options.Servers["my-server"];
        Assert.Equal("localhost", server.Server);
        Assert.True(server.TrustServerCertificate);
        Assert.False(server.MetadataProvider.TrustServerCertificate);
        Assert.True(server.AnonymizationRules.TrustServerCertificate);
        Assert.Equal(["Archive*"], server.ExcludedDatabases);
        Assert.True(server.ExcludeSystemDatabases);
        Assert.Equal(100, options.Discovery.CacheTtlSeconds);

        Assert.Null(LevelLogins.Resolve(options, "my-server", server, AccessLevel.ReadOnly));
        EffectiveLogin readWrite = LevelLogins.Resolve(options, "my-server", server, AccessLevel.ReadWrite)!;
        Assert.Equal("server-writer", readWrite.Login.UserId);
        Assert.Equal("SqlToAi:Servers:my-server:Logins:ReadWrite", readWrite.SettingsPath);
        Assert.True(options.Logins.ReadWrite.IntegratedSecurity);
        Assert.Equal("global-reader", options.Logins.ReadOnly.UserId);
        Assert.Null(LevelLogins.Resolve(options, "my-server", server, AccessLevel.SchemaOnly));

        Assert.True(options.Anonymizer.Enabled);
        Assert.Equal("Hash", options.Anonymizer.DefaultMode);
        Assert.Equal(2048L, options.QueryExecution.MaxScriptFileSizeBytes);
        Assert.Equal(5000, options.QueryExecution.Export.DefaultRowLimit);
        Assert.Equal(20000, options.QueryExecution.Export.MaxRowLimit);
        Assert.Equal(60, options.QueryExecution.Export.CommandTimeoutSeconds);
        Assert.Equal("jsonl", options.QueryExecution.Export.DefaultFormat);
        Assert.Equal(3, options.SchemaBatch.MaxInputCount);
        Assert.Equal(4096, options.SchemaBatch.MaxResponseBytes);
    }

    private static SqlToAiOptions LoadOptions(string fileName)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, fileName));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return configuration.GetSection("SqlToAi").Get<SqlToAiOptions>() ?? new SqlToAiOptions();
    }

    [Fact]
    public void ConfigurationResolver_ShouldLeaveInlineSqlUntouched()
    {
        // Arrange
        var options = new SqlToAiOptions();
        var server = new NamedServerOptions
        {
            Server = "localhost",
            MetadataProvider = new MetadataProviderOptions
            {
                TableMetadataQuery = "SELECT * FROM tables",
                ColumnMetadataQuery = "SELECT * FROM columns"
            }
        };
        options.Servers["primary"] = server;

        // Act
        ConfigurationResolver.Resolve(options);

        // Assert
        Assert.Equal("SELECT * FROM tables", server.MetadataProvider.TableMetadataQuery);
        Assert.Equal("SELECT * FROM columns", server.MetadataProvider.ColumnMetadataQuery);
    }

    [Fact]
    public void ConfigurationResolver_ShouldResolveRelativeAndAbsolutePaths()
    {
        using var temp = TestTempDirectory.Create();
        string root = temp.CreateSubdirectory("user-root");
        temp.CreateFile("user-root/relative.sql", "SELECT 'Relative';");
        string absolutePath = temp.CreateFile("external/absolute.sql", "SELECT 'Absolute';");
        var options = new SqlToAiOptions();
        var server = new NamedServerOptions
        {
            Server = "localhost",
            MetadataProvider = new MetadataProviderOptions
            {
                TableMetadataQuery = "relative.sql",
                ColumnMetadataQuery = absolutePath
            }
        };
        options.Servers["primary"] = server;

        ConfigurationResolver.Resolve(options, root);
        Assert.Equal("SELECT 'Relative';", server.MetadataProvider.TableMetadataQuery);
        Assert.Equal("SELECT 'Absolute';", server.MetadataProvider.ColumnMetadataQuery);
    }

    [Fact]
    public void ConfigurationResolver_ShouldThrowFileNotFoundException_WhenFileDoesNotExist()
    {
        using var temp = TestTempDirectory.Create();
        // Arrange
        var options = new SqlToAiOptions();
        options.Servers["primary"] = new NamedServerOptions
        {
            Server = "localhost",
            MetadataProvider = new MetadataProviderOptions
            {
                TableMetadataQuery = "non-existent-script.sql"
            }
        };

        // Act & Assert
        var exception = Assert.Throws<FileNotFoundException>(() => ConfigurationResolver.Resolve(options, temp.DirectoryPath));
        Assert.Equal(temp.GetPath("non-existent-script.sql"), exception.FileName);
    }

    [Fact]
    public void ConfigurationResolver_ShouldExpandEnvironmentVariables()
    {
        // Arrange
        var options = new SqlToAiOptions();
        string? originalServer = Environment.GetEnvironmentVariable("TEST_ENV_VAR_SERVER");
        string? originalDatabase = Environment.GetEnvironmentVariable("TEST_ENV_VAR_DB");

        try
        {
            Environment.SetEnvironmentVariable("TEST_ENV_VAR_SERVER", "EnvServerName");
            Environment.SetEnvironmentVariable("TEST_ENV_VAR_DB", "EnvDbName");
            var server = new NamedServerOptions
            {
                Server = "%TEST_ENV_VAR_SERVER%\\MSSQLSERVER"
            };
            options.Servers["primary"] = server;
            server.MetadataProvider.Database = "%TEST_ENV_VAR_DB%_Meta";

            // Act
            ConfigurationResolver.Resolve(options);

            // Assert
            Assert.Equal("EnvServerName\\MSSQLSERVER", server.Server);
            Assert.Equal("EnvDbName_Meta", server.MetadataProvider.Database);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEST_ENV_VAR_SERVER", originalServer);
            Environment.SetEnvironmentVariable("TEST_ENV_VAR_DB", originalDatabase);
        }
    }

    [Fact]
    public void ConfigurationResolver_ShouldFallbackToMachineNameWhenComputerNameEnvVarIsMissing()
    {
        // Arrange
        var options = new SqlToAiOptions();
        var server = new NamedServerOptions
        {
            Server = "%COMPUTERNAME%\\MSSQLSERVER2022"
        };
        options.Servers["primary"] = server;

        string? originalComputerName = Environment.GetEnvironmentVariable("COMPUTERNAME");
        Environment.SetEnvironmentVariable("COMPUTERNAME", null);

        try
        {
            // Act
            ConfigurationResolver.Resolve(options);

            // Assert
            Assert.Equal($"{Environment.MachineName}\\MSSQLSERVER2022", server.Server);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COMPUTERNAME", originalComputerName);
        }
    }
}
