# LocalDependencyCache

LocalDependencyCache is a C# Azure Functions solution that builds a compact SQLite cache of the most popular PowerShell Gallery packages and publishes that cache as a downloadable artifact.

The intended flow is:

1. The Azure Function asks the PowerShell Gallery OData `Search()` endpoint for the most-downloaded packages (100 by default) and takes the latest stable version of each.
2. It resolves those packages' dependencies, transitively, to the versions that satisfy their ranges.
3. It writes package identity, tags (including `PSCommand_` and `PSDscResource_`), and dependency ranges into a fresh SQLite database.
4. If the content changed, it compacts the database, packages it into a ZIP artifact (about 0.5 MB for 100 packages), and publishes that ZIP plus a JSON manifest to either:
   - Azure Blob Storage, or
   - a local filesystem folder for development and test.
5. PSResourceGet downloads the published ZIP through Azure Front Door, extracts the SQLite file locally, and performs queries locally. Packages that are not in the cache are looked up in the Gallery as before.

## Solution layout

- `src/LocalDependencyCache.Core`
  - Core cache generation logic
  - PowerShell Gallery feed parsing
  - SQLite schema creation and data upsert logic
  - Artifact publishing abstractions and implementations
- `src/LocalDependencyCache.Query`
  - Shared query library for cache consumers (including PSResourceGet scenarios)
  - Targets `netstandard2.0`, so .NET Framework 4.7.2+ (PSResourceGet) and .NET 8 can both reference it; consumers can use any C# version
  - Read-only SQLite query APIs for name, name + version, tag, DSC resource, command, and package-prefix search
- `src/LocalDependencyCache.FunctionApp`
  - Azure Functions isolated worker host
  - Timer-triggered sync entry point
  - `--run-once` local execution path for development
- `tests/LocalDependencyCache.Tests`
  - Parser tests
  - End-to-end local filesystem publish tests
- `infra`
  - Bicep templates for the Azure resources (Function App, storage, Front Door, monitoring)
- `ev2/ServiceGroupRoot`
  - Ev2 service model, rollout spec, scope bindings, parameters, compiled ARM template, and the shell
    script that zip-deploys the Function App
- `.ci`
  - `ci.yml`: Azure DevOps CI pipeline (PRs and `main`: build, compliance, tests on three OSes)
  - `build.yml`, `test.yml`: job templates used by the CI pipeline
- `.pipelines/LocalDependencyCache.yml`
  - OneBranch official pipeline: builds, signs, and packs `LocalDependencyCache.Query`, then optionally
    publishes it to an Azure Artifacts feed and (after manual validation) NuGet.org. Uses
    `.config/tsaoptions.json` for CodeQL/TSA bug filing.
- `.pipelines/LocalDependencyCache-AzureFunction.yml`
  - OneBranch official pipeline: builds the Function App and Ev2 specs, then deploys to production with Ev2

## Implementation overview

### Function host

The Functions host is configured in [src/LocalDependencyCache.FunctionApp/Program.cs](src/LocalDependencyCache.FunctionApp/Program.cs).

Key points:

- Uses the Azure Functions isolated worker model.
- Binds configuration into `SyncSettings`.
- Registers a typed `HttpClient` for `GalleryClient`.
- Chooses artifact publishing mode at startup:
  - `FileSystemArtifactStore` for local development
  - `BlobArtifactStore` for Azure publishing
- Supports `--run-once` for local execution without relying on a running timer host.

### Timer trigger

The scheduled function entry point is in [src/LocalDependencyCache.FunctionApp/Functions/SyncCacheTimerFunction.cs](src/LocalDependencyCache.FunctionApp/Functions/SyncCacheTimerFunction.cs).

It uses the `TimerSchedule` setting and delegates all real work to `PackageCacheSyncService`.

### Sync pipeline

The main orchestration is in [src/LocalDependencyCache.Core/PackageCacheSyncService.cs](src/LocalDependencyCache.Core/PackageCacheSyncService.cs).

Per run, it:

1. Takes the sync lock (`LockBlobName`). If another run holds it, the run is skipped without changes.
   If the lock is lost mid-run, the run stops without publishing.
2. Downloads the current `latest` artifact, if any, to read its content fingerprint.
3. Selects the cache contents with [PackageSetBuilder](src/LocalDependencyCache.Core/PackageSetBuilder.cs):
   - the latest stable version of the `TopPackageCount` most-downloaded packages
   - when `IncludeDependencies` is on, a version for each dependency, transitively, choosing in order:
     a version already selected that satisfies the range, the dependency's latest stable version,
     the highest satisfying stable version, then the highest satisfying prerelease
   - dependencies with no satisfying version are logged and reported, not cached

   Gallery requests retry transient failures (network errors, timeouts, 408, 429, 5xx) with exponential backoff.
4. Computes a SHA-256 fingerprint of the selected content. If it matches the published cache, the run
   ends without publishing.
5. Otherwise writes a fresh SQLite database (packages, tags, dependencies, plus `content_hash`,
   `generated_utc`, and `top_package_count` in `sync_state`), so packages that left the top list are dropped.
6. Compacts the database with `PRAGMA optimize` and `VACUUM`, packages it into a ZIP artifact,
   and computes a SHA-256 hash for that ZIP.
7. Publishes, in this order:
   - `versions/<generated yyyyMMddHHmmss>-<sha256 prefix>/psgallery-cache.zip` (never overwritten)
   - `latest/psgallery-cache.zip`
   - `latest/psgallery-cache.manifest.json` (written last, so it always references a complete artifact)
8. Deletes versioned artifacts beyond `RetainVersions`.

A failure anywhere before publishing leaves the previously published cache untouched.

### SQLite layout

The SQLite schema is created in [src/LocalDependencyCache.Core/SqlitePackageCache.cs](src/LocalDependencyCache.Core/SqlitePackageCache.cs).

Main tables:

- `packages`
- `tags`
- `package_tags`
- `dependencies`
- `sync_state`

Supported lookup patterns include:

- package identity search by `Id` and `Version`
- command search via tags prefixed with `PSCommand_`
- dependency lookup and NuGet version-range resolution

### Shared query library

Use [src/LocalDependencyCache.Query](src/LocalDependencyCache.Query) from cache consumers to query an existing SQLite cache file without depending on the sync pipeline.

Example:

```csharp
using LocalDependencyCache.Query;

var client = new SqlitePackageQueryClient(@".artifacts\psgallery-cache.sqlite");
var nameMatches = client.FindByPackageId("Sample.Module");
var versionMatches = client.FindByPackageIdAndVersion("Sample.Module", "1.2.3");
var tagMatches = client.FindByTag("Azure");
var dscMatches = client.FindByDscResourceName("File");
var commandMatches = client.FindByCommandName("Get-Module");
var idPrefixMatches = client.SearchByPackageIdPrefix("Az.", maxResults: 50);

// Dependency resolution
var dependencies = client.GetDependencies("Az.Compute", "1.0.0");
foreach (var dependency in dependencies)
{
    var best = client.FindLatestVersionSatisfying(dependency.Id, dependency.VersionRange);
}
var candidates = client.FindVersionsSatisfying("Az.Accounts", "[5.5.5, )", includePrerelease: true);
```

Exact names and tags are ASCII case-insensitive; versions match the stored
string exactly. Searches return all matching cached versions, including
prereleases, sorted by name and then by semantic version (so `1.9.0` precedes
`1.10.0-beta`, which precedes `1.10.0`). `SearchByPackageIdPrefix` applies its
limit before that sort, in name and version-text order.

`GetDependencies` returns the raw NuGet range declared for each dependency;
an empty range means any version. `FindVersionsSatisfying` and
`FindLatestVersionSatisfying` apply NuGet range semantics (via
`NuGet.Versioning`) and exclude prereleases unless `includePrerelease` is set.
Gallery forms such as `(, )` are treated as unbounded. Resolution is one level
deep; callers recurse to build a full dependency graph.
Command and DSC-resource searches match `PSCommand_` and `PSDscResource_` tags.

The cache holds only the most popular packages, so a name or version lookup that finds nothing should
fall back to the Gallery. Tag, command, and DSC-resource results cover cached packages only; a missing
match does not mean no Gallery package provides it.

### Artifact publishing

Artifact publishing implementations are in [src/LocalDependencyCache.Core/ArtifactStores.cs](src/LocalDependencyCache.Core/ArtifactStores.cs).

- `FileSystemArtifactStore`
  - Used for local development and tests
  - Writes versioned and latest ZIP artifacts under a local folder
- `BlobArtifactStore`
  - Used for Azure deployment
  - Uploads the versioned ZIP with `If-None-Match: *`, so a published version is never replaced
  - Uploads the latest alias, then a JSON manifest with artifact URL, version, hash, and `ETag`

Version names are `<generated yyyyMMddHHmmss>-<first 12 hex characters of the ZIP's SHA-256>`, so a
name always identifies the same bytes. Blob uploads set CDN-friendly headers:

| Blob | `Cache-Control` | `Content-Type` |
|---|---|---|
| `versions/...` | `public, max-age=31536000, immutable` | `application/zip` |
| `latest/...zip` | `public, max-age=300` | `application/zip` |
| `latest/...manifest.json` | `public, max-age=300` | `application/json` |

Clients should read the manifest and download `artifactUrl` (a versioned, cache-forever URL), then verify
`sha256`. The `latest` ZIP alias is up to 5 minutes stale behind a CDN.

## Configuration

Example local configuration is in [src/LocalDependencyCache.FunctionApp/local.settings.json.example](src/LocalDependencyCache.FunctionApp/local.settings.json.example).

Common settings:

- `TimerSchedule`
  - Azure Functions timer CRON expression; hourly (`0 0 * * * *`) is cheap because each run takes seconds
- `PackageCache__GalleryEndpoint`
  - PowerShell Gallery OData endpoint
- `PackageCache__PageSize`
  - Packages requested per Gallery query (maximum 100)
- `PackageCache__TopPackageCount`
  - Number of most-downloaded packages to cache (latest stable version of each); defaults to `100`
- `PackageCache__IncludeDependencies`
  - Also cache the versions that satisfy the top packages' dependencies, transitively; defaults to `true`
- `PackageCache__MaxRetries`
  - Retries per request for transient Gallery failures; defaults to `4`
- `PackageCache__RetryBaseDelayMilliseconds`
  - Base delay for exponential backoff with jitter (capped at one minute); a `Retry-After` header takes precedence; defaults to `1000`
- `PackageCache__StorageMode`
  - `FileSystem` or `Blob`
- `PackageCache__OutputDirectory`
  - Local artifact folder used by filesystem mode
- `PackageCache__DatabaseName`
  - SQLite filename
- `PackageCache__LatestBlobName`
  - Published latest ZIP path
- `PackageCache__ManifestBlobName`
  - Published latest manifest path
- `PackageCache__RetainVersions`
  - Number of versioned artifacts to keep (newest by creation time; the current one is always kept); defaults to `10`, `0` keeps all
- `PackageCache__LockBlobName`
  - Lock used to stop overlapping sync runs; defaults to `locks/psgallery-cache.lock`
  - In Blob mode this blob is leased for the run (60-second lease, renewed every 15 seconds, released at the end; a crashed run's lease expires on its own)
  - In FileSystem mode it is an exclusive lock file under `OutputDirectory`
  - A run that cannot take the lock logs a warning and exits without changes
- `PackageCache__BlobConnectionString`
  - Blob Storage connection string when using connection-string auth
- `PackageCache__BlobContainerName`
  - Blob container name
- `PackageCache__BlobContainerUrl`
  - Container URL when using managed identity
- `PackageCache__BlobBaseUrl`
  - Public CDN or static-website base URL for manifest artifact links

## Local testing

### Prerequisites

- .NET SDK 10.0.100 or newer (pinned by [global.json](global.json); SDK 9.0.200+ is the minimum that can read the `.slnx` solution file)
- .NET 8 runtime (the Function App and tests target `net8.0`)
- Internet access to `https://www.powershellgallery.com`

Optional for full Functions-host testing:

- Azure Functions Core Tools

### Run automated tests

From the repository root:

```powershell
dotnet test .\LocalDependencyCache.slnx
```

Current automated coverage includes:

- Atom feed parsing
- dependency parsing and NuGet version-range resolution
- gallery queries (top packages, latest version, all versions), paging, escaping, and retries
- package selection: top packages, transitive dependency resolution, reuse, prerelease fallback, cycles, unresolved dependencies
- sync: rebuild each run, content fingerprint, skip unchanged, failures leave the published cache untouched
- sync locking (file lock, lease loss, skipped runs)
- artifact publishing: change detection, immutable content-addressed versions, cache headers, retention
- command-tag lookup against generated SQLite

The Blob lease tests are skipped unless `LDC_TEST_BLOB_CONNECTION_STRING` is set.
To run them against the Azurite emulator:

```powershell
npx -p azurite azurite-blob --silent --location $env:TEMP\azurite   # in a separate terminal
$env:LDC_TEST_BLOB_CONNECTION_STRING = 'UseDevelopmentStorage=true'
dotnet test .\LocalDependencyCache.slnx
```

### Run the sync locally without Azure Functions Core Tools

This is the fastest local validation path.

Use the built-in one-shot execution mode:

```powershell
dotnet run --project .\src\LocalDependencyCache.FunctionApp\LocalDependencyCache.FunctionApp.csproj -- --run-once
```

By default, local settings use filesystem publishing and write artifacts under:

- `.artifacts`

During development I also validated the same flow with a custom output folder, which produced:

- `.artifacts-local\latest\psgallery-cache.zip`
- `.artifacts-local\latest\psgallery-cache.manifest.json`
- `.artifacts-local\versions\<version>\psgallery-cache.zip`

### Inspect the generated artifacts locally

After a successful local run, verify that these files exist:

```powershell
Get-ChildItem .\.artifacts\latest
Get-ChildItem .\.artifacts\versions -Recurse
```

You can also inspect the manifest:

```powershell
Get-Content .\.artifacts\latest\psgallery-cache.manifest.json
```

## Explore the SQLite database locally

After a successful run, the working database is typically at:

- `.artifacts\psgallery-cache.sqlite`

The published artifact is typically at:

- `.artifacts\latest\psgallery-cache.zip`

Use one of the methods below.

### Method 1: Use sqlite3 CLI

1. Open a terminal in repo root.
2. Start sqlite3:

```powershell
sqlite3 .\.artifacts\psgallery-cache.sqlite
```

3. In the sqlite prompt, run:

```sql
.tables
.schema packages
.schema tags
.schema dependencies
```

4. Run useful inspection queries:

```sql
-- Basic row counts
SELECT 'packages' AS table_name, COUNT(*) AS row_count FROM packages
UNION ALL
SELECT 'tags', COUNT(*) FROM tags
UNION ALL
SELECT 'package_tags', COUNT(*) FROM package_tags
UNION ALL
SELECT 'dependencies', COUNT(*) FROM dependencies;

-- Most recently published packages
SELECT package_id, version, datetime(published_unix, 'unixepoch') AS published_utc
FROM packages
WHERE published_unix IS NOT NULL
ORDER BY published_unix DESC
LIMIT 20;

-- Packages that expose a specific command tag
SELECT DISTINCT p.package_id, p.version
FROM tags t
JOIN package_tags pt ON pt.tag_key = t.tag_key
JOIN packages p ON p.package_key = pt.package_key
WHERE t.is_command_tag = 1
  AND t.command_name = 'Get-Module'
ORDER BY p.package_id, p.version;

-- Dependencies for a specific package
SELECT p.package_id, p.version, d.dependency_id, d.version_range_raw, d.min_version, d.max_version
FROM dependencies d
JOIN packages p ON p.package_key = d.package_key
WHERE p.package_id = 'Sample.Module'
ORDER BY p.version;

-- Sync state
SELECT state_key, state_value
FROM sync_state
ORDER BY state_key;
```

5. Exit sqlite3:

```sql
.quit
```

### Method 2: Use a SQLite GUI

If you prefer a GUI, open `.artifacts\psgallery-cache.sqlite` with DB Browser for SQLite or a VS Code SQLite extension.

Suggested first checks:

1. Verify `sync_state` contains `content_hash`, `generated_utc`, and `top_package_count`.
2. Check row counts in `packages`, `tags`, and `dependencies`.
3. Run the command-tag lookup query above to confirm `PSCommand_*` tags were parsed correctly.

### Notes

- `published_unix` and `updated_unix` are stored as Unix seconds; use `datetime(column, 'unixepoch')` to render UTC values in SQLite.
- Final dependency compatibility checks should be done in application code using semantic version rules; SQL queries are best used for inspection and candidate filtering.

## Local debugging

Use one of the two workflows below.

### Workflow A: Step-by-step debug with one-shot execution (recommended)

This is the most reliable local debugging path because it runs the same DI container and sync pipeline as the Function trigger, but executes once and exits.

1. Open the repo root in VS Code.
2. Verify prerequisites from an integrated terminal:

```powershell
dotnet --version
```

3. Confirm local settings exist at [src/LocalDependencyCache.FunctionApp/local.settings.json](src/LocalDependencyCache.FunctionApp/local.settings.json).
4. For local debugging, keep these values in that file:
  - `PackageCache__StorageMode`: `FileSystem`
  - `PackageCache__OutputDirectory`: `.artifacts`
  - `PackageCache__GalleryEndpoint`: a reachable OData endpoint
5. Set breakpoints in these files:
  - [src/LocalDependencyCache.FunctionApp/Program.cs](src/LocalDependencyCache.FunctionApp/Program.cs)
  - [src/LocalDependencyCache.Core/PackageCacheSyncService.cs](src/LocalDependencyCache.Core/PackageCacheSyncService.cs)
  - [src/LocalDependencyCache.Core/GalleryClient.cs](src/LocalDependencyCache.Core/GalleryClient.cs)
  - [src/LocalDependencyCache.Core/SqlitePackageCache.cs](src/LocalDependencyCache.Core/SqlitePackageCache.cs)
6. Start debugging from VS Code as a .NET launch and pass this argument:

```text
--run-once
```

7. If you prefer terminal-first debugging, run exactly this command from repo root:

```powershell
dotnet run --project .\src\LocalDependencyCache.FunctionApp\LocalDependencyCache.FunctionApp.csproj -- --run-once
```

8. After completion, verify outputs:

```powershell
Get-ChildItem .\.artifacts\latest
Get-ChildItem .\.artifacts\versions -Recurse
Get-Content .\.artifacts\latest\psgallery-cache.manifest.json
```

Expected result:
- A ZIP artifact at `latest/psgallery-cache.zip`
- A manifest at `latest/psgallery-cache.manifest.json`
- A working SQLite file at `.artifacts\psgallery-cache.sqlite`
- A versioned ZIP artifact under `versions/<generated>-<hash>/`

### Workflow B: Step-by-step debug with Azure Functions host

Use this when you want to debug timer-trigger behavior specifically.

1. Install Azure Functions Core Tools v4.
2. Open the repo root in VS Code.
3. Ensure [src/LocalDependencyCache.FunctionApp/local.settings.json](src/LocalDependencyCache.FunctionApp/local.settings.json) includes:
  - `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`
  - `TimerSchedule` with a short interval for testing (example every minute)
4. Start the host:

```powershell
Set-Location .\src\LocalDependencyCache.FunctionApp
func start
```

5. In VS Code, attach to the running .NET worker process.
6. Wait for the timer to fire, then step through breakpoints in:
  - [src/LocalDependencyCache.FunctionApp/Functions/SyncCacheTimerFunction.cs](src/LocalDependencyCache.FunctionApp/Functions/SyncCacheTimerFunction.cs)
  - [src/LocalDependencyCache.Core/PackageCacheSyncService.cs](src/LocalDependencyCache.Core/PackageCacheSyncService.cs)

Notes:
- `RunOnStartup` is `false`, so timer execution starts on schedule.
- Keep the interval short during debugging, then restore it after debugging.

### Troubleshooting local debug failures

If debugging or local runs fail, check these in order:

1. Incorrect command syntax for one-shot mode

Use:

```powershell
dotnet run --project .\src\LocalDependencyCache.FunctionApp\LocalDependencyCache.FunctionApp.csproj -- --run-once
```

Do not use `dotnet run --run-once` (the argument is not forwarded correctly).

2. Endpoint not reachable

- Verify `PackageCache__GalleryEndpoint` in [src/LocalDependencyCache.FunctionApp/local.settings.json](src/LocalDependencyCache.FunctionApp/local.settings.json).
- If you use a test feed endpoint, confirm it is reachable from your machine.

3. No artifacts generated

- Confirm `PackageCache__StorageMode` is `FileSystem` for local runs.
- Confirm `PackageCache__OutputDirectory` points to a writable path.

4. Timer does not fire while host is running

- Set `TimerSchedule` to a short interval.
- Restart `func start` after changing local settings.

5. Build/runtime mismatch

- Run `dotnet test .\LocalDependencyCache.slnx` first.
- If tests pass but host fails, review host startup logs in terminal output.

## Using Blob Storage locally or in Azure

To test Blob publishing instead of filesystem output, update local settings:

- Set `PackageCache__StorageMode` to `Blob`
- Set either:
  - `PackageCache__BlobConnectionString` and `PackageCache__BlobContainerName`, or
  - `PackageCache__BlobContainerUrl` for managed identity
- Set `PackageCache__BlobBaseUrl` to the public base URL you expect PSResourceGet to use (in Azure, the Front Door endpoint; see [Deployment](#deployment))

The manifest will then point to the published versioned SQLite file under that base URL.

## Deployment

Infrastructure is defined in Bicep under [infra/](infra). Production deployments run through Ev2 from the
OneBranch pipeline [.pipelines/LocalDependencyCache-AzureFunction.yml](.pipelines/LocalDependencyCache-AzureFunction.yml).
`infra/main.bicep` can still be deployed directly (`az deployment sub create`) for development environments.

### Azure resources

[infra/main.bicep](infra/main.bicep) (subscription scope) creates a resource group, and
[infra/resources.bicep](infra/resources.bicep) creates everything in it:

| Resource | Purpose |
|---|---|
| Function App on a **Flex Consumption** plan (.NET 8 isolated, system-assigned identity) | Runs `SyncCacheTimerFunction` |
| Function storage account (private, no shared keys) | Functions host state, timer locks, and the deployment package |
| Cache storage account, `cache` container (anonymous blob read, no listing, no shared keys) | Published artifacts and the sync lock |
| **Azure Front Door Standard** profile, endpoint, origin, and `/cache/*` route | Dedicated CDN in front of the cache container (separate from the Gallery CDN) |
| Log Analytics workspace and Application Insights (Entra ID auth only) | Logs and telemetry |
| Role assignments for the Function identity | Blob Data Owner + Queue/Table Data Contributor on function storage; Blob Data Contributor on cache storage; Monitoring Metrics Publisher on Application Insights |
| `ldcache-deploy` user-assigned managed identity | Used by the Ev2 shell extension to zip-deploy code; Website Contributor on the Function App only |

The Function App's settings are generated by the template: Blob mode, `BlobContainerUrl` with
managed identity, `BlobBaseUrl` set to the Front Door endpoint (or `publicBaseUrl` for a custom domain),
`TopPackageCount`, and `/tmp/localdependencycache` as the working directory because the deployed
package is read-only.

Clients read `https://<front-door-endpoint>/cache/latest/psgallery-cache.manifest.json` (the
`manifestUrl` deployment output) and download the versioned `artifactUrl` it contains.

Template parameters are set in [infra/main.bicepparam](infra/main.bicepparam) for direct deployments and in
[ev2/ServiceGroupRoot/Parameters/LocalDependencyCache.Parameters.json](ev2/ServiceGroupRoot/Parameters/LocalDependencyCache.Parameters.json)
for Ev2: `location`, `namePrefix`, `timerSchedule` (hourly by default), `galleryEndpoint`,
`topPackageCount`, `retainVersions`, `instanceMemoryMB`, and `publicBaseUrl`.

### Ev2 deployment

The pipeline's `build` stage publishes the Function App and assembles `EV2Specs/ServiceGroupRoot` into the
`drop_build_main` artifact; the `Prod_Release` stage downloads it to `$(Pipeline.Workspace)` and runs
`ExpressV2Internal@1` with [RolloutSpec-Prod.json](ev2/ServiceGroupRoot/RolloutSpecs/RolloutSpec-Prod.json), which:

1. **DeployInfrastructure:** deploys [LocalDependencyCache.Template.json](ev2/ServiceGroupRoot/Templates/LocalDependencyCache.Template.json)
   (compiled from `infra/resources.bicep`) to the `rg-localdependencycache` resource group.
2. **DeployFunctionCode:** runs [deploy-function-code.sh](ev2/ServiceGroupRoot/Shell/deploy-function-code.sh) in an
   Ev2 shell extension as the `ldcache-deploy` identity. It downloads `Build/functionapp.zip`, finds the
   Function App by its `application` tag, runs `az functionapp deployment source config-zip`, and waits
   for `SyncCacheTimerFunction` to register.

After changing `infra/resources.bicep`, regenerate the Ev2 template; the CI pipeline fails if it is stale:

```powershell
az bicep build --file infra/resources.bicep --outfile ev2/ServiceGroupRoot/Templates/LocalDependencyCache.Template.json
```

### Azure DevOps setup

The organization requires production pipelines to extend an official OneBranch template; both pipelines
in `.pipelines/` do.

1. Onboard the service to Ev2, then create a **Library variable group** named `LocalDependencyCache-Ev2`
   (Pipelines > Library) with `Ev2ServiceTreeId` (Service Tree ID) and `Ev2SubscriptionId` (the
   Ev2-registered target subscription; mark it secret), and authorize the pipeline to use it. [ServiceModel.json](ev2/ServiceGroupRoot/ServiceModel.json) keeps
   `__SERVICE_TREE_ID__` / `__SUBSCRIPTION_ID__` placeholders so the IDs stay out of this public repository;
   the build substitutes them into the artifact's copy and fails if either variable is missing or not a GUID.
   Ev2's deployment identity needs Owner (or Contributor plus User Access Administrator) on that
   subscription because the template creates role assignments.
2. Create a pipeline from `.pipelines/LocalDependencyCache-AzureFunction.yml`.
3. Create a pipeline from `.ci/ci.yml` for CI. Its Compliance stage needs a GitHub service connection named
   `ComplianceGHRepo` with access to `PowerShell/compliance`. This pipeline does not extend a OneBranch
   template, so it must run in an organization that allows non-governed pipelines.

### Pipelines

| Pipeline | Purpose |
|---|---|
| [.ci/ci.yml](.ci/ci.yml) | CI on every PR to `main` and batched pushes to `main` |
| [.pipelines/LocalDependencyCache.yml](.pipelines/LocalDependencyCache.yml) | Signed build and release of the `LocalDependencyCache.Query` NuGet package (manual) |
| [.pipelines/LocalDependencyCache-AzureFunction.yml](.pipelines/LocalDependencyCache-AzureFunction.yml) | Build and Ev2 deployment of the Azure Function (manual) |

The CI pipeline is built from two job templates in [.ci](.ci):

| Template | Job |
|---|---|
| [build.yml](.ci/build.yml) | Publishes and zips the Function App, packs `LocalDependencyCache.Query`, validates and lints the Bicep, checks the Ev2 ARM template is current, and publishes the `functionapp`, `infra`, and `nupkg` artifacts |
| [test.yml](.ci/test.yml) | Restores, builds, and tests in Release with Azurite running; publishes test results; fails if any test was skipped (so the Blob tests cannot silently skip); optionally runs `--run-once` against the live Gallery and verifies the manifest, the artifact's SHA-256, and the SQLite file inside it |

**CI pipeline stages:**

- **Build:** `build.yml`.
- **Compliance:** the shared `ci-compliance.yml` template from `PowerShell/compliance`, over the
  `nupkg` and `functionapp` artifacts.
- **Test:** `test.yml` on Windows, Ubuntu (with the live Gallery smoke test, since Azure runs Linux),
  and macOS.

`.ci/test.yml` parameters: `jobName`, `imageName`, `displayName`, `buildConfiguration`, `dotnetRuntimeVersion`,
`runBlobTests` (default `true`), and `runGallerySmokeTest` (default `false`).

### First deployment

The first timer run publishes a complete cache; there is no seeding phase. Later runs publish only
when the top packages, their versions, or their dependencies change.

Front Door Standard has a monthly base fee in addition to data transfer; see Azure pricing.

## Useful files

- [IMPLEMENTATION_PLAN.md](IMPLEMENTATION_PLAN.md)
- [SQLITE_SCHEMA.md](SQLITE_SCHEMA.md)
- [instructions.md](instructions.md)

## Current validation status

The current implementation has been validated with:

```powershell
dotnet test .\LocalDependencyCache.slnx
dotnet run --project .\src\LocalDependencyCache.FunctionApp\LocalDependencyCache.FunctionApp.csproj -- --run-once
```

The first command verifies the parser and local artifact pipeline. The second command exercises the real host configuration and generates a local SQLite artifact and manifest.