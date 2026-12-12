# 06 — dbsp-net as an in-tree submodule, IVM part on net10.0/net11.0 only

Question: can dbsp-net be included in fabricator the way engineered-wood is (git submodule at the repo root,
`ProjectReference` from a fabricator project), with the IVM assembly built for **net10.0 and net11.0 only**
(no net8.0), and does that remove the dependency problems recorded in [03-dbspnet.md](03-dbspnet.md) §8.3 and
[05-fabricator-integration.md](05-fabricator-integration.md) §8.4?

Everything below was measured on 2026-12-12 in a scratch copy, nothing was built inside `D:\repos\dbsp-net`,
`D:\repos\fabricator-extension` or `D:\repos\fx-v2-pick` (their `git status` is unchanged), nothing committed.

Labels: **MEASURED** = built/run/counted here; **READ** = read in code or package metadata at the cited place;
**INFERRED** = my conclusion, not measured.

Scratch root (all paths below are relative to it): the session scratchpad, folder `dbspsub`
(`logs\` holds every restore/build/publish/run log quoted here).

---

## 0. Setup

| item | value |
|---|---|
| SDK | **11.0.101** (installed: 8.0.428, 9.0.3xx, 10.0.404/405, 11.0.101; runtimes 10.0.16, 11.0.1). `dotnet --version` in fabricator's root and `dotnet/` = 11.0.101 (no `global.json` there) (MEASURED). fabricator CI installs `8.0.x 10.0.x 11.0.x` (READ `distribution.yml:206-212`, `installer-core.yml:162-168`) |
| engineered-wood | copy of fabricator's submodule at **`5921d7f9`** (`git archive`, so no `parquet-testing`, no `bin/obj`). `git describe` = `v0.4.0-917-g5921d7f9`; its `src/Directory.Build.props` sets `<Version>0.4.0</Version>` (READ) |
| dbsp-net, variant `head` | `D:\repos\dbsp-net` HEAD **`df57304`** = local branch `feature/pit-operator` |
| dbsp-net, variant `main` | **`origin/main` = `28c55e7`** (the local remote-tracking ref; a `git fetch --dry-run` shows upstream has since moved to `a153274`, not analysed) |
| layout | `head\` and `main\` each mimic fabricator: `.editorconfig` + `VERSION` copied from fabricator's root, `engineered-wood\`, `dbsp-net\`, `dotnet\Directory.Build.props` (verbatim copy of fabricator's) and `dotnet\Fabricator.Ivm.Probe\` |
| probe | `Fabricator.Ivm.Probe.csproj`: Exe, `TargetFrameworks net10.0;net11.0` (overrides fabricator's `net11.0;net10.0;net8.0`), `PackageReference Apache.Arrow 23.0.0`, `ProjectReference` to `engineered-wood\src\EngineeredWood.DeltaLake.Table` (as `Fabricator.Delta` does) and to dbsp-net's `Core`, `Sql`, `Arrow`, `Persistence` (not the EW connector) |
| stand-in host | `dotnet\Fabricator.Comp\`: knows EW only (like the composition root `Fabricator.SqlServer` → `Fabricator.Delta` → EW), loads `Fabricator.Ivm.Probe` **by simple name** at run time and resolves assemblies from its own directory (as fabricator's bridge context resolves the managed directory) |

---

## 1. Which props govern which project (MEASURED, `dotnet msbuild -getProperty`)

| project | Directory.Build.props | Directory.Packages.props (CPM) | TFM(s) | TWAE | AnalysisLevel | signed |
|---|---|---|---|---|---|---|
| `Fabricator.Ivm.Probe` | `dotnet\Directory.Build.props` (fabricator's) | none (fabricator has no CPM) | net10.0;net11.0 | false | — | no |
| `DbspNet.Core` / `.Sql` | `dbsp-net\Directory.Build.props` | `dbsp-net\Directory.Packages.props` | net10.0 | **true** | **latest-recommended** | no |
| `DbspNet.Arrow` / `.Persistence` | same (TFM set again in the csproj) | same | net10.0 | **true** | latest-recommended | no |
| `EngineeredWood.DeltaLake.Table` | `engineered-wood\src\Directory.Build.props` (imports the root one) | `engineered-wood\Directory.Packages.props` | net10.0;net8.0;netstandard2.0 | false in eval (true for net10/net11 legs, READ `src/Directory.Build.props`) | — | **yes** (Clast.snk) |
| `EngineeredWood.Core` | same | same | net11.0;net10.0;net8.0;netstandard2.0 | as above | — | yes |

- fabricator's `Directory.Build.props` (TFMs, `RollForward`, `RuntimeIdentifier win-x64`, `Version` from
  `VERSION`, `EnforceCodeStyleInBuild`) reaches **only** fabricator's own projects; dbsp-net and EW each stop at
  their own `Directory.Build.props` (MEASURED). dbsp-net assemblies therefore carry version **1.0.0.0** and are
  unsigned; EW's are signed. Mixing signed and unsigned is fine on .NET Core (MEASURED: runs, §4).
- Each submodule restores with **its own** CPM file; the consumer (fabricator project) unifies the graph.

## 2. NuGet resolution in the shared graph (MEASURED, `obj\project.assets.json`, publish `*.deps.json`)

Restore of 12 projects (probe + 4 dbsp-net + 7 EW: Core, Expressions, Expressions.Arrow, Parquet, DeltaLake,
DeltaLake.Table, TableFormat): **exit 0, no NU warnings or errors of any kind** (no NU1605/NU1608/NU1107; the
assets file `logs` array is empty) for both `head` and `main`. Build: 0 errors; the only 16 warnings are EW's
SourceLink "no repository" warnings, an artifact of the `git archive` copy (INFERRED: absent in a real
submodule checkout).

Packages requested in more than one version (identical for net10.0 and net11.0, and for `head` and `main`):

| package | requested by | resolved in the probe | compiled against |
|---|---|---|---|
| **Clast.DatabaseDecimal** | EW Parquet, Expressions.Arrow, DeltaLake.Table: `0.3.0`; dbsp-net Core, Sql: `0.4.0` | **0.4.0** | EW: 0.3.0.0; dbsp-net: 0.4.0.0 |
| ZstdSharp.Port | EW Core: `0.*` (floating); dbsp-net Persistence: `0.8.8` | **0.9.1** | EW: 0.9.1.0; dbsp-net: 0.8.8.0 |
| K4os.Compression.LZ4 | EW Core: `1.3.9`; via K4os.Compression.LZ4.Streams 1.3.8 (dbsp-net): `1.3.8` | **1.3.9** | Streams, Persistence: 1.3.8.0 |
| System.IO.Hashing | EW: `9.*`; dbsp-net Sql, Clast.*: `9.0.0` | **9.0.23** | 9.0.0.0 / 9.0.0.23 |
| Apache.Arrow / Clast.BloomFilter | both 23.0.0 / 0.2.0 | 23.0.0 / 0.2.0 | same |

NuGet takes the highest lower bound, silently; the publish `deps.json` then lists
`EngineeredWood.DeltaLake.Table/0.4.0 -> Clast.DatabaseDecimal 0.4.0` (MEASURED). So the build side never
complains: whether that is safe is a **binary** question (§3).

## 3. Clast.DatabaseDecimal 0.3.0 → 0.4.0 binary compatibility

### 3.1 Public API diff (MEASURED, reflection dump of `lib/net10.0` and `lib/net8.0`, `tools\apidump`)

- Identity: `Clast.DatabaseDecimal, Version=0.3.0.0` / `0.4.0.0`, same `PublicKeyToken=0b0eddb1936076d9`.
- **Removed: exactly two members**, identical for net10.0 and net8.0:
  `DecimalType.set_Precision(byte)` and `DecimalType.set_Scale(byte)`. Both were **`init` accessors**
  (`modreq(IsExternalInit)`, MEASURED) of the `readonly record struct`; 0.4.0 has get-only properties. A caller
  compiled against 0.3.0 that uses `dt with { Scale = … }` or an object initializer breaks on 0.4.0.
- **Added: 69 members**: the new `Binary.DecimalBinary` class + `DecimalByteOrder` enum (raw mantissa
  read/write in either byte order), `SubtractWiden` overloads, span kernels with an out-of-range mask / validity
  bitmap (`Add`, `Subtract`, `Divide`, `Modulus`, `*Widen`). `DecimalType` stays a 2-byte readonly struct.
- Package metadata: same dependency set (System.IO.Hashing 9.0.0); source commits `fbc90820` / `ae1efa36`; the
  README diff documents the new binary access and the nullable-column/mask kernels (READ, nuspec + README).

So 0.4.0 is a **superset except the two init setters**.

### 3.2 What actually crosses (MEASURED, `tools\refcheck`: every TypeRef/MemberRef into the target assembly, decoded signatures, checked against the target's definitions)

| consumer (compiled against) | refs into Clast.DatabaseDecimal | missing in 0.4.0 | missing in 0.3.0 |
|---|---|---|---|
| `EngineeredWood.Expressions.Arrow` (0.3.0.0) | 12 types, 21 members (`AddKernel.AddWiden`, `Subtract`, `MultiplyKernel.MultiplyWiden`, `DivideKernel.DivideWiden`, `ModulusKernel.ModulusWiden`, `ScaleHelper.Rescale256`, `DecimalRange.IsInRange`, `DecimalType.Numeric`, `Decimal128/256`, `Int256`, …) | **0** | 0 |
| `DbspNet.Sql` (0.4.0.0) | 13 types, 34 members | 0 | 0 |
| `DbspNet.Arrow` (0.4.0.0) | 3 types, 2 members (`Binary.DecimalBinary.ReadDecimal128`, …) | 0 | **3** (`DecimalBinary`, `DecimalByteOrder`, `ReadDecimal128`) |
| `DbspNet.Core`, `DbspNet.Persistence` (0.4.0.0) | 1 / 1 types | 0 | 0 |

- At net10.0/net11.0 **only `EngineeredWood.Expressions.Arrow`** references the assembly at all
  (`SparkWideDecimals.cs`, the Spark decimal arithmetic for CHECK constraints / generated columns). Parquet's
  and DeltaLake.Table's package references only matter on netstandard2.0, where the package polyfills `Int128`
  (READ `ExtendedTimestamp.cs:34`, `DeltaLake.Table.csproj` comment; MEASURED: their net10 DLLs have no
  AssemblyRef to it).
- The **shipped fabricator payload** (`build\release-v2\extension\fabricator\fabricator`, v0.2.18, read only)
  gives the same picture: only `EngineeredWood.Expressions.Arrow` references it, 21 members, **0 missing in
  0.4.0** (MEASURED).
- dbsp-net **cannot** go down to 0.3.0: `DbspNet.Arrow` uses `DecimalBinary`, new in 0.4.0 (MEASURED above).
  **0.4.0 is the only version that serves both.**
- EW's own NuGet 0.4.0 packages declare `Clast.DatabaseDecimal 0.3.0` (READ nuspecs), and EW `upstream/main`
  (`b9c22513`, 2026-12-12) still pins 0.3.0 (READ `Directory.Packages.props`). dbsp-net's own EW connector
  therefore already runs EW-compiled-against-0.3.0 on 0.4.0 today (INFERRED from the two).

### 3.3 Controls (MEASURED, `tools\ctlremoved`)

The static check and the runtime are shown to detect a real break: a 10-line program compiled against 0.3.0
using `t with { Scale = 3 }` prints `NUMERIC(10,3)` on 0.3.0 and, with the 0.4.0 DLL dropped in, fails with
`MissingMethodException: Method not found: 'Void Clast.DatabaseDecimal.DecimalType.set_Scale(Byte)'`; `refcheck`
flags exactly that member. Conversely `refcheck` with 0.3.0 as the target reports dbsp-net's 3 missing members.

### 3.4 The other two version skews (MEASURED, same tool)

- ZstdSharp: `DbspNet.Persistence` (built against 0.8.8.0) uses 3 types / 7 members → 0 missing in 0.9.1.
- K4os.Compression.LZ4: `K4os.Compression.LZ4.Streams` 1.3.8 (9 types / 12 members) and `DbspNet.Persistence`
  (2 / 3) → 0 missing in 1.3.9. `K4os.Compression.LZ4.Streams` and `K4os.Hash.xxHash` are published
  automatically with the ProjectReference (03 §8.3 said Streams "must be shipped": it is, by the graph).
- ⚠ EW floats `ZstdSharp.Port 0.*` and `System.IO.Hashing 9.*` (READ). A future breaking 0.x ZstdSharp would hit
  dbsp-net (compiled against 0.8.8) and EW together, without a NuGet warning (INFERRED).

## 4. Runtime: both libraries in one process (MEASURED, `logs\head-run.log`, `logs\main-run.log`)

`dotnet publish -c Release -r win-x64 --self-contained true` into one folder per TFM (as fabricator's default
self-contained payload), then the probe runs:

- **dbsp-net**: `SqlProgram.Compile` of `CREATE TABLE orders (cust INT NOT NULL, amount DECIMAL(18,2) NOT NULL)`
  + `CREATE VIEW totals AS SELECT cust, SUM(amount) AS total, COUNT(*) AS n FROM orders GROUP BY cust`; tick 1
  pushes an Arrow batch of 3 rows with weights `[1,1,1]`, tick 2 a batch `[(1,0.50),(2,3.25)]` with weights
  `[-1,2]`; the output delta (`View.LastDelta` → `ArrowExtensions.ToArrowChanges`) is exactly
  `+(1,100.75,2) +(2,7.00,1)` then `-(1,100.75,2) +(1,100.25,1) -(2,7.00,1) +(2,13.50,3)`.
- **EW**: a Delta table `(id INT, a DECIMAL(38,10), b DECIMAL(38,10))` in a temp dir, 2 rows written,
  `AddConstraintAsync("dec_ok", "a + b > 0 AND a * b > 0 AND a / b > 0")` (evaluated over the existing rows with
  Spark decimal semantics, i.e. through `SparkWideDecimals` → database-decimal's widening kernels), a third row
  accepted, a row with `a + b < 0` refused, a row `(1e-10, 2)` refused although its exact product and quotient
  are positive (Spark's DECIMAL(38,6) result type rounds them to 0, INFERRED from Spark's typing rules; the
  refusal itself is MEASURED, and a first probe version that had this row in the initial data refused the
  constraint for the same reason), read back exactly.

| payload | runtime | order dbsp→EW | order EW→dbsp | loaded |
|---|---|---|---|---|
| head, net10.0 SC | .NET 10.0.16 | PROBE OK | PROBE OK | one `Clast.DatabaseDecimal, Version=0.4.0.0` |
| head, net11.0 SC | .NET 11.0.1 | PROBE OK | PROBE OK | same |
| main, net10.0 SC | .NET 10.0.16 | PROBE OK | PROBE OK | same |
| main, net11.0 SC | .NET 11.0.1 | PROBE OK | PROBE OK | same |

In the net11 payload `EngineeredWood.Core` and the probe are net11.0 builds; dbsp-net and the other EW
assemblies are their net10.0 builds, consumed by the net11.0 assembly (MEASURED, TargetFrameworkAttribute).

### 4.1 ⚠ The one real hazard: the shared publish directory (MEASURED, `pub\order-*`)

fabricator publishes several projects with `dotnet publish -o` into **one** managed directory
(`scripts/publish-managed.ps1:103-162`, READ), so there is exactly one `Clast.DatabaseDecimal.dll` on disk,
whatever each project's `deps.json` says. Simulated with the stand-in host (`Fabricator.Comp.deps.json` lists
0.3.0, `Fabricator.Ivm.Probe.deps.json` lists 0.4.0):

| order | DLL on disk | result |
|---|---|---|
| A: Comp, then Ivm | 0.4.0 (101,376 B) | PROBE OK |
| B: Ivm, then Comp | **0.4.0** (Comp's publish did not overwrite it) | PROBE OK |
| C: Ivm, file's mtime set to 2020, then Comp | **0.3.0** (73,216 B) | EW part OK; dbsp-net compiles the program, then **`TypeLoadException: Could not load type 'Clast.DatabaseDecimal.Binary.DecimalBinary' from assembly 'Clast.DatabaseDecimal, Version=0.3.0.0'`** at the first decimal output conversion |
| D: as C, but Comp with a direct `PackageReference Clast.DatabaseDecimal 0.4.0` | 0.4.0; Comp's `deps.json` now says 0.4.0; no NuGet warning | PROBE OK |

- The file that survives is decided by **timestamps, not versions**: NuGet keeps the package's file times
  (0.3.0 DLL 2026-08-13, 0.4.0 DLL 2026-11-18, MEASURED in the cache) and publish skips a copy whose target is
  newer (INFERRED mechanism; the effect is MEASURED by control C). Today 0.4.0 wins by luck of dates.
- The failure is **late** (first use of a 0.4.0-only member), not at load (MEASURED), so it would not show at
  ATTACH or at `fabricator_version()`.
- Fix (MEASURED as D): make the composition root resolve 0.4.0 too, e.g. a direct
  `<PackageReference Include="Clast.DatabaseDecimal" Version="0.4.0" />` in `Fabricator.Delta` (which
  `Fabricator.SqlServer` references), so every `deps.json` and every publish agrees. EW stays unpatched and keeps
  compiling against 0.3.0 (its own restore).

## 5. TreatWarningsAsErrors, analyzers, `.editorconfig`, net11 (MEASURED)

- dbsp-net builds **clean under SDK 11.0.101** with its own `TreatWarningsAsErrors=true`,
  `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`: 0 warnings, 0 errors, `head` and `main`.
- Positive control: an injected `int unused; s.ToUpper()` gives `error CS0168`, `error CA1304`, `error CA1311`,
  so warnings-as-errors and the CA analyzers are active in that build.
- `AdditionalProperties="TreatWarningsAsErrors=false"` on the four `ProjectReference`s turns those same
  diagnostics into warnings and the build passes: a lever fabricator holds if a later SDK's analyzers
  (AnalysisLevel *latest*) flag dbsp-net code that dbsp-net's own CI does not see.
- That drift is real in principle: `origin/main` adds `dbsp-net/global.json` (SDK `10.0.100`,
  `rollForward latestFeature`, READ) and its CI installs `10.0.x` (READ `.github/workflows/ci.yml:42-46`), while
  fabricator builds with SDK 11 — `dotnet --version` is 10.0.405 inside the submodule but **11.0.101** from
  fabricator's `dotnet/` (MEASURED); `global.json` follows the working directory, not the project path.
- **`.editorconfig` is load-bearing**: fabricator's root `.editorconfig` sets `IDE0073` (fabricator's licence
  header) to warning. dbsp-net's tracked `.editorconfig` has `root = true`, so it never applies (MEASURED clean).
  Control: with `root = true` removed, `DbspNet.Core` alone fails with **326 × `error IDE0073`**. fabricator's
  `.editorconfig` already exempts `duckdb` and `DuckDB.ExtensionKit` explicitly; a `[dbsp-net/**.cs]` exemption
  would make this independent of upstream keeping `root = true` (INFERRED).
- Native net11 for dbsp-net itself: retargeting its `Directory.Build.props` and the two csprojs that repeat the
  TFM to `net10.0;net11.0` builds all four projects for both TFMs, 0 warnings under TWAE (`head` 11 s, `main`
  7 s). Not needed for the proposal (net11 consumes the net10 builds, §4), but it costs nothing if wanted.

## 6. `origin/main` vs the PIT branch (MEASURED/READ)

- Same TFM (net10.0), same `Directory.Build.props`, same package versions for everything fabricator would build.
  Differences: `origin/main` adds `DuckDB.NET.Data.Full 2.0.1-preview.1` (test project only), `global.json`
  (§5), `InternalsVisibleTo DbspNet.Tests` in the connector, and the benchmarks reference `DbspNet.Server`.
- Results identical: restore/build clean, all four runs PROBE OK, 0 missing references (§2-§4).
- The PIT work (6 commits on top of merge base `aad745c`, 2026-11-29: point-in-time operator, ASOF JOIN, Upsert
  over delta-only views, incremental checkpoints) is **not** on `origin/main` (`docs/design-pit.md` absent
  there); HEAD is 129 commits behind `origin/main`.

## 7. Build cost and payload (MEASURED, 20 cores, warm NuGet cache)

| build | time |
|---|---|
| restore of the 12-project graph | 1-3 s |
| probe, clean tree, both TFMs, build server cold | 43 s |
| probe, clean tree, both TFMs, build server warm | 17 s |
| net10.0 only, clean, warm: EW-only stand-in vs EW + dbsp-net | 11 s vs 14 s (twice) → dbsp-net adds ~3 s wall clock |
| the 4 dbsp-net projects alone, clean (cold / warm server) | head 11.2 / 8.8 s, main 11.7 / 8.8 s |

- Projects pulled into fabricator's build: **4** from dbsp-net (Core, Sql, Arrow, Persistence; ~101 k lines of
  C# at HEAD, ~104 k at `origin/main`) next to the 7 EW projects already there.
- Added to a payload: `DbspNet.Core` 804,352 B, `.Sql` 1,044,480, `.Persistence` 441,344, `.Arrow` 33,280,
  `K4os.Compression.LZ4.Streams` 84,992, `K4os.Hash.xxHash` 13,312 (≈ 2.4 MB); `Clast.DatabaseDecimal` grows
  73,216 → 101,376 B.

## 8. Submodule practicalities

- **No nested submodules** (`.gitmodules` absent at HEAD and `origin/main`, READ), so `submodules: true` in
  fabricator's CI clones it as is. Size: `.git` 16 MB (13 MB packed); tracked files 937 / 11.2 MB at HEAD,
  1,455 / 13.8 MB at `origin/main` (largest: `tests/DbspNet.Tests` 4.45 MB, `src/DbspNet.Sql` 1.92,
  `src/DbspNet.Core` 1.50, `src/DbspNet.Benchmarks` 0.85, `tests/checkpoint-corpus` 0.69) (MEASURED).
- **Must not be built by fabricator** (READ `dbspnet.slnx`, 10 projects): `tests/DbspNet.Tests` (xunit, CsCheck,
  and on `origin/main` `DuckDB.NET.Data.Full`, i.e. a second native DuckDB), `DbspNet.Benchmarks`, `DbspNet.Demo`,
  `DbspNet.Server` (ASP.NET), `DbspNet.Connectors.EngineeredWood`. fabricator has no solution file and no
  csproj glob in `scripts/` or `.github/` (MEASURED grep), so only what a fabricator csproj references is built.
- ⚠ **Never reference `DbspNet.Connectors.EngineeredWood`** (MEASURED, `head\dotnet\ConnProbe`): beside the
  in-tree EW, restore and build exit 0 with **no** NuGet or MSBuild warning, but NuGet resolves
  `EngineeredWood.Parquet` to the **NuGet 0.4.0 package** (SHA-256 `61193eef…` = the package, the in-tree build is
  `ceb26eec…`); the in-tree `EngineeredWood.DeltaLake.Table` references 88 types/members missing from it, and a
  plain Delta create+write fails with `MissingMethodException: … ParquetWriteOptions.get_BooleanEncoding()`. So it
  breaks fabricator's own Delta provider, not only the connector (03 §8.3 recorded the other direction).
- **CI path filter**: `extension.yml` lists the gitlinks `engineered-wood`, `duckdb`, `extension-ci-tools` under
  both `push` and `pull_request` (READ lines 48-50, 64-66); add **`dbsp-net`** (the gitlink path, not
  `dbsp-net/**`) or a pin bump runs no CI. `scripts/check-docs.sh:42-43` lists submodule roots for path checks;
  add it there if docs cite dbsp-net paths.
- **The pin must be fetchable**: `feature/pit-operator` exists only locally (`git branch -r --contains HEAD` is
  empty; the only remote is `clast-project/dbsp-net`). It has to be pushed first (a fork branch, or merged
  upstream) — the same rule fabricator's CLAUDE.md states for EW: a pin nobody can fetch breaks every clone.
- **Licence**: dbsp-net is MIT (Copyright 2026 Curt Hagenlocher, READ `LICENSE`), compatible with fabricator's
  Apache-2.0; it belongs in the third-party notices (INFERRED).
- **net10/net11 only means the IVM assembly is absent wherever fabricator ships net8.0** (MEASURED:
  `dotnet publish -f net8.0` of the probe fails `NETSDK1005`; a net8.0 project referencing `DbspNet.Core` fails
  `NU1201 … supports: net10.0`). Consequences (READ + INFERRED):
  - `publish-managed.ps1` must skip the IVM project when `-Framework net8.0` (like `-IncludeIceberg` /
    `-IncludeDeltaRs`); name-based discovery already tolerates an absent provider assembly
    (`ProviderRegistry.cs:205-218`, READ).
  - No net8.0-targeting fabricator project (e.g. `Fabricator.SqlServer`, `Fabricator.Delta`) may reference the
    IVM assembly; it must be loaded by name like `Fabricator.FluidPlugin`.
  - Absent from: CI tier 1 and the integration tier (the shared action defaults to `managed-mode: Framework`,
    which publishes net8.0; READ `.github/actions/build-extension/action.yml:19-24`, `publish-managed.ps1:32`),
    the linux **Standard** SKU (`distribution.yml`, `managed_mode: Framework`), the Linux split
    `fabricator-managed.zip` and therefore Fabric notebooks, which have .NET 8 only. Present in: the Windows
    self-contained net10 default, the Standalone SKUs, the `-net11sc` payload. Testing IVM in CI needs a net10
    publish in some tier.
  - 03 §8.2 measured that dbsp-net compiles for net8.0 with four one-line shims; that remains the way to reach
    the net8 payloads if they matter.

## 9. What this corrects in 03 / 05

- 03 §8.3 row **Clast.DatabaseDecimal** ("conflict … API compatibility 0.3→0.4 not checked"): checked. It is
  not a conflict for the code that exists: EW uses 21 members, all present in 0.4.0, and runs on 0.4.0
  (§3, §4). The remaining risk is packaging (§4.1) and EW code that might later use a removed init setter.
- 03 §8.3 row **ZstdSharp** ("not checked"): 0 missing members (§3.4).
- 03 §8.3 row **K4os…Streams** ("must ship it"): shipped automatically by the ProjectReference graph.
- 05 §8.4 ("one version wins per process → version-mismatch risk", INFERRED): MEASURED — one version wins per
  **directory**, decided by publish timestamps; pinning 0.4.0 in the composition root makes it deterministic.

---

## Verdict

**Yes, the submodule + `ProjectReference` route works, and with net10.0/net11.0 for the IVM part it builds
and runs cleanly today** — `head` (PIT) and `origin/main` alike: no NuGet warning, dbsp-net's
warnings-as-errors survive SDK 11, one process runs a dbsp-net SQL program and EW's decimal path side by side
on .NET 10 and .NET 11, in either order.

It removes the problems that came from dbsp-net's **NuGet-based EW connector** (just never reference it —
it now measurably breaks fabricator's own Delta provider) and it makes the **DatabaseDecimal** question a
one-line decision: **unify on 0.4.0**. That is safe because 0.4.0 is a superset of what EW uses (only two
init setters disappeared, EW uses neither) and necessary because dbsp-net needs 0.4.0-only members.

What remains:
1. **Pin `Clast.DatabaseDecimal 0.4.0` in fabricator's composition root** (e.g. `Fabricator.Delta`), so the
   single DLL in the managed directory cannot be the 0.3.0 one; otherwise IVM fails late with a
   `TypeLoadException` whenever publish timestamps favour 0.3.0. Upstream alignment (EW moving to 0.4.0) would
   make this unnecessary and costs EW nothing it uses (INFERRED); worth offering, not blocking.
2. **Push the PIT branch somewhere fetchable** before pinning it.
3. **CI**: add the `dbsp-net` gitlink to the path filters, and publish a net10 payload in some tier, since
   every Framework (net8.0) payload — CI tiers 1/2, linux Standard, Fabric notebooks — will not contain IVM.
4. Optional hardening: a `[dbsp-net/**.cs]` IDE0073 exemption in fabricator's `.editorconfig`, and
   `AdditionalProperties="TreatWarningsAsErrors=false"` on the references if SDK-11 analyzers ever diverge from
   dbsp-net's SDK-10 CI.
5. Product decision unchanged by this: net10/11-only means no IVM on .NET 8 hosts (Fabric notebooks); the net8
   shims from 03 §8.2 are the alternative.

## Artifacts (scratch, not kept)

- `head\`, `main\` — the two layouts; `head\dotnet\Fabricator.Ivm.Probe\Program.cs` is the probe,
  `head\dotnet\Fabricator.Comp\` the stand-in host, `head\dotnet\ConnProbe\` the connector check,
  `head\dotnet\Net8Consumer\` the NU1201 check.
- `tools\apidump`, `tools\refcheck`, `tools\initcheck`, `tools\ctlremoved`, `tools\py\assets.py`.
- `out\dd-0.3.0-net10.0.txt`, `out\dd-0.4.0-net10.0.txt` (API dumps), `logs\refcheck-head.log`.
- `pub\head-net10.0-sc`, `pub\head-net11.0-sc`, `pub\main-*`, `pub\order-A..D`.
- `timing\` — clean dbsp-net copies used for build timing and the native net11 build.
