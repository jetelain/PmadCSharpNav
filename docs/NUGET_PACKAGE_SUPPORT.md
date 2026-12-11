# Arbitrary NuGet Package Support Specification (`--package`, `package search`, `readme`)

## 1. Overview & Goals

This specification defines how `Pmad.CSharpNav` (`csnav`) enables AI coding agents and developers to explore, search, inspect, and decompile **any arbitrary NuGet package**—even if the package is not referenced by the current solution, not yet installed or restored, or when `csnav` is invoked outside of any solution directory.

### Key Capabilities
1. **Package Discovery (`csnav package search <query>` / `csnav packages <query>`)**: Search NuGet feeds (like `dotnet-search`) to discover libraries, versions, download counts, descriptions, tags, and project URLs.
2. **Package README (`csnav package readme <id[@version]>` / `csnav readme <id[@version]>`)**: Display the package's bundled Markdown README (or fetch via NuGet V3 flat container) so agents can understand library design, configuration, and idioms without opening a browser.
3. **Decompile (`csnav decompile --package <id[@version]>`)**: Decompile any type or individual member from an arbitrary NuGet package (including 1-hop direct dependencies such as `Polly` -> `Polly.Core`) into clean, readable C#.
4. **Inspect (`csnav inspect --package <id[@version]> --type <Type>`)**: Inspect the full public API surface, member signatures, inheritance hierarchy, and XML documentation of a type inside a package.
5. **API Search (`csnav search [pattern] --package <id[@version]>`)**: Search public types, methods, properties, and XML documentation (`--doc`) within a package (defaults to `*` to list all public APIs when pattern is omitted).
6. **Isolated `csnav` Package Cache & Cleanup (`csnav package clean`)**: Downloaded packages are extracted into `PmadCSharpNav`'s dedicated cache directory so the user's global NuGet cache (`~/.nuget/packages`) is never polluted by exploratory agent queries, and can be cleared on demand via `csnav package clean`.
7. **Private Feed & `nuget.config` Support**: Uses the official NuGet Client SDK (`NuGet.Protocol`) to honor workspace and machine-level `nuget.config` sources, credentials, and target framework compatibility rules.

---

## 2. Dependency & Overhead Analysis (`NuGet.Protocol`)

### 2.1. Package Dependencies
Only `Pmad.CSharpNav.Infrastructure` adds direct package references:
- `NuGet.Protocol` (transitively includes `NuGet.Packaging`, `NuGet.Configuration`, `NuGet.Frameworks`, `NuGet.Versioning`, `NuGet.Common`, and `Newtonsoft.Json`).

### 2.2. Footprint & Performance Impact
| Dimension | Impact | Details |
| :--- | :--- | :--- |
| **CLI Binary (`csnav`)** | **0 KB / 0 ms** | `Pmad.CSharpNav.Cli` only references `Pmad.CSharpNav.Contracts`. CLI startup time and binary size are completely unaffected. |
| **Server Disk Footprint** | **~2.3 MB** | Adds 7 assemblies (`NuGet.*.dll` + `Newtonsoft.Json.dll`) to `Pmad.CSharpNav.Server` build output. |
| **Daemon Startup & Memory (Non-Package Queries)** | **0 ms / 0 MB** | .NET loads assemblies lazily on first JIT compilation of a method referencing `NuGet.*` types. Standard workspace queries pay zero overhead. |
| **Package Search Latency** | **~100–350 ms** | Fast JSON API call against `PackageSearchResource` across configured feeds. |
| **README Latency (Cache Hit)** | **< 2 ms** | Read directly from disk in local cache. |
| **README Latency (Cache Miss)** | **~50–200 ms** | Direct lightweight HTTP fetch of the raw `readme.md` from the NuGet V3 flat container (or extracted from `.nupkg`). |
| **Assembly Resolution Latency (Cache Hit)** | **< 5 ms** | When `(packageId, version)` is already in `PmadCSharpNav`'s cache (or read-only from the global NuGet cache), resolution is purely local disk + `FrameworkReducer`. |
| **Assembly Resolution Latency (Cache Miss)** | **~150–600 ms** | Download and extract `.nupkg` to local `PmadCSharpNav` cache. |

---

## 3. CLI Interface & User Experience

### 3.1. Package Specifier Syntax & Source Resolution
All commands consuming packages accept:
- `<id[@version]>` or `--package <id[@version]>`: Package identifier with optional inline version using `@` or `/` separator (e.g., `Newtonsoft.Json`, `Newtonsoft.Json@13.0.3`, `Polly/8.4.2`, `System.CommandLine@2.0.0-beta4.22272.1`).
  - **Validation (`INVALID_PACKAGE_SPEC`)**: Reject empty/whitespace specifiers, missing package ID or version around `@`/`/`, multiple separators, path-traversal or invalid path characters (`..`, `\`, `:`), package IDs not matching `^[A-Za-z0-9_.-]+$`, and unparseable `NuGetVersion` strings. Resolved versions are normalized via `NuGetVersion.ToNormalizedString().ToLowerInvariant()` before forming cache paths.
  - **Prerelease Versions**: Specifying an explicit prerelease version (e.g., `System.CommandLine@2.0.0-beta4.22272.1`) resolves that exact prerelease version directly without requiring `--prerelease`.
- `--nuget-source <source>`: Optional NuGet feed URL, local directory path, or configured source name from `nuget.config`.
  - When `--nuget-source` is specified, first check enabled/configured sources from `Settings.LoadDefaultSettings(workspaceDirectory)` for a case-insensitive source name match (preserving configured credentials); otherwise treat it as an HTTP(S) feed URL or local folder path (resolved relative to `WorkingDirectory` if relative).
  - When `--nuget-source` is omitted, use all enabled package sources from `Settings.LoadDefaultSettings(workspaceDirectory)`, falling back to `https://api.nuget.org/v3/index.json` if no sources are configured.

> [!NOTE]
> In `System.CommandLine`, `package` is registered as a parent command with `search`, `readme`, and `clean` subcommands, while `packages` and `readme` are registered as top-level command aliases forwarding to the `search` and `readme` handlers.

---

### 3.2. `csnav package search` (Alias: `csnav packages`)
Searches remote NuGet feeds for packages matching a query (similar to `dotnet-search` and `dotnet package search`).

```bash
# Search NuGet for packages matching "jwt"
csnav package search "jwt"

# Convenient top-level alias
csnav packages "csv parser"

# Include prerelease versions
csnav packages "System.CommandLine" --prerelease

# Exact match lookup
csnav packages "Dapper" --exact-match

# Sort by downloads or package name (default: relevance)
csnav packages "logging" --sort-by downloads
csnav packages "csv" --sort-by name

# Custom feed / local folder source
csnav packages "Company.Core" --nuget-source "https://nuget.mycompany.com/v3/index.json"

# Pagination
csnav packages "serilog" --limit 10 --offset 0
```

#### CLI Options:
* `<query>`: Search query string (required positional argument).
* `--prerelease`: Include prerelease packages in search results (default: `false`).
* `--exact-match`: Filter results to exact package ID match only (default: `false`).
* `--sort-by <relevance|downloads|name>`: Sort order for search results (default: `relevance`; unknown values throw `INVALID_REQUEST`).
* `--nuget-source <source>`: Query specific NuGet feed or directory.
* `--limit <n>`: Maximum number of packages to return (default: `NavConstants.PackageSearchDefaultLimit` = `20`, clamped to `1..NavConstants.PackageSearchMaxLimit` = `100`).
* `--offset <n>`: Number of results to skip for pagination (default: `0`).

---

### 3.3. `csnav package readme` (Alias: `csnav readme`)
Retrieves and displays the package README in Markdown, text, or JSON format.

```bash
# View README for latest stable version (or workspace version if referenced)
csnav package readme MediatR

# Convenient top-level alias
csnav readme Polly@8.4.2

# Output as JSON (useful for agents with raw content + metadata)
csnav readme FluentValidation --format json

# View README from a specific NuGet source
csnav readme Internal.Framework --nuget-source "MyGet"
```

#### CLI Options:
* `<package>`: Package identifier with optional version (`Id`, `Id@Version`, or `Id/Version`).
* `--package-version <v>`: Optional explicit version (alternative to inline `@version`; named `--package-version` to avoid colliding with `System.CommandLine`'s built-in root `--version` flag). Specifying both an inline `@version`/`/version` and a conflicting `--package-version` throws `INVALID_PACKAGE_SPEC`.
* `--nuget-source <source>`: Specific NuGet source.
* `--format <markdown|json|text>`: Global output format option (default: `markdown`).

---

### 3.4. `csnav package clean`
Clears `PmadCSharpNav`'s dedicated downloaded package cache (`NavDiscovery.GetPackagesDirectory()`, which defaults to `%LOCALAPPDATA%\PmadCSharpNav\packages` on Windows or `~/.local/state/PmadCSharpNav/packages` on Linux/macOS, and honors the `CSNAV_PACKAGES_DIR` environment variable override for isolated testing) without touching the user's global `~/.nuget/packages` cache. Executes directly in the CLI without starting a background daemon, handles locked files on a best-effort basis (continuing cleanup and reporting `skippedFiles` when non-zero), and returns `PackageCleanResponse`.

```bash
# Clear all cached packages downloaded by csnav
csnav package clean

# Output cleanup summary as JSON
csnav package clean --format json
```

---

### 3.5. `csnav decompile`
```bash
# Decompile a type or method from latest stable version (or solution's version if referenced)
csnav decompile --package Newtonsoft.Json --type JsonConvert --member SerializeObject

# Decompile a specific package version (automatically includes 1-hop dependencies like Polly.Core)
csnav decompile --package Polly@8.4.2 --symbol "Polly.ResiliencePipeline.ExecuteAsync"

# Decompile targeting a specific framework
csnav decompile --package Serilog@4.0.0 --type Log --framework net8.0
```

#### Added CLI Options:
* `--package <id[@version]>`: Resolve target assembly from the specified NuGet package. (Mutually exclusive with `--file` (`INVALID_REQUEST`); requires `--type` or `--symbol` (`INVALID_REQUEST`). May be combined with `--assembly <name>` if the package contains multiple assemblies.)
* `--nuget-source <source>`: Specific NuGet feed or directory to resolve the package from.

---

### 3.6. `csnav inspect`
```bash
# Inspect members, constructors, properties, and XML docs of a type in a NuGet package
csnav inspect --package MediatR@12.4.1 --type IMediator
csnav inspect --package FluentValidation --type "AbstractValidator<T>" --no-inherited
```

#### Added CLI Options:
* `--package <id[@version]>`: Inspect a type from the specified NuGet package. (Mutually exclusive with `--file` (`INVALID_REQUEST`); requires `--type` (`INVALID_REQUEST`).)
* `--nuget-source <source>`: Specific NuGet feed or directory to resolve the package from.

---

### 3.7. `csnav search`
```bash
# Search by wildcard/pattern inside a NuGet package
csnav search "*Retry*" --package Polly@8.4.2

# Search by XML documentation inside a NuGet package
csnav search --package Dapper --doc "buffered query" --kind method

# List all public types in a NuGet package (when pattern and --doc are omitted, defaults to "*" if --package is set)
csnav search --package Bogus --kind type
```

#### Added CLI Options:
* `--package <id[@version]>`: Search APIs within the specified NuGet package instead of the workspace. Mutually exclusive with `--project` and `--scope source`/`solution` (`INVALID_REQUEST`). Passing `--scope <AssemblyName>` or `--assembly <AssemblyName>` filters results to a specific assembly within the package.
* `--nuget-source <source>`: Specific NuGet feed or directory to resolve the package from.

> [!NOTE]
> In both `SearchCommand` and `SearchApiHandler`, if `--package` (`request.Package`) is provided and `pattern`, `patterns`, and `--doc` are all omitted, `pattern` defaults to `"*"` so agents can discover the full API surface of a package (over CLI or direct HTTP).

---

## 4. Cache Architecture & Storage Layout

### 4.1. Dedicated Cache Directory
`PmadCSharpNav` maintains its own isolated package cache via `NavDiscovery.GetPackagesDirectory()` (sharing a common `GetBaseDataDirectory()` helper with `GetServersDirectory()` and `GetLogsDirectory()`):
- **Override**: If the `CSNAV_PACKAGES_DIR` environment variable is set and non-empty, `GetPackagesDirectory()` uses that directory (creating it if needed) so automated tests can isolate package downloads and cleanup without touching the user's local cache.
- **Windows**: `%LOCALAPPDATA%\PmadCSharpNav\packages\<package-id-lower>\<version-lower>\`
- **Linux / macOS**: `~/.local/state/PmadCSharpNav/packages/<package-id-lower>/<version-lower>/` (consistent with `NavDiscovery`)

Inside each package version folder:
```text
%LOCALAPPDATA%\PmadCSharpNav\packages\polly\8.4.2\
├── lib/
│   ├── net8.0/
│   │   ├── Polly.dll
│   │   └── Polly.xml
│   └── netstandard2.0/
│       ├── Polly.dll
│       └── Polly.xml
├── package.nuspec
├── readme.md               <-- Normalized to root readme.md during extraction
└── .complete               <-- Atomic completion sentinel
```

### 4.2. Read-Through Lookup Order
When resolving a concrete `(packageId, resolvedVersion)`:
1. **`PmadCSharpNav` Package Cache** (`.../PmadCSharpNav/packages/<id>/<version>` with `.complete` sentinel present): Checked first for assembly resolution.
   - Note: Lightweight README-only fetches (`csnav readme` via `ReadmeUriTemplate`) may cache `readme.md` into `.../PmadCSharpNav/packages/<id>/<version>/readme.md` **without** writing `.complete`. `ResolvePackageAsync` always requires `.complete` so a README-only folder is never mistaken for an extracted assembly cache.
2. **Read-Only Global NuGet Cache** (`SettingsUtility.GetGlobalPackagesFolder(settings)`, typically `~/.nuget/packages/<id>/<version>`): If the user already has this exact version restored on their machine, `csnav` reads the existing `.dll`, `.xml`, and README files directly in-place without duplicating disk usage or making network requests.
   - Note: In the global NuGet cache, the README path is resolved from the `<readme>` element in `<id>.nuspec` (e.g., `docs/README.md` or `README.md`), falling back to a case-insensitive root `readme.md` check.
3. **Download to `PmadCSharpNav` Package Cache**: If present in neither location, `csnav` downloads the `.nupkg` from the configured NuGet source(s) and extracts `lib/`, `ref/`, the `.nuspec` (saved as `package.nuspec`), and the package README (normalized to `readme.md` at the version root) into `PmadCSharpNav/packages/<id>/<version>/` before writing `.complete`.

### 4.3. Cross-Process Concurrency, Atomic Extraction & Windows File-Lock Avoidance
- Before downloading/extracting `<id>/<version>`, the resolver acquires a cross-process file lock at `.../PmadCSharpNav/packages/<id>.<version>.lock`.
- Files are extracted to a temporary staging directory and moved/marked complete via a `.complete` sentinel file so interrupted downloads are never served as corrupt caches.
- **Windows File-Lock Avoidance**: To ensure the running daemon never holds open OS file handles on `PmadCSharpNav/packages` that would block `csnav package clean`:
  - `AdHocPackageCompilationFactory` loads package `.dll`s into memory via `MetadataReference.CreateFromImage(File.ReadAllBytes(dllPath), ...)` rather than memory-mapped file handles (`CreateFromFile`).
  - `ILSpyDecompiler` opens package PE files using in-memory `PEFile(..., File.OpenRead(...) / MemoryStream)` or ensures `PEFile` / `CSharpDecompiler` streams are disposed before returning.

### 4.4. Cache Cleanup (`csnav package clean`)
- The cache has no automatic background eviction; downloaded packages persist in `NavDiscovery.GetPackagesDirectory()` for fast offline reuse across sessions.
- Running `csnav package clean` deletes all package subdirectories and `.lock` files inside `NavDiscovery.GetPackagesDirectory()` on a best-effort basis, reporting the cache directory, number of removed package versions, total bytes reclaimed, and any skipped locked files (`PackageCleanResponse`).

---

## 5. Resolution & Remote Interaction Pipelines

### 5.1. Package Search Pipeline (`csnav package search`)
```mermaid
flowchart TD
    Req["Search Request (query, prerelease, exactMatch, sortBy, limit, offset)"] --> Feeds["Discover Feeds from nuget.config or --nuget-source"]
    Feeds --> ExactBranch{"--exact-match?"}
    ExactBranch -->|Yes| ExactLookup["Query PackageMetadataResource.GetMetadataAsync(query)"]
    ExactBranch -->|No| SearchResource["Get PackageSearchResource for each feed"]
    SearchResource --> QueryFeeds["Execute SearchAsync in parallel"]
    ExactLookup --> Aggregate["Merge & Deduplicate by Package ID (case-insensitive)"]
    QueryFeeds --> Aggregate
    Aggregate --> SortResults["Sort results by sortBy: relevance, downloads, or name"]
    SortResults --> Paging["Apply limit & offset (+1 lookahead for Truncated)"]
    Paging --> Resp["PackageSearchResponse"]
```

#### Search Implementation Details:
- **SDK Hygiene**: Every `NuGet.Protocol` operation uses a fresh `SourceCacheContext` (disposed per call) and `NuGet.Common.NullLogger.Instance` so the NuGet SDK never writes progress or warnings to `stdout`.
- **Error Classification**: If all configured feeds fail due to network/protocol errors or unreachable paths, throw `NavException("NUGET_SOURCE_UNAVAILABLE", ...)`. For `package search`, if at least one feed responds, return the aggregated results; for `ResolvePackageAsync` / `GetPackageReadmeAsync`, if at least one feed responds and none contain the requested package/version (and local caches do not contain it), throw `NavException("PACKAGE_NOT_FOUND", ...)`.
- **Exact Match (`--exact-match`)**: Uses `PackageMetadataResource.GetMetadataAsync(query, includePrerelease, includeUnlisted: false, ...)` (with fallback to `PackageSearchResource` filtered by `string.Equals(p.Identity.Id, query, StringComparison.OrdinalIgnoreCase)`) so exact package IDs are reliably found even when a common prefix would push them past the first search page.
- **Pagination & `Truncated` Detection**: Standard `PackageSearchResource.SearchAsync` returns `IEnumerable<IPackageSearchMetadata>` for the requested window without a global total match count. For standard relevance sorting on a single feed, `csnav` requests `skip: offset, take: limit + 1` to determine `Truncated = count > limit` and `NextOffset = Truncated ? offset + limit : null`. When client-side sorting (`downloads` or `name`) or multi-feed merging is active, `csnav` fetches a bounded window (`Math.Max(offset + limit + 1, 100)`) from each feed, deduplicates by package ID (keeping the highest version / max download count), sorts, and slices `[offset .. offset + limit]`.

#### Search Metadata Extracted (`IPackageSearchMetadata`):
- `Id`: `Identity.Id` (e.g., `Polly`)
- `Version`: `Identity.Version.ToNormalizedString()` (respecting `--prerelease`)
- `Description`: `Description` / `Summary`
- `Authors`: `Authors`
- `TotalDownloads`: `DownloadCount`
- `ProjectUrl`: `ProjectUrl?.ToString()`
- `Tags`: Split `Tags` on whitespace/commas
- `Verified`: Mapped from `PrefixReserved` (`bool` indicating verified package prefix on NuGet.org)

---

### 5.2. Package README Pipeline (`csnav package readme`)
```mermaid
flowchart TD
    Req["README Request (PackageId, Version?, Source?)"] --> ResolveVer["Resolve Target Version (Explicit, Workspace, or Latest Stable)"]
    ResolveVer --> CheckCache{"Cached in PmadCSharpNav or ~/.nuget/packages?"}
    CheckCache -->|Yes| ReadDisk["Read readme.md / nuspec <readme> file from disk"]
    CheckCache -->|No| CheckFlatContainer["Check ServiceIndex ReadmeUriTemplate or v3-flatcontainer .nuspec"]
    CheckFlatContainer -->|ReadmeUriTemplate 200| SaveCache["Return README content"]
    CheckFlatContainer -->|Nuspec has no <readme>| FallbackDesc["PackageReadmeResponse(Found=false, FallbackSummary=nuspec.Description, ProjectUrl=...)"]
    CheckFlatContainer -->|Non-V3 or Readme in .nupkg| DownloadPkg["Download .nupkg to PmadCSharpNav cache & extract"]
    DownloadPkg --> ReadDisk
    ReadDisk --> CheckFound{"README found?"}
    CheckFound -->|Yes| Resp["PackageReadmeResponse(Found=true, Content=...)"]
    CheckFound -->|No| FallbackDesc
```

#### Fallback & Caching Behavior for READMEs:
- **Direct Cache Check**: `GetPackageReadmeAsync` checks `PmadCSharpNav/packages/<id>/<version>/readme.md` directly (regardless of whether `.complete` is present) and then `~/.nuget/packages/<id>/<version>/` (via `<readme>` in `<id>.nuspec`, falling back to case-insensitive `readme.md` at the package root).
- **V3 `ReadmeUriTemplate` Fast Path**: On a cache miss against a V3 feed exposing `ServiceIndexResourceV3` (`ReadmeUriTemplate/6.13.0`), `csnav` fetches the raw Markdown directly over HTTP:
  - **HTTP 200**: Returns `Found = true` and optionally saves `readme.md` into `PmadCSharpNav/packages/<id>/<version>/readme.md` (without creating `.complete`).
  - **HTTP 404**: Queries `PackageMetadataResource` (or the V3 `.nuspec` in flat container) to populate `FallbackSummary` and `ProjectUrl` without downloading the `.nupkg`.
- **Legacy / Pre-2020 Packages**: Older NuGet packages often did not embed a `readme.md`. Checking `.nuspec` metadata (`<readme>` element) or `PackageMetadataResource` first avoids downloading the entire `.nupkg` when a legacy package has no embedded README. When no README is present, `Found` is set to `false`, and the response populates `FallbackSummary` from the package `.nuspec` `<description>` and provides `ProjectUrl` so the agent/user is immediately informed where to find documentation.

---

### 5.3. Version, Target Framework & Direct Dependency Selection (For `decompile`, `inspect`, `search`)
1. **Version Resolution (when omitted)**:
   - **Workspace Match**: If a solution snapshot is currently loaded (`ISolutionWorkspace.TryGetCurrentSnapshot()`), inspect project references for `<id>`:
     - Check `project.MetadataReferences` file paths matching `[\\/]<id-lower>[\\/](<version>)[\\/](lib|ref)[\\/]` in the NuGet packages folder.
     - Also inspect `libraries` keys (`"<PackageId>/<Version>"`) in `obj/project.assets.json` (adjacent to each project's `FilePath`) so pure metapackages such as `Polly`—which contribute no `lib/` DLL of their own to `MetadataReferences`—still match the exact version referenced by the solution.
   - **Remote Feed**: Query feed via `FindPackageByIdResource.GetAllVersionsAsync` and select the highest non-prerelease version (or highest prerelease if no stable version exists).
   - **Offline Fallback**: Highest version found in local caches (`PmadCSharpNav/packages` with `.complete`, and global NuGet cache).
2. **Target Framework (TFM) Selection**:
   - Note that Roslyn `Project` has no direct `TargetFramework` property; infer the workspace's preferred TFM from `--framework`, or from the preferred `Project.Name` parenthesized suffix (e.g., `MyApp (net8.0)`) or `Project.OutputFilePath` path segments parsed via `NuGetFramework.ParseFolder`, defaulting to `net10.0`.
   - Use `FrameworkReducer.GetNearest` (converting folder names with `NuGetFramework.ParseFolder`):
     - **For `decompile`**: Prefer `lib/<nearest>` first (contains IL method bodies); fallback to `ref/<nearest>` (`IsReferenceAssemblyOnly = true`).
     - **For `inspect` and `search`**: Prefer `lib/<nearest>` (or `ref/<nearest>`) and load adjacent XML doc files (`<Assembly>.xml`).
3. **1-Hop Direct Dependency Resolution (Metapackages & Split-Assembly Packages)**:
   - Many modern NuGet packages split their primary types into a companion dependency or act as metapackages (e.g., `Polly` v8 defines `ResiliencePipeline` in `Polly.Core`; `MediatR` v12 defines `IRequest<T>` in `MediatR.Contracts`).
   - After resolving the primary package, `INuGetPackageResolver` inspects `NuspecReader.GetDependencyGroups()`, selects the nearest compatible dependency group via `FrameworkReducer.GetNearest`, and resolves strictly 1-hop direct package dependencies with bounded parallelism (`MaxDegreeOfParallelism = 4`) on a best-effort basis:
     - Skip built-in runtime/BCL/self packages (`System.*`, `Microsoft.NETCore.*`, `NETStandard.Library`, `Microsoft.CSharp`, `Microsoft.VisualBasic`, `runtime.*`, and self-references matching the primary `PackageId`).
     - Resolve each dependency using `VersionRange.MinVersion` (or, when `MinVersion` is null, the highest available version matching the `VersionRange`, skipping on best-effort failure).
   - Primary package `.dll`s are stored in `ResolvedNuGetPackage.AssemblyPaths`, and 1-hop dependency `.dll`s are stored in `ResolvedNuGetPackage.DependencyAssemblyPaths`.
   - If the primary package is a pure metapackage (`AssemblyPaths.Count == 0`) and `DependencyAssemblyPaths.Count > 0`, `PACKAGE_TFM_NOT_FOUND` is not thrown; its 1-hop dependency assemblies serve as the package's assemblies.

---

## 6. Engine Integration Across Verbs

### 6.1. Domain & Port Interfaces (`Pmad.CSharpNav.Application.Ports`)

```csharp
public sealed record ResolvedNuGetPackage(
    string PackageId,
    string Version,
    string TargetFramework,
    IReadOnlyList<string> AssemblyPaths,
    bool IsReferenceAssemblyOnly,
    string? ReadmePath = null,
    IReadOnlyList<string>? DependencyAssemblyPaths = null)
{
    public IReadOnlyList<string> AllAssemblyPaths =>
        DependencyAssemblyPaths is { Count: > 0 }
            ? [.. AssemblyPaths, .. DependencyAssemblyPaths]
            : AssemblyPaths;
}

public interface INuGetPackageResolver
{
    Task<ResolvedNuGetPackage> ResolvePackageAsync(
        string packageSpec,
        string? targetFramework = null,
        string? nugetSource = null,
        string? workspaceDirectory = null,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default);

    Task<PackageSearchResponse> SearchPackagesAsync(
        PackageSearchRequest request,
        CancellationToken ct = default);

    Task<PackageReadmeResponse> GetPackageReadmeAsync(
        PackageReadmeRequest request,
        IWorkspaceSnapshot? snapshot = null,
        CancellationToken ct = default);
}
```

*(Consistent with `ISolutionWorkspace.GetStatusAsync()` returning `WorkspaceStatusResponse`, `Pmad.CSharpNav.Application` already references `Pmad.CSharpNav.Contracts`, so `SearchPackagesAsync` and `GetPackageReadmeAsync` return `PackageSearchResponse` and `PackageReadmeResponse` directly without duplicate DTOs.)*

#### Extending Existing Ports, Handlers & Adapters:
- **`ISolutionWorkspace`**: Adds `IWorkspaceSnapshot? TryGetCurrentSnapshot()` so package-targeted queries can opportunistically inspect the loaded solution snapshot without blocking on initial workspace load or failing if the workspace is unhealthy or standalone.
- **Query Handlers (`DecompileMemberHandler`, `ExploreTypeHandler`, `SearchApiHandler`)**:
  - Accept an optional `INuGetPackageResolver? packageResolver = null` constructor parameter so existing unit tests that construct handlers with two arguments remain source-compatible.
  - When `request.Package` is non-whitespace:
    - Validate mutually exclusive options (e.g., throw `NavException("INVALID_REQUEST", ...)` if `File` is set on `DecompileRequest`/`ExploreTypeRequest`, or if `Project`/`Scope=source`/`Scope=solution` is set on `SearchApiRequest`).
    - Obtain `snapshot = _workspace.TryGetCurrentSnapshot()` (never calling `GetCurrentSnapshotAsync`) so standalone daemons and loading/unhealthy workspaces work seamlessly.
    - Resolve the package via `INuGetPackageResolver.ResolvePackageAsync(...)`, invoke the package-aware engine method, and populate `PackageId`, `PackageVersion`, `TargetFramework`, plus `SnapshotVersion = snapshot?.SnapshotVersion` and `Stale = snapshot?.IsStale == true ? true : null`.
    - In `SearchApiHandler`, if `Pattern`, `Patterns`, and `Doc` are all omitted, default `Pattern` to `"*"`, and set `Scope = $"package:{resolved.PackageId}@{resolved.Version}"`.
- **`DecompileCriteria` & `ILSpyDecompiler`**:
  - `DecompileCriteria` adds `ResolvedNuGetPackage? Package = null`.
  - When `Package` is present:
    - Require `Type` or `Symbol` (`INVALID_REQUEST` if both are omitted).
    - Search `Package.AssemblyPaths` first and fall back to `Package.DependencyAssemblyPaths` (optionally filtered by `criteria.Assembly` if specified) for the assembly defining `Type` / `Symbol`. If no assembly in the package or its 1-hop dependencies defines the requested type, throw `NavException("TYPE_NOT_FOUND", ...)`.
    - Configure `UniversalAssemblyResolver` with `AddSearchDirectory(...)` for every directory containing `Package.AllAssemblyPaths` so ILSpy resolves 1-hop dependency types cleanly.
    - Follow `[TypeForwardedTo]` (`typeDefinition.ParentModule != typeSystem.MainModule`) across `Package.AllAssemblyPaths` in addition to `runtimeDir`.
    - Fix `DecompileInternal` to pass `typeDefinition.FullTypeName` (rather than the raw input `fullTypeName`) to `decompiler.DecompileTypeAsString(...)` and return `Type: typeDefinition.FullName`, ensuring unqualified type names like `--type Log` or `--type JsonConvert` succeed when `--member` is omitted.
    - Support `fallbackTypeFromSymbol` / `fallbackMemberFromSymbol` across `Package.AllAssemblyPaths` so unprefixed dotted symbols such as `Polly.ResiliencePipeline.ExecuteAsync` resolve cleanly.
- **`ITypeExplorer` & `RoslynTypeExplorer`**:
  - `ITypeExplorer` adds `Task<TypeExplorationResult?> ExploreTypeInPackageAsync(ResolvedNuGetPackage package, string typeName, ExploreOptions options, CancellationToken ct = default)`.
  - Restrict lookup strictly to `IAssemblySymbol` instances for `package.AssemblyPaths` (first) and `package.DependencyAssemblyPaths` (second)—never fall through to runtime BCL references when searching a package.
  - Match unqualified generic type names (e.g., `"AbstractValidator<T>"` against ``type.MetadataName == "AbstractValidator`1"`` or `type.Name == "AbstractValidator"`) and traverse nested types (`type.GetTypeMembers()`).
- **`IApiSearchEngine` & `RoslynApiSearchEngine`**:
  - `IApiSearchEngine` adds `Task<IReadOnlyList<ApiDefinition>> SearchPackageAsync(ResolvedNuGetPackage package, ApiSearchCriteria criteria, CancellationToken ct = default)`.
  - **Companion 1-Hop Inclusion Rule**: Scan `package.AssemblyPaths` plus any `DependencyAssemblyPaths` whose assembly/file name starts with `$"{package.PackageId}."` (case-insensitive, e.g., `Polly.*`, `MediatR.*`), or all `DependencyAssemblyPaths` when `package.AssemblyPaths.Count == 0` (pure metapackage).
  - **Cache Key Isolation**: `RoslynApiSearchEngine._assemblyCache` is currently keyed solely by assembly name. For package searches, key both `_assemblyCache` and the MVID disk cache file by assembly identity + PE MVID (`PEReader`/`MetadataReader.GetModuleVersionId()`) + XML doc presence (`hasXml`) so querying different package versions (e.g., `Polly@7.2.4` vs `Polly@8.4.2`) or TFMs (`net8.0` vs `netstandard2.0`) on the same daemon never returns stale APIs.

### 6.2. `inspect` & `search` In-Memory Assembly Compilation
Roslyn requires a `Compilation` to inspect `INamedTypeSymbol` hierarchies and XML doc comments.
`Pmad.CSharpNav.Infrastructure` introduces `AdHocPackageCompilationFactory`:
- Constructs a lightweight `CSharpCompilation.Create("PackageInspection")` referencing:
  - Cached `PortableExecutableReference` instances for managed .NET runtime assemblies in `RuntimeEnvironment.GetRuntimeDirectory()` (filtering DLLs via `PEReader.HasMetadata` so native binaries such as `coreclr.dll` and `clrjit.dll` are skipped cleanly, ensuring BCL base classes, interfaces, and parameter types never resolve as `IErrorTypeSymbol`).
  - All package and 1-hop dependency `.dll`s from `ResolvedNuGetPackage.AllAssemblyPaths`, loaded into memory via `MetadataReference.CreateFromImage(File.ReadAllBytes(dllPath), documentation: docProvider)` so Windows file handles are never held open on `PmadCSharpNav/packages`.
  - For each package assembly, attaches an `XmlDocumentationProvider` via `RoslynSolutionWorkspace.GetDocumentationProvider(dllPath)` (changed from `private static` to `internal static`) when `<AssemblyName>.xml` exists alongside the `.dll`.
- `RoslynTypeExplorer` and `RoslynApiSearchEngine` inspect these assemblies using their existing type resolution, documentation extraction, and MVID disk caching pipelines.

---

## 7. Standalone (Solution-less) Execution

When any package command (`package search`, `package readme`, or `decompile`/`inspect`/`search` with `--package`) is run outside of a C# solution directory (or when `server status` / `server stop` is run with no solution present):
1. `NavDiscovery.IsStandalone(string solutionPath)` returns `true` for `NavConstants.StandaloneSolutionSentinel` (`"__standalone__"`). Both `NavDiscovery.ComputeSolutionHash` and `NavDiscovery.WriteDiscoveryFileAsync` check `IsStandalone(...)` before calling `Path.GetFullPath(...)`, ensuring a single shared standalone daemon is reused across solution-less directories.
2. `NavDaemonClient.ResolveSolutionPath(specifiedSolution, allowStandalone: true)`:
   - Still throws `FileNotFoundException` if an explicit `--solution` path was provided and does not exist.
   - Only returns `NavConstants.StandaloneSolutionSentinel` when `specifiedSolution` is omitted and no `.slnx`, `.sln`, or `.csproj` is found walking upward.
3. `NavDaemonClient` uses a shared `NormalizeSolutionPath(string solutionPath)` helper (returning `StandaloneSolutionSentinel` as-is when `NavDiscovery.IsStandalone` is `true`, otherwise `Path.GetFullPath`) across **all** daemon lifecycle methods (`EnsureDaemonRunningAsync`, `GetRunningDiscoveryAsync`, AND `StopDaemonAsync`) so contract-version mismatch restarts and `server stop` hash `__standalone__` consistently.
   - In `StartBackgroundServer`, set `workingDir = null` when standalone, and print `"standalone mode"` in startup progress messages instead of `Path.GetFileName("__standalone__")`.
   - In `ServerCommand`, `server status` and `server stop` call `ResolveSolutionPath(specifiedSolution, allowStandalone: true)` so users and tests can inspect or stop a standalone daemon from solution-less directories.
4. When `Pmad.CSharpNav.Server` starts with `--solution __standalone__`:
   - Detect `NavDiscovery.IsStandalone(solutionPath)` **before** `Path.GetFullPath`, `File.Exists`, and the `.sln`/`.slnx`/`.csproj` extension check.
   - Instantiate `NullSolutionWorkspace` (`State = "ready"`, `TryGetCurrentSnapshot()` returns `null`, `GetCurrentSnapshotAsync`/`SyncDocumentAsync`/`ReloadSolutionAsync` throw `NavException("SOLUTION_REQUIRED", ...)`, and `GetStatusAsync` reports `SolutionName = "Standalone"`, `SolutionPath = "__standalone__"`, `ProjectCount = 0`).
   - Skip `workspace.InitializeAsync()` and skip creating/starting `DebouncedFileWatcher`.
5. To honor a local `nuget.config` when talking to a standalone daemon (or when running from a subdirectory), the CLI populates `WorkingDirectory = Directory.GetCurrentDirectory()` on package requests.

---

## 8. Server REST API & Contracts

### 8.1. Daemon Endpoints
| Endpoint | Method | Description |
| :--- | :--- | :--- |
| `/api/packages/search` | `POST` | Search remote/local NuGet packages by query |
| `/api/packages/readme` | `POST` | Retrieve a package's README Markdown content |
| `/api/decompile` | `POST` | Decompile type or member (extended with `package`, `nugetSource`) |
| `/api/explore` | `POST` | Inspect type members (extended with `package`, `nugetSource`) |
| `/api/api-search` | `POST` | Search APIs (extended with `package`, `nugetSource`) |

### 8.2. Request / Response Contracts (`Pmad.CSharpNav.Contracts`)
- In `NavConstants`:
  - Bump `CurrentContractVersion` to `2` in PR 1 (and to `3` in PR 2 if shipped separately, so running daemons auto-restart when new endpoints are introduced).
  - Add `StandaloneSolutionSentinel = "__standalone__"`, `PackageSearchDefaultLimit = 20`, and `PackageSearchMaxLimit = 100`.
- Add `PackageCleanResponse` for `csnav package clean --format json`:
  ```csharp
  public sealed record PackageCleanResponse(
      string CacheDirectory,
      int RemovedPackages,
      long ReclaimedBytes,
      int SkippedFiles = 0);
  ```

#### Package Search Contracts:
```csharp
public sealed record PackageSearchRequest(
    string Query,
    bool Prerelease = false,
    bool ExactMatch = false,
    string SortBy = "relevance", // "relevance", "downloads", "name"
    int Limit = NavConstants.PackageSearchDefaultLimit,
    int Offset = 0,
    string? NuGetSource = null,
    string? WorkingDirectory = null);

public sealed record PackageSearchItemDto(
    string Id,
    string Version,
    string Description,
    string? Authors,
    long? TotalDownloads,
    string? ProjectUrl,
    IReadOnlyList<string> Tags,
    bool Verified);

public sealed record PackageSearchResponse(
    string Query,
    int TotalMatches,
    int Offset,
    int Limit,
    bool Truncated,
    IReadOnlyList<PackageSearchItemDto> Results,
    int? NextOffset = null);
```

#### Package README Contracts:
```csharp
public sealed record PackageReadmeRequest(
    string Package,
    string? Version = null,
    string? NuGetSource = null,
    string? WorkingDirectory = null);

public sealed record PackageReadmeResponse(
    string PackageId,
    string Version,
    bool Found,
    string? Content,
    string? FallbackSummary = null,
    string? ProjectUrl = null);
```

#### Extended Existing Contracts (`Decompile`, `ExploreType`, `SearchApi`):
- `DecompileRequest`, `ExploreTypeRequest`, and `SearchApiRequest` add:
  ```csharp
  string? Package = null,
  string? NuGetSource = null,
  string? WorkingDirectory = null
  ```
- `DecompileResponse`, `ExploreTypeResponse`, and `SearchApiResponse` add optional resolved package metadata (omitted in JSON when `null`):
  ```csharp
  string? PackageId = null,
  string? PackageVersion = null,
  string? TargetFramework = null
  ```

### 8.3. Structured Error Codes
| Error Code | Trigger Condition |
| :--- | :--- |
| `INVALID_REQUEST` | Mutually exclusive flags (e.g., `--package` with `--file`, `--project`, or `--scope source`), invalid `--sort-by`, or missing required target (`--type`/`--symbol`). |
| `INVALID_PACKAGE_SPEC` | Malformed package identifier or version, or conflicting inline `@version` and `--package-version`. |
| `PACKAGE_NOT_FOUND` | Package ID or specified version was not found on configured feeds or cache. |
| `PACKAGE_TFM_NOT_FOUND` | Package has no managed assemblies under `lib/` or `ref/` (and no resolvable 1-hop dependencies). |
| `TYPE_NOT_FOUND` | Specified `--type` was not found in any assembly within the package. |
| `NUGET_SOURCE_UNAVAILABLE` | Configured or specified NuGet feed could not be reached. |
| `SOLUTION_REQUIRED` | A solution-only command (`references`, `definition`, `implementations`) was invoked against a standalone daemon. |

---

## 9. Output Formatting Specifications

### 9.1. `csnav packages` Output
* **Markdown (Default)**:
  Formatted as a concise, high-density table:
  ```markdown
  | Package ID | Latest Version | Downloads | Description |
  | :--- | :--- | :--- | :--- |
  | **Polly** | 8.4.2 | 412M | Resilience and transient-fault-handling library. |
  | **Polly.Core** | 8.4.2 | 198M | Core interfaces and abstractions for Polly. |
  ```
* **Text (`--format text`)**: Plain-text aligned summary lines (`<Id> <Version> (<Downloads> downloads) - <Description>`).
* **JSON (`--format json`)**: Standard `PackageSearchResponse` JSON structure for AI agent consumption.

### 9.2. `csnav readme` Output
* **Markdown (Default) & Text (`--format text`)**: Emits the exact raw, unrendered Markdown directly to `stdout` (or a structured fallback summary + project URL notice if `Found == false`). This preserves the original Markdown content cleanly without ANSI escape artifacts, making it optimal for piping into pagers (`glow`, `less`), writing to disk, or consumption by AI agents.
* **JSON (`--format json`)**: Returns a `PackageReadmeResponse` containing metadata (`packageId`, `version`, `found`, `projectUrl`, `fallbackSummary`) and the full raw markdown string under `content`.

### 9.3. `csnav package clean` Output
* **Markdown (Default)**: Concise status line reporting removed package count, reclaimed bytes (human-formatted), cache directory, and any skipped locked files if `SkippedFiles > 0`.
* **Text (`--format text`)**: Plain-text summary (`Cleaned <N> package version(s), reclaimed <Size> from <CacheDirectory>` + optional skipped warning).
* **JSON (`--format json`)**: Standard `PackageCleanResponse` JSON structure.

### 9.4. Resolved Package Metadata on `decompile`, `inspect`, and `search`
When `PackageId` is non-null on `DecompileResponse`, `ExploreTypeResponse`, or `SearchApiResponse`:
* **JSON (`--format json`)**: `packageId`, `packageVersion`, and `targetFramework` are included automatically via `NavJsonSerializer`.
* **Markdown & Text**:
  - `OutputFormatter.FormatDecompile`: Appends `// Package: <PackageId>@<PackageVersion> (<TargetFramework>)` in the header comments.
  - `OutputFormatter.FormatExplore`: Includes `- **Package:** `<PackageId>@<PackageVersion>` (<TargetFramework>)` (markdown) or `Package: <PackageId>@<PackageVersion> (<TargetFramework>)` (text) in the type header.
  - `OutputFormatter.FormatApiSearch`: Appends ` — <PackageId>@<PackageVersion> (<TargetFramework>)` to the search heading line.

---

## 10. Testing Plan

1. **Deterministic Offline Test Fixture (Default `dotnet test`)**:
   - All unit and integration tests run **100% offline and deterministically** with zero external network dependencies.
   - Test helpers generate synthetic `.nupkg` archives into a temporary local directory feed (using Roslyn-compiled DLLs, XML documentation files, `README.md`, a split-assembly 1-hop dependency pair, a pure metapackage, and a legacy README-less package), pass `--nuget-source <tempFeedDir>`, and set `CSNAV_PACKAGES_DIR` to an isolated temporary cache directory so tests never mutate the developer's real cache.
2. **Unit & Infrastructure Tests (`Pmad.CSharpNav.Application.Tests`, `Pmad.CSharpNav.Infrastructure.Tests`, `Pmad.CSharpNav.Domain.Tests`)**:
   - Update `FakeSolutionWorkspace`, `FakeTypeExplorer`, and `FakeApiSearchEngine` in `Pmad.CSharpNav.Application.Tests` for new port members, and add handler unit tests for `--package` orchestration and validation (`INVALID_REQUEST`, `INVALID_PACKAGE_SPEC`).
   - Contract JSON serialization/deserialization round-trip tests (`PackageSearchResponse`, `PackageReadmeResponse`, `PackageCleanResponse`, extended `Decompile`/`ExploreType`/`SearchApi` contracts).
   - Package search against local directory repository (including `--exact-match`, `--prerelease`, and `--sort-by`).
   - README extraction from `.nupkg` archive (including `<readme>` relative paths in `.nuspec`) and verification of fallback behavior when README is absent.
   - Version resolution (workspace match including `obj/project.assets.json`, latest stable vs. prerelease filtering, and offline cache fallback).
   - 1-hop direct dependency resolution for split-assembly and metapackages (e.g., resolving a type defined in a 1-hop dependency), plus cache key isolation across multiple versions/TFMs of the same assembly name.
3. **Integration Tests (`Pmad.CSharpNav.IntegrationTests`)**:
   - Register `PackageCommand` in `CliCommandVerbTests.CreateTestRoot` and `SkillCliSmokeMatrixTests.CreateCliRoot` (ensuring every documented `csnav` command in `skills/csharp-nav/SKILL.md` parses cleanly).
   - End-to-end offline CLI & daemon tests against the synthetic `.nupkg` feed for `packages`/`package search`, `readme`/`package readme`, `inspect --package`, `search --package`, `decompile --package` (including 1-hop resolution and unqualified type names), `package clean` (verifying Windows DLL handles are not locked), and standalone execution (`--solution __standalone__`, `server status`, `server stop` from a solution-less directory).
4. **Optional Live `nuget.org` Smoke Tests**:
   - Live tests querying `Polly`, `MediatR`, `Dapper`, and `Newtonsoft.Json` against `nuget.org` are gated behind an opt-in environment variable (`CSNAV_LIVE_NUGET_TESTS=1`) so offline and CI builds remain deterministic and flake-free.

---

## 11. Delivery Plan (2-PR Breakdown)

### PR 1: Core NuGet Package Resolution, Standalone Daemon Mode & `--package` on `decompile`, `inspect`, `search` (+ `package clean`)
1. **Contracts (`Pmad.CSharpNav.Contracts`)**:
   - Bump `NavConstants.CurrentContractVersion` to `2` and add `NavConstants.StandaloneSolutionSentinel = "__standalone__"`.
   - Add `PackageCleanResponse`.
   - Add `NavDiscovery.IsStandalone(...)`, shared `GetBaseDataDirectory()`, and `NavDiscovery.GetPackagesDirectory()` (honoring `CSNAV_PACKAGES_DIR`); update `ComputeSolutionHash` and `WriteDiscoveryFileAsync` to bypass `Path.GetFullPath` for `StandaloneSolutionSentinel`.
   - Extend `DecompileRequest`, `ExploreTypeRequest`, and `SearchApiRequest` with `Package`, `NuGetSource`, and `WorkingDirectory`; extend their responses with `PackageId`, `PackageVersion`, and `TargetFramework`.
2. **Application (`Pmad.CSharpNav.Application`)**:
   - Add `ResolvedNuGetPackage` and `INuGetPackageResolver.ResolvePackageAsync(...)`.
   - Add `ISolutionWorkspace.TryGetCurrentSnapshot()`, `DecompileCriteria.Package`, `ITypeExplorer.ExploreTypeInPackageAsync`, and `IApiSearchEngine.SearchPackageAsync`.
   - Update `DecompileMemberHandler`, `ExploreTypeHandler`, and `SearchApiHandler` (with optional `INuGetPackageResolver? = null`) to validate options, resolve packages via `TryGetCurrentSnapshot()`, and populate package metadata.
3. **Infrastructure (`Pmad.CSharpNav.Infrastructure`)**:
   - Reference `NuGet.Protocol`.
   - Implement `NuGetPackageResolver` (strict package specifier parser/validator, source resolution from `nuget.config`, workspace version match via `MetadataReferences` + `obj/project.assets.json`, remote/offline version resolution, read-through lookup from `PmadCSharpNav/packages` with `.complete` and global NuGet cache, cross-process lock + atomic extraction, TFM inference & `FrameworkReducer`, and bounded-parallel 1-hop direct dependency resolution).
   - Make `RoslynSolutionWorkspace.GetDocumentationProvider` `internal static` and implement `AdHocPackageCompilationFactory` (filtering runtime DLLs via `PEReader.HasMetadata` and loading package DLLs in-memory via `MetadataReference.CreateFromImage`).
   - Update `ILSpyDecompiler` (search directories for 1-hop dependencies, `[TypeForwardedTo]` across package assemblies, `typeDefinition.FullTypeName` fix for unqualified types, and dotted-symbol fallback across package assemblies), `RoslynTypeExplorer` (package-restricted lookup + nested/unqualified generic matching), and `RoslynApiSearchEngine` (companion 1-hop inclusion + MVID/XML-keyed cache isolation).
   - Add `NullSolutionWorkspace` for standalone daemon execution.
4. **Server & CLI (`Pmad.CSharpNav.Server`, `Pmad.CSharpNav.Cli`)**:
   - Support `--solution __standalone__` in `Server/Program.cs` (detected before path/extension checks, using `NullSolutionWorkspace` and skipping `InitializeAsync` and `DebouncedFileWatcher`).
   - Update `NavDaemonClient` with `ResolveSolutionPath(..., allowStandalone: true)` and shared `NormalizeSolutionPath` across `EnsureDaemonRunningAsync`, `GetRunningDiscoveryAsync`, and `StopDaemonAsync` (plus `workingDir = null` in `StartBackgroundServer`); update `ServerCommand` (`status`/`stop`) to allow standalone resolution when `--solution` is omitted.
   - Add `--package` and `--nuget-source` options to `DecompileCommand`, `InspectCommand`, and `SearchCommand` (defaulting `pattern` to `"*"` when `--package` is set and `pattern`/`--doc` are omitted), and render resolved package metadata in `OutputFormatter`.
   - Add `csnav package clean` command (`PackageCommand.cs`) and `OutputFormatter` formatting for `PackageCleanResponse`.
5. **Tests**:
   - Update test fakes (`FakeSolutionWorkspace`, `FakeTypeExplorer`, `FakeApiSearchEngine`), `CliCommandVerbTests`, and `SkillCliSmokeMatrixTests`.
   - Add offline synthetic `.nupkg` fixture and unit/integration tests for package resolution, 1-hop dependencies, cache isolation, standalone mode, `decompile --package`, `inspect --package`, `search --package`, and `package clean`.

---

### PR 2: Package Discovery (`csnav package search` / `packages`), Package README (`csnav package readme` / `readme`) & Skill Documentation
1. **Contracts (`Pmad.CSharpNav.Contracts`)**:
   - Bump `NavConstants.CurrentContractVersion` (to `3` if shipped separately from PR 1) and add `PackageSearchDefaultLimit = 20`, `PackageSearchMaxLimit = 100`.
   - Add `PackageSearchRequest`, `PackageSearchItemDto`, `PackageSearchResponse`, `PackageReadmeRequest`, and `PackageReadmeResponse`.
2. **Application & Infrastructure (`Pmad.CSharpNav.Application`, `Pmad.CSharpNav.Infrastructure`)**:
   - Add `SearchPackagesAsync` and `GetPackageReadmeAsync` to `INuGetPackageResolver` and `NuGetPackageResolver` (including `--exact-match` via `PackageMetadataResource`, `--sort-by` validation, multi-feed deduplication, sorting by `relevance`/`downloads`/`name`, V3 `ReadmeUriTemplate` / `.nuspec` `<readme>` extraction without `.complete` side effects, and `.nuspec` `<description>` fallback).
   - Add `SearchPackagesHandler` and `GetPackageReadmeHandler`.
3. **Server & CLI (`Pmad.CSharpNav.Server`, `Pmad.CSharpNav.Cli`)**:
   - Map `POST /api/packages/search` and `POST /api/packages/readme` in `Server/Program.cs`.
   - Add `csnav package search` (alias `csnav packages`) and `csnav package readme` (alias `csnav readme`) in `PackageCommand.cs`, plus formatting in `OutputFormatter.cs`.
4. **Documentation & Tests**:
   - Update `skills/csharp-nav/SKILL.md` and `README.md` with arbitrary NuGet package workflows (`packages`, `readme`, `--package`, `package clean`).
   - Add offline synthetic-feed unit and integration tests for `package search` and `package readme` (including standalone execution, `SkillCliSmokeMatrixTests`, and fallback behavior), plus opt-in `CSNAV_LIVE_NUGET_TESTS=1` smoke tests.
