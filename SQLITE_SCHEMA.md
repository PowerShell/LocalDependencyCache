# SQLite Schema for LocalDependencyCache

## Purpose

The Azure Function (or local `--run-once` process) generates this SQLite cache
from PowerShell Gallery metadata for the most-downloaded packages and their
dependencies. PSResourceGet downloads and extracts the published ZIP, then
answers exact package lookups locally and falls back to the Gallery otherwise.

This document describes the schema implemented by
`src\LocalDependencyCache.Core\SqlitePackageCache.cs`, not a proposed schema.

## Client queries

PSResourceGet (`DependencyCacheQuery.cs` in PowerShell/PSResourceGet) runs only
exact-name lookups, because the cache holds a subset of the Gallery and a
missing search match would not mean the Gallery has none:

- **Latest version:** the row for the name with `is_latest_version = 1`, or
  `is_absolute_latest_version = 1` when prereleases are included.
- **Exact version:** the row whose `normalized_version` equals the requested
  version's normalized form (case-insensitive).
- **Type filter:** modules have no tag containing `PSScript`; scripts do. This
  mirrors the Gallery's `substringof('PSScript', Tags)` filter.

Each returns `version` and `entry_xml`. PSResourceGet wraps `entry_xml` in an
Atom `<feed>` element and parses it like a Gallery response. Before using a
cache it checks `sync_state.schema_version`.

[PSResourceGetContractTests](tests/LocalDependencyCache.Tests/PSResourceGetContractTests.cs)
runs these queries verbatim against a generated cache. If a schema change breaks
them, update PSResourceGet too and bump `CacheSchema.Version`.

Names and tags use SQLite `NOCASE` (ASCII case-insensitive comparison).

## Stored metadata

Package names are stored once in `package_ids`, independently of their versions.
All nonempty Gallery tags are retained, trimmed, and deduplicated
case-insensitively. A shared tag dictionary avoids repeating tag strings for
each package version.

Only identity/version data, publication/update timestamps, version download
counts, latest-version flags, prerelease status, tags, dependency constraints,
the raw Gallery entry XML, and sync state are persisted. Descriptive fields
(title, authors, description, URLs, release notes, and so on) are not separate
columns; they are available in `entry_xml`.

`entry_xml` is the package's Atom `<entry>` element exactly as the Gallery's V2
OData feed returned it, serialized standalone with the feed's namespace
declarations (default Atom namespace, `d:` and `m:` prefixes). A V2 client such
as PSResourceGet can wrap one or more entries in a `<feed>` element and parse
them with its existing Gallery response parser, so cached results match Gallery
results.

`is_latest_version` and `is_absolute_latest_version` are the Gallery's
`IsLatestVersion` (latest stable) and `IsAbsoluteLatestVersion` (latest,
including prerelease) flags at publish time. Clients use them to answer
"latest version" queries; they are part of the content fingerprint, so a new
release of a cached package republishes the cache.

`version_download_count`, `updated_unix`, and `entry_xml` (which contains both)
are excluded from the content fingerprint because the Gallery refreshes them for
every package on an hourly statistics job (`updated_unix` is that job's
timestamp, not the package's publish date). They are refreshed only when other
cached content changes.

## DDL

```sql
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS package_ids (
    package_id_key INTEGER PRIMARY KEY,
    package_id TEXT NOT NULL COLLATE NOCASE,
    UNIQUE (package_id)
);

CREATE TABLE IF NOT EXISTS packages (
    package_key INTEGER PRIMARY KEY,
    package_id_key INTEGER NOT NULL,
    version TEXT NOT NULL,
    normalized_version TEXT NULL,
    published_unix INTEGER NULL,
    updated_unix INTEGER NULL,
    version_download_count INTEGER NULL,
    is_latest_version INTEGER NOT NULL DEFAULT 0 CHECK (is_latest_version IN (0,1)),
    is_absolute_latest_version INTEGER NOT NULL DEFAULT 0 CHECK (is_absolute_latest_version IN (0,1)),
    entry_xml TEXT NULL,
    is_prerelease INTEGER NOT NULL DEFAULT 0 CHECK (is_prerelease IN (0,1)),
    UNIQUE (package_id_key, version),
    FOREIGN KEY (package_id_key) REFERENCES package_ids(package_id_key)
);

CREATE TABLE IF NOT EXISTS tags (
    tag_key INTEGER PRIMARY KEY,
    tag_value TEXT NOT NULL COLLATE NOCASE,
    is_command_tag INTEGER NOT NULL DEFAULT 0 CHECK (is_command_tag IN (0,1)),
    command_name TEXT NULL,
    UNIQUE (tag_value)
);

CREATE TABLE IF NOT EXISTS package_tags (
    package_key INTEGER NOT NULL,
    tag_key INTEGER NOT NULL,
    PRIMARY KEY (package_key, tag_key),
    FOREIGN KEY (package_key) REFERENCES packages(package_key) ON DELETE CASCADE,
    FOREIGN KEY (tag_key) REFERENCES tags(tag_key) ON DELETE CASCADE
) WITHOUT ROWID;

CREATE TABLE IF NOT EXISTS dependencies (
    package_key INTEGER NOT NULL,
    dependency_id TEXT NOT NULL COLLATE NOCASE,
    version_range_raw TEXT NULL,
    min_version TEXT NULL,
    max_version TEXT NULL,
    include_min INTEGER NOT NULL DEFAULT 0 CHECK (include_min IN (0,1)),
    include_max INTEGER NOT NULL DEFAULT 0 CHECK (include_max IN (0,1)),
    is_exact INTEGER NOT NULL DEFAULT 0 CHECK (is_exact IN (0,1)),
    is_any INTEGER NOT NULL DEFAULT 0 CHECK (is_any IN (0,1)),
    dependency_group TEXT NULL,
    PRIMARY KEY (package_key, dependency_id, version_range_raw),
    FOREIGN KEY (package_key) REFERENCES packages(package_key) ON DELETE CASCADE
) WITHOUT ROWID;

CREATE TABLE IF NOT EXISTS sync_state (
    state_key TEXT PRIMARY KEY,
    state_value TEXT NOT NULL
) WITHOUT ROWID;

CREATE INDEX IF NOT EXISTS idx_package_tags_tag_key
    ON package_tags(tag_key, package_key);
CREATE INDEX IF NOT EXISTS idx_tags_command_name
    ON tags(command_name) WHERE is_command_tag = 1;
CREATE INDEX IF NOT EXISTS idx_dependencies_dep_id
    ON dependencies(dependency_id);
```

In a `WITHOUT ROWID` table, primary-key columns are implicitly `NOT NULL`.
The writer therefore stores an unconstrained dependency's raw range as an empty
string, not `NULL`. `dependency_group` is currently always `NULL`.

## Query paths and indexes

The unique constraint on `package_ids.package_id` provides the name index used
by every client lookup. The unique constraint on `(package_id_key, version)`
provides the package-to-versions lookup; separate indexes on their leading
columns are unnecessary.

`idx_package_tags_tag_key` supports finding packages by tag (used by the type
filter's `PSScript` check and by ad hoc inspection). The mapping's primary key
supports the reverse direction during package updates.

The legacy `is_command_tag`, `command_name`, and command-name index are retained
for schema compatibility.

## Contents, sync state, and rebuilds

The cache contains the latest stable version of the most-downloaded packages
(`TopPackageCount`, 100 by default) plus the versions selected to satisfy their
dependencies, transitively. Every run builds a fresh database, so packages that
leave the top list disappear from the next published cache. All rows are written
in one transaction.

`sync_state` records:

| Key | Value |
|---|---|
| `content_hash` | SHA-256 fingerprint of the cached packages, tags, and dependencies; a run whose fingerprint matches the published cache does not publish |
| `generated_utc` | When the database was built (ISO 8601 UTC) |
| `top_package_count` | How many cached versions came from the top-downloads list |
| `schema_version` | Version of this layout (`CacheSchema.Version`); clients should ignore a cache whose version they do not support |

Dates in package rows are Unix seconds.

Initialization removes redundant `idx_package_ids_id` and
`idx_packages_package_id_key` indexes and adds the reverse tag-mapping index.
The older schema with package names directly in `packages` is reset by the
existing migration code.

## Size tradeoffs and distribution

Names and tags are deduplicated; joins use integer keys; dense mapping,
dependency, and state tables use `WITHOUT ROWID`. Redundant name indexes are
removed, but the reverse tag index intentionally adds space.

`normalized_version`, command helper columns, and raw plus parsed dependency
ranges remain for compatibility and downstream use. This is a compact schema,
not a claim of minimum possible size.

When the content fingerprint changes, the producer runs `PRAGMA optimize`
and `VACUUM`, zips the database, and publishes the ZIP to an immutable,
content-addressed versioned location and a latest alias. For 100 top packages
and their dependencies (about 120 versions) the database is about 3.8 MB and the
ZIP about 0.7 MB, most of it the entry XML. A separate JSON manifest,
written last, contains `artifactUrl`, `version`, `sha256`, `etag`,
`lastModifiedUtc`, and `schemaVersion`. The SHA-256 is for the ZIP, not the extracted SQLite file.

## Dependency resolution

Gallery dependency strings have the form `Id:Range:TargetFramework`, joined by
`|`, for example `Az.Accounts:[5.5.5, ):|Az.Aks:[7.2.1, 7.2.1]:`. The writer
stores each dependency's `Range` segment in `version_range_raw`; the target
framework segment is ignored.

The producer uses these ranges to choose which dependency versions to cache
(`PackageSetBuilder`), applying `NuGet.Versioning` `VersionRange.Satisfies`;
empty, `*`, and `(, )` ranges are unbounded. Clients resolve dependencies from
the entry XML instead, so the `dependencies` table is not part of the client
contract. The stored `min_version`/`max_version` columns are not used for
matching, because SQL text comparison does not follow semantic-version precedence.
