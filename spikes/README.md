# IVM spikes

Spike code for [docs/ivm/08-dbspnet-spike.md](../docs/ivm/08-dbspnet-spike.md). Not product code: nothing here is
built by fabricator's build, published, or tested by its tiers.

| dir | what |
|---|---|
| `IvmSpike/` | a materialized view kept by dbsp-net (submodule `../dbsp-net`, upstream main) over two SQL Server tables, fed from CDC (schema `c`) or from system-versioned temporal tables (schema `t`), applied by MERGE with a cursor in the target, state snapshotted between runs |
| `EwConnectorProbe/` | compile check: dbsp-net's Delta connector built against the engineered-wood source fabricator pins |
| `scripts/` | the scenarios (`all.sh` runs every one on a fresh database) |

## Run

Needs the docker rig's SQL Server (`docker/docker-compose.yml`, SQL Server Agent on) and the .NET 10 SDK.
`dbsp-net` must be checked out (`git submodule update --init dbsp-net`); `EwConnectorProbe` also needs
`engineered-wood`.

```bash
export IVM_SPIKE_DSN='Server=localhost,1433;User Id=sa;Password=<rig sa password>;TrustServerCertificate=true;Encrypt=true'
export SA_PW='<rig sa password>'          # group_delete.sh writes through sqlcmd in the container
bash spikes/scripts/all.sh                # setup, initial load, cold rounds, group delete, concurrency, crash, warm
```

`IvmSpike.exe` commands: `setup [--orders N --customers M]`, `work --txns T --ops K --seed S`,
`hold --ms X`, `refresh --mode c|t [--crash-after-apply]`, `loop --mode c|t --rounds R`,
`verify --mode c|t [--as-of-cursor]`, `compare`, `stopjob`. Every command takes `--state <dir>`
(default: next to the exe). `setup` drops and recreates the database `IvmSpike` and the state.

The spike stops the CDC capture job and scans the log itself (`sp_cdc_scan`) before each read, so a
refresh sees every committed change; with the job running the two race for the database's one
log-scan session (error 22903).
