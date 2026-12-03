using System.Text;
using System.Xml;
using LocalDependencyCache.Core;
using Microsoft.Data.Sqlite;

namespace LocalDependencyCache.Tests;

/// <summary>
/// The SQL PSResourceGet runs against the published cache (DependencyCacheQuery.cs in PowerShell/PSResourceGet),
/// copied verbatim. A failure here means a schema change would break PSResourceGet: update both repositories and
/// bump <see cref="CacheSchema.Version"/> together.
/// </summary>
public sealed class PSResourceGetContractTests : IDisposable
{
    private const int PSResourceGetSupportedSchemaVersion = 2;

    private const string TypeFilter = @"
            AND ($type = 0
                OR ($type = 1 AND NOT EXISTS (SELECT 1 FROM package_tags pt JOIN tags t ON t.tag_key = pt.tag_key
                                              WHERE pt.package_key = p.package_key AND t.tag_value LIKE '%PSScript%'))
                OR ($type = 2 AND EXISTS (SELECT 1 FROM package_tags pt JOIN tags t ON t.tag_key = pt.tag_key
                                          WHERE pt.package_key = p.package_key AND t.tag_value LIKE '%PSScript%')))";

    private const string SchemaVersionSql = "SELECT state_value FROM sync_state WHERE state_key = 'schema_version';";

    private static string FindLatestSql(string latestColumn) =>
        $@"SELECT p.version, p.entry_xml
           FROM package_ids pi
           JOIN packages p ON p.package_id_key = pi.package_id_key
           WHERE pi.package_id = $name AND p.{latestColumn} = 1 AND p.entry_xml IS NOT NULL {TypeFilter}
           LIMIT 1;";

    private const string FindVersionSql =
        $@"SELECT p.version, p.entry_xml
           FROM package_ids pi
           JOIN packages p ON p.package_id_key = pi.package_id_key
           WHERE pi.package_id = $name AND p.normalized_version = $version COLLATE NOCASE AND p.entry_xml IS NOT NULL {TypeFilter}
           LIMIT 1;";

    // PSResourceGet wraps cached entries in this element and parses them with its V2 response parser.
    private const string FeedStart = "<?xml version=\"1.0\" encoding=\"utf-8\"?><feed xmlns=\"http://www.w3.org/2005/Atom\" xmlns:d=\"http://schemas.microsoft.com/ado/2007/08/dataservices\" xmlns:m=\"http://schemas.microsoft.com/ado/2007/08/dataservices/metadata\">";

    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "LocalDependencyCache.Tests", Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;

    public PSResourceGetContractTests()
    {
        const string feed = """
<?xml version="1.0" encoding="utf-8"?>
<feed xml:base="https://www.powershellgallery.com/api/v2" xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">
  <entry><content type="application/xml"><m:properties>
    <d:Id>Sample.Module</d:Id><d:Version>2.0.0-preview1</d:Version><d:NormalizedVersion>2.0.0-preview1</d:NormalizedVersion>
    <d:IsPrerelease>true</d:IsPrerelease><d:IsLatestVersion>false</d:IsLatestVersion><d:IsAbsoluteLatestVersion>true</d:IsAbsoluteLatestVersion>
    <d:Tags>PSModule</d:Tags><d:Description>Preview.</d:Description>
  </m:properties></content></entry>
  <entry><content type="application/xml"><m:properties>
    <d:Id>Sample.Module</d:Id><d:Version>1.2</d:Version><d:NormalizedVersion>1.2.0</d:NormalizedVersion>
    <d:IsPrerelease>false</d:IsPrerelease><d:IsLatestVersion>true</d:IsLatestVersion><d:IsAbsoluteLatestVersion>false</d:IsAbsoluteLatestVersion>
    <d:Tags>PSModule PSCommand_Get-Sample</d:Tags><d:Description>Line one.&#xD;
Line two.</d:Description>
  </m:properties></content></entry>
  <entry><content type="application/xml"><m:properties>
    <d:Id>Sample.Script</d:Id><d:Version>1.0.0</d:Version><d:NormalizedVersion>1.0.0</d:NormalizedVersion>
    <d:IsPrerelease>false</d:IsPrerelease><d:IsLatestVersion>true</d:IsLatestVersion><d:IsAbsoluteLatestVersion>true</d:IsAbsoluteLatestVersion>
    <d:Tags>PSScript</d:Tags>
  </m:properties></content></entry>
</feed>
""";

        _databasePath = Path.Combine(_rootPath, "cache.sqlite");
        var cache = new SqlitePackageCache(_databasePath);
        cache.Initialize();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(feed));
        cache.UpsertPackages(GalleryFeedParser.ParsePackages(stream), new Dictionary<string, string>
        {
            [PackageCacheSyncService.SchemaVersionStateKey] = CacheSchema.Version.ToString()
        });
    }

    [Fact]
    public void Schema_version_is_one_PSResourceGet_supports()
    {
        Assert.Equal(PSResourceGetSupportedSchemaVersion, CacheSchema.Version);
        Assert.Equal(CacheSchema.Version.ToString(), Scalar(SchemaVersionSql));
    }

    [Fact]
    public void Latest_lookups_use_the_gallery_flags()
    {
        Assert.Equal("1.2", Find(FindLatestSql("is_latest_version"), "sample.module", type: 0).Version);
        Assert.Equal("2.0.0-preview1", Find(FindLatestSql("is_absolute_latest_version"), "Sample.Module", type: 0).Version);
        Assert.Null(Find(FindLatestSql("is_latest_version"), "Missing.Module", type: 0));
    }

    [Fact]
    public void Exact_lookups_match_the_normalized_version()
    {
        Assert.Equal("1.2", Find(FindVersionSql, "Sample.Module", type: 0, version: "1.2.0").Version);
        Assert.Equal("2.0.0-preview1", Find(FindVersionSql, "Sample.Module", type: 0, version: "2.0.0-PREVIEW1").Version);
        Assert.Null(Find(FindVersionSql, "Sample.Module", type: 0, version: "1.2"));
    }

    [Fact]
    public void Type_filter_separates_modules_and_scripts()
    {
        Assert.NotNull(Find(FindLatestSql("is_latest_version"), "Sample.Module", type: 1));
        Assert.Null(Find(FindLatestSql("is_latest_version"), "Sample.Module", type: 2));
        Assert.NotNull(Find(FindLatestSql("is_latest_version"), "Sample.Script", type: 2));
        Assert.Null(Find(FindLatestSql("is_latest_version"), "Sample.Script", type: 1));
    }

    [Fact]
    public void Entry_xml_parses_like_a_gallery_response()
    {
        var entryXml = Find(FindLatestSql("is_latest_version"), "Sample.Module", type: 0)!.EntryXml;

        // PSResourceGet loads the wrapped response with XmlDocument and selects entries by tag name.
        var document = new XmlDocument();
        document.LoadXml(FeedStart + entryXml + "</feed>");
        var entry = Assert.Single(document.GetElementsByTagName("entry").Cast<XmlElement>());
        var properties = entry.GetElementsByTagName("m:properties").Cast<XmlElement>().Single();
        Assert.Equal("Sample.Module", properties["d:Id"]!.InnerText);
        Assert.Equal("Line one.\r\nLine two.", properties["d:Description"]!.InnerText);
    }

    private CachedEntry? Find(string sql, string name, int type, string? version = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$type", type);
        if (version is not null)
        {
            command.Parameters.AddWithValue("$version", version);
        }

        using var reader = command.ExecuteReader();
        return reader.Read() ? new CachedEntry(reader.GetString(0), reader.GetString(1)) : null;
    }

    private string? Scalar(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose()
        => Directory.Delete(_rootPath, recursive: true);

    private sealed record CachedEntry(string Version, string EntryXml);
}
