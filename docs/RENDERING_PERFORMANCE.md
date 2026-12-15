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

Instrumentation only. Runtime latency, geometry and DPI behaviour remain to be measured on an interactive Windows system. Subsequent optimisation requires observed redundant work; the current registration, rendering and callback ordering is unchanged.
