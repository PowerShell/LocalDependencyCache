using Microsoft.Data.Sqlite;

namespace LocalDependencyCache.Tests;

/// <summary>
/// Read-only SQL helpers for asserting on a cache database in tests.
/// </summary>
internal static class CacheDatabase
{
    public static string[] Versions(string databasePath, string packageId)
        => Query(databasePath, """
            SELECT p.version FROM packages p JOIN package_ids pi ON pi.package_id_key = p.package_id_key
            WHERE pi.package_id = $a ORDER BY p.package_key;
            """, packageId);

    public static string[] PackagesWithTag(string databasePath, string tag)
        => Query(databasePath, """
            SELECT DISTINCT pi.package_id FROM tags t
            JOIN package_tags pt ON pt.tag_key = t.tag_key
            JOIN packages p ON p.package_key = pt.package_key
            JOIN package_ids pi ON pi.package_id_key = p.package_id_key
            WHERE t.tag_value = $a ORDER BY pi.package_id;
            """, tag);

    /// <summary>Dependencies of one version, as "Id Range".</summary>
    public static string[] Dependencies(string databasePath, string packageId, string version)
        => Query(databasePath, """
            SELECT d.dependency_id || ' ' || d.version_range_raw FROM dependencies d
            JOIN packages p ON p.package_key = d.package_key
            JOIN package_ids pi ON pi.package_id_key = p.package_id_key
            WHERE pi.package_id = $a AND p.version = $b ORDER BY d.dependency_id;
            """, packageId, version);

    private static string[] Query(string databasePath, string sql, string a, string? b = null)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$a", a);
        command.Parameters.AddWithValue("$b", (object?)b ?? DBNull.Value);

        using var reader = command.ExecuteReader();
        var results = new List<string>();
        while (reader.Read())
        {
            results.Add(reader.GetString(0));
        }

        return results.ToArray();
    }
}
