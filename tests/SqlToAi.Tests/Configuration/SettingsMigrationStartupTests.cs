using System.Text.Json.Nodes;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Configuration;

public sealed class SettingsMigrationStartupTests
{
    [Fact]
    public async Task OldFile_IsMigratedOnceWithReportOnStderrAndInTheAppLog()
    {
        using var temp = TestTempDirectory.Create();
        string file = temp.CreateFile("user-root/appsettings.json", SettingsMigratorTests.OldSettings);
        string root = temp.GetPath("user-root");

        var first = await UserConfigurationTests.RunAsync(temp, root, "query-help");

        Assert.Equal(0, first.ExitCode);
        Assert.Contains("sql_list_databases", first.Output, StringComparison.Ordinal);
        Assert.Contains("Settings migrated", first.Error, StringComparison.Ordinal);
        Assert.Contains("SqlToAi:Databases", first.Error, StringComparison.Ordinal);
        Assert.Contains("ReadOnly: primary/Reports, other/Crm", first.Error, StringComparison.Ordinal);
        Assert.Contains("SqlToAi:Logins", first.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("marker", first.Error, StringComparison.Ordinal);
        string backup = Assert.Single(Directory.GetFiles(root, "appsettings.json.bak-*"));
        Assert.Contains(backup, first.Error, StringComparison.Ordinal);
        Assert.Equal(SettingsMigratorTests.OldSettings, await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken));

        string migrated = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("marker", migrated, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Databases\"", migrated, StringComparison.Ordinal);
        Assert.Contains("\"Unknown\"", migrated, StringComparison.Ordinal);

        string appLog = string.Concat(Directory.GetFiles(temp.GetPath("logs"), "app-*.log", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.Contains("Settings migrated", appLog, StringComparison.Ordinal);
        Assert.DoesNotContain("marker", appLog, StringComparison.Ordinal);

        byte[] before = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        var second = await UserConfigurationTests.RunAsync(temp, root, "query-help");

        Assert.Equal(0, second.ExitCode);
        Assert.Empty(second.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
        Assert.Single(Directory.GetFiles(root, "appsettings.json.bak-*"));
    }

    [Fact]
    public async Task WriteFailure_StopsStartupWithExitCodeOneAndLeavesTheFileUntouched()
    {
        using var temp = TestTempDirectory.Create();
        string file = temp.CreateFile("user-root/appsettings.json", SettingsMigratorTests.OldSettings);
        string root = temp.GetPath("user-root");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        var result = await UserConfigurationTests.RunAsync(temp, root, "query-help");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains(file, result.Error, StringComparison.Ordinal);
        Assert.Contains("could not write", result.Error, StringComparison.Ordinal);
        Assert.Contains("restart", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("marker", result.Error, StringComparison.Ordinal);
        Assert.Equal(SettingsMigratorTests.OldSettings, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal([file], Directory.GetFiles(root));
    }

    [Fact]
    public async Task InvalidSettings_AreNotRewritten()
    {
        using var temp = TestTempDirectory.Create();
        const string json = """{"SqlToAi":{"Servers":{},"Databases":{"ReadOnly":["a/b"]}}}""";
        string file = temp.CreateFile("user-root/appsettings.json", json);
        string root = temp.GetPath("user-root");

        var result = await UserConfigurationTests.RunAsync(temp, root, "query-help");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("At least one named server", result.Error, StringComparison.Ordinal);
        Assert.Equal(json, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(root, "*.bak-*"));
    }

    public static TheoryData<string, string> RemovedKeyFileCases => new()
    {
        { "databases", """{"SqlToAi":{"Databases":{"ReadOnly":["primary/Db"]}}}""" },
        { "userid", """{"SqlToAi":{"Servers":{"primary":{"UserId":"login-marker"}}}}""" },
        { "password", """{"SqlToAi":{"Servers":{"primary":{"Password":"credential-marker"}}}}""" },
        { "integrated", """{"SqlToAi":{"Servers":{"primary":{"IntegratedSecurity":true}}}}""" },
        { "flattened", """{"SqlToAi:Servers:primary:Password":"credential-marker"}""" }
    };

    [Theory]
    [MemberData(nameof(RemovedKeyFileCases))]
    public async Task RemovedKeysInTheEnvironmentFile_AreRejectedAndNothingIsRewritten(string name, string environmentJson)
    {
        _ = name;
        using var temp = TestTempDirectory.Create();
        string baseJson = SettingsFiles.Complete();
        string baseFile = temp.CreateFile("user-root/appsettings.json", baseJson);
        string environmentFile = temp.CreateFile("user-root/appsettings.StartupTest.json", environmentJson);
        string root = temp.GetPath("user-root");

        var result = await UserConfigurationTests.RunAsync(temp, root, "query-help");

        AssertRejected(result, baseFile);
        Assert.Contains("Removed configuration section", result.Error, StringComparison.Ordinal);
        Assert.Contains(environmentFile, result.Error, StringComparison.Ordinal);
        Assert.Equal(baseJson, await File.ReadAllTextAsync(baseFile, TestContext.Current.CancellationToken));
        Assert.Equal(environmentJson, await File.ReadAllTextAsync(environmentFile, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(root, "*.bak-*"));
    }

    [Fact]
    public async Task FlattenedRemovedKeyInTheBaseFile_IsRejectedInsteadOfMigrated()
    {
        using var temp = TestTempDirectory.Create();
        const string json = """{"SqlToAi":{"Servers":{"primary:Password":"credential-marker"}}}""";
        string file = temp.CreateFile("user-root/appsettings.json", json);

        var result = await UserConfigurationTests.RunAsync(temp, temp.GetPath("user-root"), "query-help");

        AssertRejected(result, file);
        Assert.Contains("Removed configuration section", result.Error, StringComparison.Ordinal);
        Assert.Equal(json, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    public static TheoryData<string, string> RemovedEnvironmentVariableCases => new()
    {
        { "SqlToAi__Databases__ReadOnly__0", "SqlToAi:Databases" },
        { "SqlToAi__Databases__CacheTtlSeconds", "SqlToAi:Databases" },
        { "SqlToAi__Servers__primary__UserId", "SqlToAi:Servers:<alias>:UserId" },
        { "SqlToAi__Servers__primary__Password", "SqlToAi:Servers:<alias>:Password" },
        { "sqltoai:servers:Other:integratedsecurity", "SqlToAi:Servers:<alias>:IntegratedSecurity" }
    };

    [Theory]
    [MemberData(nameof(RemovedEnvironmentVariableCases))]
    public async Task RemovedKeysInEnvironmentVariables_AreRejectedWithoutDisclosingTheValue(string variable, string expected)
    {
        using var temp = TestTempDirectory.Create();
        string baseJson = SettingsFiles.Complete();
        string baseFile = temp.CreateFile("user-root/appsettings.json", baseJson);

        var result = await UserConfigurationTests.RunAsync(temp, temp.GetPath("user-root"), "query-help",
            new Dictionary<string, string?> { [variable] = "secret-marker" });

        AssertRejected(result, baseFile);
        Assert.Contains($"Removed configuration environment setting '{expected}'", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-marker", result.Error, StringComparison.Ordinal);
        Assert.Equal(baseJson, await File.ReadAllTextAsync(baseFile, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(temp.GetPath("user-root"), "*.bak-*"));
    }

    public static TheoryData<string, string> UnknownLevelFileCases => new()
    {
        { "global", """{"SqlToAi":{"Servers":{"primary":{"Server":"h"}},"Logins":{"Admin":{"UserId":"u","Password":"p"}}}}""" },
        { "server", """{"SqlToAi":{"Servers":{"primary":{"Server":"h","Logins":{"ReadOnlyy":{"UserId":"u","Password":"p"}}}}}}""" }
    };

    [Theory]
    [MemberData(nameof(UnknownLevelFileCases))]
    public async Task UnknownLevelKey_InTheBaseFile_FailsAtStartupWithoutRewriting(string name, string json)
    {
        _ = name;
        using var temp = TestTempDirectory.Create();
        string file = temp.CreateFile("user-root/appsettings.json", json);

        var result = await UserConfigurationTests.RunAsync(temp, temp.GetPath("user-root"), "query-help");

        AssertRejected(result, file);
        Assert.Contains("Unknown access level", result.Error, StringComparison.Ordinal);
        Assert.Contains("SchemaOnly, ReadOnlyAnonymized, ReadOnly, ReadWriteAnonymized, ReadWrite", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("\"p\"", result.Error, StringComparison.Ordinal);
        Assert.Equal(json, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnknownLevelKey_InTheEnvironmentFile_FailsAtStartup()
    {
        using var temp = TestTempDirectory.Create();
        string baseFile = temp.CreateFile("user-root/appsettings.json", SettingsFiles.Complete());
        temp.CreateFile("user-root/appsettings.StartupTest.json", """{"SqlToAi":{"Servers":{"primary":{"Logins":{"Root":{"UserId":"u"}}}}}}""");

        var result = await UserConfigurationTests.RunAsync(temp, temp.GetPath("user-root"), "query-help");

        AssertRejected(result, baseFile);
        Assert.Contains("Unknown access level 'Root' under 'SqlToAi:Servers:primary:Logins'", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SqlToAi__Logins__Admin__UserId", "SqlToAi:Logins")]
    [InlineData("SqlToAi__Servers__primary__Logins__Other__Password", "SqlToAi:Servers:primary:Logins")]
    public async Task UnknownLevelKey_InAnEnvironmentVariable_FailsAtStartup(string variable, string parent)
    {
        using var temp = TestTempDirectory.Create();
        string baseFile = temp.CreateFile("user-root/appsettings.json", SettingsFiles.Complete());

        var result = await UserConfigurationTests.RunAsync(temp, temp.GetPath("user-root"), "query-help",
            new Dictionary<string, string?> { [variable] = "secret-marker" });

        AssertRejected(result, baseFile);
        Assert.Contains($"under '{parent}'", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-marker", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LevelKeysAreAcceptedCaseInsensitively()
    {
        using var temp = TestTempDirectory.Create();
        string json = SettingsFiles.Complete(customize: root =>
        {
            var logins = (JsonObject)root["SqlToAi"]!["Logins"]!;
            JsonNode readOnly = logins["ReadOnly"]!.DeepClone();
            logins.Remove("ReadOnly");
            logins["readonly"] = readOnly;
        });
        temp.CreateFile("user-root/appsettings.json", json);

        var result = await UserConfigurationTests.RunAsync(temp, temp.GetPath("user-root"), "query-help");

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
    }

    private static void AssertRejected(UserConfigurationTests.ProcessResult result, string baseFile)
    {
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains(baseFile, result.Error, StringComparison.Ordinal);
        Assert.Contains("manually", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("restart", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credential-marker", result.Error, StringComparison.Ordinal);
    }
}
