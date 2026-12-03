using LocalDependencyCache.Core;
using NuGet.Versioning;

namespace LocalDependencyCache.Tests;

public sealed class DependencyResolutionTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "LocalDependencyCache.Tests", Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;

    public DependencyResolutionTests()
    {
        _databasePath = Path.Combine(_rootPath, "cache.sqlite");
        var cache = new SqlitePackageCache(_databasePath);
        cache.Initialize();
        cache.UpsertPackages(new[]
        {
            Package("Az.Accounts", "5.5.5"),
            Package("Az.Compute", "1.0.0",
                "Az.Accounts:[5.5.5, ):|Az.Storage:[1.10.0, 1.10.0]:|EntraIDAccessToken:(, ):|Framework.Dep:[1.0, ):net45")
        });
    }

    [Theory]
    [InlineData("", null, false, null, false)]
    [InlineData("*", null, false, null, false)]
    [InlineData("(, )", null, false, null, false)]
    [InlineData("[1.0.0, )", "1.0.0", true, null, false)]
    [InlineData("1.0", "1.0.0", true, null, false)]
    [InlineData("[1.0, 2.0)", "1.0.0", true, "2.0.0", false)]
    [InlineData("(1.0, 2.0]", "1.0.0", false, "2.0.0", true)]
    [InlineData("(, 2.0]", null, false, "2.0.0", true)]
    [InlineData("[1.2.3]", "1.2.3", true, "1.2.3", true)]
    [InlineData("[1.2.3, 1.2.3]", "1.2.3", true, "1.2.3", true)]
    public void Range_parser_handles_gallery_and_nuget_forms(string raw, string? min, bool includeMin, string? max, bool includeMax)
    {
        Assert.True(VersionRangeParser.TryParse(raw, out var range));
        Assert.Equal(min, range.MinVersion?.ToNormalizedString());
        Assert.Equal(max, range.MaxVersion?.ToNormalizedString());
        if (min is not null)
        {
            Assert.Equal(includeMin, range.IsMinInclusive);
        }

        if (max is not null)
        {
            Assert.Equal(includeMax, range.IsMaxInclusive);
        }
    }

    [Theory]
    [InlineData("not-a-range")]
    [InlineData("[2.0, 1.0]")]
    [InlineData("[1.0")]
    public void Range_parser_rejects_invalid_ranges(string raw)
    {
        Assert.False(VersionRangeParser.TryParse(raw, out _));
        Assert.Null(VersionRangeParser.Parse(raw));
    }

    [Theory]
    [InlineData("[1.0, 2.0)", "1.0", true)]
    [InlineData("[1.0, 2.0)", "1.9.9", true)]
    [InlineData("[1.0, 2.0)", "2.0.0", false)]
    [InlineData("(1.0, 2.0]", "1.0.0", false)]
    [InlineData("(1.0, 2.0]", "2.0", true)]
    [InlineData("[1.2.3]", "1.2.3.0", true)]
    [InlineData("1.10", "1.9", false)]
    public void Range_satisfaction_uses_semantic_version_rules(string raw, string version, bool expected)
    {
        Assert.True(VersionRangeParser.TryParse(raw, out var range));
        Assert.Equal(expected, range.Satisfies(NuGetVersion.Parse(version)));
    }

    [Fact]
    public void Dependency_entries_parse_gallery_format()
    {
        var entries = DependencyEntry.ParseMany("A:[1.0, ):|B:(, ):|C:[2.0, 2.0]:|D:[3.0, ):net45").ToList();

        Assert.Equal(new[] { "A", "B", "C", "D" }, entries.Select(entry => entry.Id));
        Assert.True(entries[1].IsAny);
        Assert.True(entries[2].IsExact);
        Assert.Equal("[3.0, )", entries[3].RawVersionRange);
        Assert.Equal("3.0.0", entries[3].MinVersion);
        Assert.False(entries[3].IsAny);
    }

    [Fact]
    public void Declared_dependencies_are_stored_with_their_ranges()
    {
        Assert.Equal(new[]
        {
            "Az.Accounts [5.5.5, )",
            "Az.Storage [1.10.0, 1.10.0]",
            "EntraIDAccessToken (, )",
            "Framework.Dep [1.0, )"
        }, CacheDatabase.Dependencies(_databasePath, "az.compute", "1.0.0"));
        Assert.Empty(CacheDatabase.Dependencies(_databasePath, "Az.Accounts", "5.5.5"));
    }

    [Fact]
    public void Version_strings_sort_by_semantic_version()
    {
        Assert.Equal(new[] { "1.9.0", "1.10.0-beta", "1.10.0", "2.0.0", "not-a-version" },
            new[] { "2.0.0", "not-a-version", "1.10.0", "1.9.0", "1.10.0-beta" }.Order(VersionStringComparer.Instance));
    }

    private static PackageEntry Package(string id, string version, string? dependencies = null)
        => PackageEntry.Create(id, version, version, null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, version.Contains('-'), Array.Empty<string>(), dependencies);

    public void Dispose()
        => Directory.Delete(_rootPath, recursive: true);
}
