using LocalDependencyCache.Core;
using Microsoft.Data.Sqlite;

namespace LocalDependencyCache.Tests;

public sealed class SqlitePackageCacheTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "LocalDependencyCache.Tests", Guid.NewGuid().ToString("N"));
    private readonly SqlitePackageCache _cache;

    public SqlitePackageCacheTests()
    {
        var path = Path.Combine(_rootPath, "cache.sqlite");
        _cache = new SqlitePackageCache(path);
        _cache.Initialize();
        _cache.UpsertPackages(new[]
        {
            Package("Sample.Module", "1.0.0", "Azure", "azure", "PSCommand_Get-Thing", "PSDscResource_File"),
            Package("Sample.Module", "2.0.0-preview", "Azure", "PSCommand_Get-Thing"),
            Package("Sample.Module.Tools", "1.0.0", "Networking", "PSDscResource_File"),
            Package("Literal_%", "1.0.0", "O'Brien")
        });
    }

    [Fact]
    public void Package_names_are_stored_once_and_match_case_insensitively()
    {
        Assert.Equal(new[] { "1.0.0", "2.0.0-preview" }, CacheDatabase.Versions(_cache.DatabasePath, "sample.module"));
        Assert.Empty(CacheDatabase.Versions(_cache.DatabasePath, "Sample"));
    }

    [Fact]
    public void Tags_are_kept_deduplicated_and_case_insensitive()
    {
        Assert.Equal(new[] { "Sample.Module" }, CacheDatabase.PackagesWithTag(_cache.DatabasePath, "AZURE"));
        Assert.Equal(new[] { "Sample.Module", "Sample.Module.Tools" }, CacheDatabase.PackagesWithTag(_cache.DatabasePath, "psdscresource_file"));
        Assert.Equal(new[] { "Literal_%" }, CacheDatabase.PackagesWithTag(_cache.DatabasePath, "O'Brien"));
    }

    [Fact]
    public void Upsert_replaces_tags_and_indexes_survive_reinitialization()
    {
        using (var connection = new SqliteConnection($"Data Source={_cache.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE INDEX idx_package_ids_id ON package_ids(package_id);
                CREATE INDEX idx_packages_package_id_key ON packages(package_id_key);
                """;
            command.ExecuteNonQuery();
        }

        _cache.Initialize();
        _cache.UpsertPackages(new[] { Package("Sample.Module", "1.0.0", "Storage") });
        Assert.Equal(new[] { "Sample.Module" }, CacheDatabase.PackagesWithTag(_cache.DatabasePath, "Azure"));
        Assert.Equal(new[] { "Sample.Module" }, CacheDatabase.PackagesWithTag(_cache.DatabasePath, "Storage"));
        Assert.Equal(new[] { "Sample.Module.Tools" }, CacheDatabase.PackagesWithTag(_cache.DatabasePath, "PSDscResource_File"));

        using var connectionAfter = new SqliteConnection($"Data Source={_cache.DatabasePath};Pooling=False");
        connectionAfter.Open();
        using var indexes = connectionAfter.CreateCommand();
        indexes.CommandText = """
            SELECT COUNT(*) FROM sqlite_master WHERE type = 'index'
            AND name IN ('idx_package_ids_id', 'idx_packages_package_id_key');
            """;
        Assert.Equal(0L, indexes.ExecuteScalar());
        indexes.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'idx_package_tags_tag_key';";
        Assert.Equal(1L, indexes.ExecuteScalar());
    }

    private static PackageEntry Package(string id, string version, params string[] tags)
        => PackageEntry.Create(id, version, version, null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, version.Contains('-'), tags, null);

    public void Dispose()
        => Directory.Delete(_rootPath, recursive: true);
}
