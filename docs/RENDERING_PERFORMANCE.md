# Rendering performance qualification

## Contract

Preserve sequential appearance and the shell working-area dependency, primary-monitor ordering, existing monitor isolation, fullscreen suppression and restoration, and genuine DPI-triggered rendering. Do not parallelise WPF operations, defer visibility across a group, or suppress actual DPI changes. Establish evidence before eliminating any work.

## Baseline instrumentation

The Release build exposes an opt-in ETW provider, `NetBannerNG-Rendering`, GUID `{BDBD6677-5E50-4E32-9B40-953AA4F4F27B}`. Timing scopes use a monotonic clock, emit operation name, surface key (where available), and elapsed microseconds on completion. Markers have zero elapsed time. ETW supplies the process, thread and completion timestamps. Nested scopes overlap; do not sum inclusive parent and child timings. Constructor-time presentation renders may have an empty surface key. No banner text, classification or host information is captured. Disabled tracing does not allocate timing scopes. No trace file is written by the application.

Start an elevated PowerShell trace before starting/restarting the installed instrumented build:

```powershell
logman start NetBannerNGRendering -p "{BDBD6677-5E50-4E32-9B40-953AA4F4F27B}" 0xFFFFFFFFFFFFFFFF 0x5 -o "$env:TEMP\NetBannerNG-rendering.etl" -ets
```

Perform one scenario per trace, then stop:

```powershell
logman stop NetBannerNGRendering -ets
```

Rename the ETL between scenarios. Open it in Microsoft PerfView, select Events, filter to NetBannerNG-Rendering/Operation, and export the events as CSV. The ETL itself is also useful for Windows analysis. If using tracerpt, check that the provider payload is decoded before relying on its output:

```powershell
tracerpt "$env:TEMP\NetBannerNG-rendering.etl" -of CSV -o "$env:TEMP\NetBannerNG-rendering.csv" -y
```

`WPF.Show` completion and `WPF.ContentRendered` are application-level proxies, not proof of compositor presentation. The latter is not expected to identify every hide/show restoration. If visible staggering persists, record a screen capture and correlate it with the event timeline.

## Repeatable capture and offline analysis

Use the qualification installer from the successful Windows CI run for the exact commit. The installer is a temporary workflow artifact, not a release. The collector does not install, stop, or restart anything; perform the scenario separately. Run it from an elevated PowerShell session in a checkout of this branch:

```powershell
.\tools\rendering\Collect-RenderingTrace.ps1 -Scenario 'RPERF-01' -BuildCommit (git rev-parse HEAD) -Configuration 'One monitor; 100% DPI; all borders enabled'
```

Record the actual configuration and installed build commit, not merely the checkout commit if they differ. Each invocation uses a distinct session and directory, stops its own session in a finally block, and saves the ETL and metadata. No registry or machine identifiers are collected. To analyse the ETL, use the separate .NET 10 SDK tool (no new application dependency):

```powershell
dotnet run --project tools/rendering/RenderingTrace.csproj --configuration Release -- 'C:\path\rendering.etl' 'C:\path\new-analysis-directory'
```

The decoder uses TraceEvent to read embedded EventSource manifests, rejects zero decoded events and nonzero ETW event-loss counts, and writes a timestamp-ordered timeline.csv and summary.json. Summary percentiles use nearest rank, grouped by process, operation and surface. The initiation scope includes first Show completion, last layout completion and inter-Show completion gaps when present. Durations are inclusive and not additive; a single trace is not a cross-run p95. The automated smoke check starts a separate ETW session around the existing telemetry test, decodes its two expected events, and verifies event counts and marker value. It is not a desktop-rendering benchmark.

## Scenarios and acceptance

| Scenario | Evidence |
| --- | --- |
| One monitor, cold startup (five repetitions) | Overlay.Initiate, Group.Show, WPF.Show, Surface.RenderLayout, shell calls |
| Two or more monitors, same DPI (five repetitions) | Per-group and per-surface timestamps and scaling |
| Mixed DPI and DPI changes | WPF.DpiChanged and WPF.DpiRedock; verify correct borders and work area |
| Fullscreen enter and exit (20 cycles) | Group.Suppress/Restore, shell calls, no cumulative slowdown |
| Unchanged policy, idle for 10 minutes | Settings.Refresh, Overlay.SettingsTick; no unnecessary redock or recreation |
| Extended runtime or repeated topology changes | Compare initial and final timings and invocation counts; track process handle count and private memory separately |
| Taskbar relocation / legitimate external work-area changes | Shell.PosChanged outcomes, resulting geometry and reservations |

Record Windows version, monitor count, arrangement, scaling, banner settings and build commit with each capture. Compare elapsed time to first Show completion, gaps between Show and layout completion events, time to last layout, event counts per surface, and p50/p95 total time across repetitions. Compare traced and untraced observation to assess instrumentation overhead. No absolute latency target is imposed before baseline measurement. No correctness regression is acceptable.

## Status

Instrumentation and qualification tooling only. Runtime latency, geometry and DPI behaviour remain to be measured on an interactive Windows system. Subsequent optimisation requires observed redundant work; the current registration, rendering and callback ordering is unchanged.
