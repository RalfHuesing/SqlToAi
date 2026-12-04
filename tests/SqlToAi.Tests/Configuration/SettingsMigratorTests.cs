using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using SqlToAi.Configuration;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Configuration;

public sealed class SettingsMigratorTests
{
    private const string Path = "C:\\settings\\appsettings.json";

    internal const string OldSettings = """
        {
          // user comment
          "SqlToAi": {
            "Servers": {
              "primary": {
                "Server": "sql01",
                "UserId": "login-marker",
                "Password": "secret-marker",
                "_CredentialsHint": "old hint",
                "IntegratedSecurity": false,
                "ExcludedDatabases": [],
                "Custom": 5,
              },
              "other": { "Server": "sql02", "Password": "other-secret-marker" }
            },
            "Databases": {
              "CacheTtlSeconds": 300,
              "ReadWrite": [ "primary/AppDb" ],
              "ReadOnly": [ "primary/Reports", "other/Crm" ],
            },
            "QueryExecution": { "DefaultRowLimit": 55 },
          },
          "Unknown": [1, 2, 3],
        }
        """;

    private static SettingsMigration PlanOld() => SettingsMigrator.Plan(Encoding.UTF8.GetBytes(OldSettings), Path)!;

    private static JsonObject Parse(SettingsMigration migration) => (JsonObject)JsonNode.Parse(migration.Bytes)!;

    [Fact]
    public void OldFile_LosesCredentialsAndGrants_AndKeepsEverythingElse()
    {
        SettingsMigration migration = PlanOld();
        JsonObject root = Parse(migration);
        var section = (JsonObject)root["SqlToAi"]!;
        var primary = (JsonObject)section["Servers"]!["primary"]!;
        var other = (JsonObject)section["Servers"]!["other"]!;

        Assert.False(section.ContainsKey("Databases"));
        foreach (JsonObject server in new[] { primary, other })
        {
            Assert.False(server.ContainsKey("UserId"));
            Assert.False(server.ContainsKey("Password"));
            Assert.False(server.ContainsKey("IntegratedSecurity"));
            Assert.False(server.ContainsKey("_CredentialsHint"));
        }

        Assert.Equal("sql01", (string?)primary["Server"]);
        Assert.Equal("sql02", (string?)other["Server"]);
        Assert.Equal(5, (int?)primary["Custom"]);
        Assert.Empty((JsonArray)primary["ExcludedDatabases"]!);
        Assert.Equal(55, (int?)section["QueryExecution"]!["DefaultRowLimit"]);
        Assert.Equal(1000, (int?)section["QueryExecution"]!["MaxRowLimit"]);
        Assert.Equal(3, ((JsonArray)root["Unknown"]!).Count);
        Assert.Equal(["Server", "ExcludedDatabases", "Custom"], primary.Select(pair => pair.Key).Take(3));
        Assert.NotNull(other["ExcludedDatabases"]);
        Assert.Equal(["master", "model", "msdb", "tempdb"], other["ExcludedDatabases"]!.AsArray().Select(item => (string?)item));
    }

    [Fact]
    public void OldFile_AddsGlobalAndServerOptionsWithoutConfiguringAnyLogin()
    {
        SettingsMigration migration = PlanOld();
        var section = (JsonObject)Parse(migration)["SqlToAi"]!;

        foreach (var level in LevelLogins.Levels)
        {
            var global = (JsonObject)section["Logins"]![level.ToString()]!;
            Assert.True((bool?)global["Enabled"]);
            Assert.Equal(string.Empty, (string?)global["UserId"]);
            var serverLogin = (JsonObject)section["Servers"]!["primary"]!["Logins"]![level.ToString()]!;
            Assert.False((bool?)Assert.Single(serverLogin).Value);
            Assert.False((bool?)global["AllowServerAdmin"]);
        }

        Assert.Equal(60, (int?)section["Discovery"]!["CacheTtlSeconds"]);
        Assert.NotNull(section["Servers"]!["other"]!["MetadataProvider"]);
        Assert.NotNull(section["Servers"]!["other"]!["AnonymizationRules"]);
        Assert.True(migration.AddedOptionCount > 20);

        SqlToAiOptions bound = Bind(migration);
        Assert.All(LevelLogins.Levels, level =>
        {
            Assert.False(bound.Logins.Get(level)!.IsConfigured);
            Assert.False(bound.Servers["primary"].Logins.Get(level)!.IsConfigured);
            Assert.Null(LevelLogins.Resolve(bound, "primary", bound.Servers["primary"], level));
        });
        Assert.Equal(NamedServerOptions.DefaultExcludedDatabases, bound.Servers["other"].EffectiveExcludedDatabases);
    }

    [Fact]
    public void OldFile_ReportsRemovedKeysAndGrants_WithoutSecrets()
    {
        SettingsMigration migration = PlanOld();

        Assert.Contains("SqlToAi:Servers:primary:UserId", migration.RemovedKeys);
        Assert.Contains("SqlToAi:Servers:primary:Password", migration.RemovedKeys);
        Assert.Contains("SqlToAi:Servers:primary:IntegratedSecurity", migration.RemovedKeys);
        Assert.Contains("SqlToAi:Servers:other:Password", migration.RemovedKeys);
        Assert.Contains("SqlToAi:Databases", migration.RemovedKeys);
        Assert.Equivalent(
            new[] { new RemovedGrant("ReadWrite", "primary/AppDb"), new RemovedGrant("ReadOnly", "primary/Reports"), new RemovedGrant("ReadOnly", "other/Crm") },
            migration.RemovedGrants);

        string report = new SettingsMigrationReport(Path, Path + ".bak-20260101000000", migration).Format();
        Assert.Contains(Path + ".bak-20260101000000", report, StringComparison.Ordinal);
        Assert.Contains("ReadOnly: primary/Reports, other/Crm", report, StringComparison.Ordinal);
        Assert.Contains("ReadWrite: primary/AppDb", report, StringComparison.Ordinal);
        Assert.Contains("SqlToAi:Logins", report, StringComparison.Ordinal);
        Assert.DoesNotContain("marker", report, StringComparison.Ordinal);
        Assert.DoesNotContain("marker", Encoding.UTF8.GetString(migration.Bytes), StringComparison.Ordinal);
    }

    [Fact]
    public void MigratedFile_NeedsNoFurtherChange()
    {
        SettingsMigration migration = PlanOld();

        Assert.Null(SettingsMigrator.Plan(migration.Bytes, Path));
    }

    [Fact]
    public void CompleteFile_NeedsNoChange()
    {
        Assert.Null(SettingsMigrator.Plan(Encoding.UTF8.GetBytes(SettingsFiles.Complete()), Path));
    }

    [Fact]
    public void MigratedFile_BindsToTheSameValuesAsTheTemplateDefaults()
    {
        SettingsMigration migration = SettingsMigrator.Plan("""{"SqlToAi":{"Servers":{"x":{"Server":"host"}}}}"""u8, Path)!;

        SqlToAiOptions bound = Bind(migration);
        SqlToAiOptions minimal = BindJson("""{"SqlToAi":{"Servers":{"x":{"Server":"host"}}}}""");

        Assert.Equal(minimal.Servers["x"].EffectiveExcludedDatabases, bound.Servers["x"].EffectiveExcludedDatabases);
        Assert.Equal(minimal.QueryExecution.MaxRowLimit, bound.QueryExecution.MaxRowLimit);
        Assert.Equal(minimal.Discovery.CacheTtlSeconds, bound.Discovery.CacheTtlSeconds);
        Assert.Equal(minimal.Anonymizer.Tokenization.Prefix, bound.Anonymizer.Tokenization.Prefix);
        Assert.Contains("§§§", Encoding.UTF8.GetString(migration.Bytes), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"SqlToAi":{"Servers":{}}}""")]
    [InlineData("""{"SqlToAi":{}}""")]
    [InlineData("{}")]
    public void FileWithoutServers_GetsNoServerAdded(string json)
    {
        SettingsMigration migration = SettingsMigrator.Plan(Encoding.UTF8.GetBytes(json), Path)!;
        var section = (JsonObject)Parse(migration)["SqlToAi"]!;

        Assert.True(section["Servers"] is null or JsonObject { Count: 0 });
        Assert.NotNull(section["Logins"]);
    }

    [Fact]
    public void OtherAliasNames_ReceiveTheServerSchema_AndNoPrimaryIsAdded()
    {
        SettingsMigration migration = SettingsMigrator.Plan("""{"SqlToAi":{"Servers":{"alpha":{"Server":"a"},"Beta-2":{"Server":"b"}}}}"""u8, Path)!;
        var servers = (JsonObject)Parse(migration)["SqlToAi"]!["Servers"]!;

        Assert.Equal(["alpha", "Beta-2"], servers.Select(pair => pair.Key));
        Assert.All(servers, pair => Assert.NotNull(pair.Value!["Logins"]!["ReadWrite"]));
    }

    [Fact]
    public void ExistingValues_AreNeverOverwritten()
    {
        const string json = """
            {"SqlToAi":{
              "Logins":{"ReadOnly":{"UserId":"reader","Password":"p"}},
              "Servers":{"a":{"Server":"x","TrustServerCertificate":true,"ExcludedDatabases":["Keep"],
                "Logins":{"ReadOnly":{"Enabled":false},"ReadWrite":{"UserId":"w","Password":"p"}}}}}}
            """;

        SettingsMigration migration = SettingsMigrator.Plan(Encoding.UTF8.GetBytes(json), Path)!;
        var section = (JsonObject)Parse(migration)["SqlToAi"]!;
        var server = (JsonObject)section["Servers"]!["a"]!;

        Assert.Equal("reader", (string?)section["Logins"]!["ReadOnly"]!["UserId"]);
        Assert.True((bool?)section["Logins"]!["ReadOnly"]!["Enabled"]);
        Assert.False((bool?)section["Logins"]!["ReadOnly"]!["IntegratedSecurity"]);
        Assert.True((bool?)server["TrustServerCertificate"]);
        Assert.Equal(["Keep"], server["ExcludedDatabases"]!.AsArray().Select(item => (string?)item));
        Assert.False((bool?)server["Logins"]!["ReadOnly"]!["Enabled"]);
        Assert.Null(server["Logins"]!["ReadOnly"]!["UserId"]);
        Assert.Equal("w", (string?)server["Logins"]!["ReadWrite"]!["UserId"]);
        var schemaOnly = (JsonObject)server["Logins"]!["SchemaOnly"]!;
        Assert.Equal(nameof(LevelLoginOptions.AllowServerAdmin), Assert.Single(schemaOnly).Key);
    }

    [Fact]
    public void KeysAreMatchedCaseInsensitively_LikeTheConfigurationBinder()
    {
        SettingsMigration migration = SettingsMigrator.Plan("""{"sqltoai":{"servers":{"A":{"server":"x","password":"secret-marker"}},"databases":{"readonly":["A/Db"]}}}"""u8, Path)!;

        Assert.Contains("SqlToAi:Servers:A:Password", migration.RemovedKeys);
        Assert.Contains("SqlToAi:Databases", migration.RemovedKeys);
        Assert.Equal([new RemovedGrant("ReadOnly", "A/Db")], migration.RemovedGrants);
        string text = Encoding.UTF8.GetString(migration.Bytes);
        Assert.DoesNotContain("secret-marker", text, StringComparison.Ordinal);
        Assert.Single(JsonNode.Parse(text)!.AsObject());
    }

    [Fact]
    public void NonObjectSection_IsLeftToValidation()
    {
        Assert.Null(SettingsMigrator.Plan("""{"SqlToAi":"text"}"""u8, Path));
        Assert.Null(SettingsMigrator.Plan("[]"u8, Path));
    }

    [Theory]
    [InlineData("""{"SqlToAi":{"Servers":{"a":{"Server":"x"}}},"sqltoai":{"Servers":{"b":{"Server":"y"}}}}""")]
    [InlineData("""{ invalid""")]
    public void AmbiguousOrInvalidJson_IsRejectedWithGuidance(string json)
    {
        var exception = Assert.Throws<ConfigurationStartupException>(() => SettingsMigrator.Plan(Encoding.UTF8.GetBytes(json), Path));

        Assert.Contains(Path, exception.Message, StringComparison.Ordinal);
        Assert.Contains("manually", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Persist_WritesBackupOfTheOriginalAndReplacesTheFile()
    {
        using var temp = TestTempDirectory.Create();
        string file = temp.CreateFile("appsettings.json", OldSettings);
        byte[] original = File.ReadAllBytes(file);

        SettingsMigrationReport report = SettingsMigrator.Persist(file)!;

        Assert.Equal(file, report.SettingsPath);
        Assert.Matches(@"appsettings\.json\.bak-\d{14}(-\d+)?$", report.BackupPath);
        Assert.Equal(Directory.GetParent(file)!.FullName, System.IO.Path.GetDirectoryName(report.BackupPath));
        Assert.Equal(original, File.ReadAllBytes(report.BackupPath));
        Assert.Equal(report.Migration.Bytes, File.ReadAllBytes(file));
        Assert.Contains("// user comment", File.ReadAllText(report.BackupPath), StringComparison.Ordinal);
        Assert.DoesNotContain("// user comment", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.Equal(2, Directory.GetFiles(temp.DirectoryPath).Length);
        Assert.Empty(Directory.GetFiles(temp.DirectoryPath, "*.tmp-*"));
    }

    [Fact]
    public void Persist_IsIdempotent()
    {
        using var temp = TestTempDirectory.Create();
        string file = temp.CreateFile("appsettings.json", OldSettings);
        Assert.NotNull(SettingsMigrator.Persist(file));
        byte[] migrated = File.ReadAllBytes(file);

        Assert.Null(SettingsMigrator.Persist(file));

        Assert.Equal(migrated, File.ReadAllBytes(file));
        Assert.Single(Directory.GetFiles(temp.DirectoryPath, "*.bak-*"));
    }

    [Fact]
    public void Persist_KeepsBackupsDistinctWhenRunTwiceWithinOneSecond()
    {
        using var temp = TestTempDirectory.Create();
        string file = temp.CreateFile("appsettings.json", OldSettings);
        SettingsMigrationReport first = SettingsMigrator.Persist(file)!;
        File.WriteAllText(file, OldSettings);

        SettingsMigrationReport second = SettingsMigrator.Persist(file)!;

        Assert.NotEqual(first.BackupPath, second.BackupPath);
        Assert.Equal(2, Directory.GetFiles(temp.DirectoryPath, "*.bak-*").Length);
    }

    [Fact]
    public void Persist_WriteFailure_LeavesTheFileUntouchedAndLeavesNoLeftovers()
    {
        using var temp = TestTempDirectory.Create();
        string file = temp.CreateFile("appsettings.json", OldSettings);
        byte[] original = File.ReadAllBytes(file);
        File.SetAttributes(file, FileAttributes.ReadOnly);

        var exception = Assert.Throws<ConfigurationStartupException>(() => SettingsMigrator.Persist(file));

        Assert.Contains(file, exception.Message, StringComparison.Ordinal);
        Assert.Contains("could not write", exception.Message, StringComparison.Ordinal);
        Assert.Contains("manually", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("marker", exception.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.Equal([file], Directory.GetFiles(temp.DirectoryPath));
    }

    private static SqlToAiOptions Bind(SettingsMigration migration) => BindJson(Encoding.UTF8.GetString(migration.Bytes));

    private static SqlToAiOptions BindJson(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        IConfigurationRoot configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return configuration.GetSection("SqlToAi").Get<SqlToAiOptions>()!;
    }
}
