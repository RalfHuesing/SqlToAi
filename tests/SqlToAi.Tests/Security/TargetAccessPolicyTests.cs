using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Security;
using Xunit;

namespace SqlToAi.Tests.Security;

public sealed class TargetAccessPolicyTests
{
    private const AccessLevel RW = AccessLevel.ReadWrite;
    private const AccessLevel RWA = AccessLevel.ReadWriteAnonymized;
    private const AccessLevel RO = AccessLevel.ReadOnly;
    private const AccessLevel ROA = AccessLevel.ReadOnlyAnonymized;
    private const AccessLevel SO = AccessLevel.SchemaOnly;
    private const AccessLevel None = AccessLevel.None;

    public static TheoryData<AccessLevel[], AccessLevel> Combinations => new()
    {
        { [], None },
        { [RW], RW },
        { [RWA], RWA },
        { [RO], RO },
        { [ROA], ROA },
        { [SO], SO },
        { [RW, RWA], RWA },
        { [RW, RO], RO },
        { [RWA, RO], ROA },
        { [RW, RWA, RO], ROA },
        { [RO, ROA], ROA },
        { [RW, ROA], ROA },
        { [RWA, ROA], ROA },
        { [RW, RWA, RO, ROA], ROA },
        { [RW, SO], SO },
        { [RWA, RO, ROA, SO], SO },
        { [RW, RWA, RO, ROA, SO], SO }
    };

    [Theory]
    [MemberData(nameof(Combinations))]
    public void Combine_ShouldKeepTheMostRestrictiveLevel(AccessLevel[] granted, AccessLevel expected)
    {
        Assert.Equal(expected, TargetAccessPolicy.Combine(granted));
        Assert.Equal(expected, TargetAccessPolicy.Combine([.. granted.Reverse()]));
    }

    [Theory]
    [InlineData(AccessLevel.ReadWrite, AccessLevel.ReadOnly, AccessLevel.None)]
    [InlineData(AccessLevel.ReadWrite, AccessLevel.SchemaOnly, AccessLevel.None)]
    [InlineData(AccessLevel.ReadWrite, AccessLevel.ReadWriteAnonymized, AccessLevel.None)]
    [InlineData(AccessLevel.ReadOnly, AccessLevel.ReadWrite, AccessLevel.ReadOnly)]
    [InlineData(AccessLevel.ReadOnly, AccessLevel.ReadWriteAnonymized, AccessLevel.None)]
    [InlineData(AccessLevel.ReadOnlyAnonymized, AccessLevel.ReadWrite, AccessLevel.ReadOnlyAnonymized)]
    [InlineData(AccessLevel.SchemaOnly, AccessLevel.ReadWrite, AccessLevel.SchemaOnly)]
    [InlineData(AccessLevel.SchemaOnly, AccessLevel.ReadOnlyAnonymized, AccessLevel.SchemaOnly)]
    public void Combine_ShouldDenyWhenAFailedLevelCouldChangeTheOutcome(AccessLevel granted, AccessLevel failed, AccessLevel expected)
    {
        Assert.Equal(expected, TargetAccessPolicy.Combine([granted], [failed]));
    }

    [Fact]
    public void Combine_ShouldStayNone_WhenNothingIsGranted()
    {
        Assert.Equal(None, TargetAccessPolicy.Combine([], [SO, RW]));
    }

    [Fact]
    public void Combine_ShouldBehaveLikeThePlainOverload_WithoutFailures()
    {
        Assert.Equal(TargetAccessPolicy.Combine([RO, RWA]), TargetAccessPolicy.Combine([RO, RWA], []));
    }

    [Theory]
    [InlineData("master", true)]
    [InlineData("MSDB", true)]
    [InlineData("Model", true)]
    [InlineData("tempdb", true)]
    [InlineData("AppDb", false)]
    public void IsExcluded_ShouldApplyTheDefaultSystemDatabases(string database, bool excluded)
    {
        Assert.Equal(excluded, TargetAccessPolicy.IsExcluded(new NamedServerOptions(), database));
    }

    [Fact]
    public void IsExcluded_ShouldKeepTheSystemDatabasesExcluded_WhenAdditionalPatternsAreConfigured()
    {
        var server = new NamedServerOptions { ExcludedDatabases = ["Private*"] };

        Assert.True(TargetAccessPolicy.IsExcluded(server, "PrivateData"));
        Assert.True(TargetAccessPolicy.IsExcluded(server, "master"));
    }

    [Fact]
    public void IsExcluded_ShouldExposeTheSystemDatabases_OnlyWhenTheSwitchIsOff()
    {
        var server = new NamedServerOptions { ExcludeSystemDatabases = false, ExcludedDatabases = ["Private*"] };

        Assert.True(TargetAccessPolicy.IsExcluded(server, "PrivateData"));
        Assert.False(TargetAccessPolicy.IsExcluded(server, "master"));
        Assert.False(TargetAccessPolicy.IsExcluded(server, "tempdb"));
    }
}
