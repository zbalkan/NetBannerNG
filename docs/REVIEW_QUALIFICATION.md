# Review qualification

Baseline: b024b70b467f20802d77322886bfeb9e91ca0251.

No finding is closed solely because a patch exists. Record the Windows Release build and test result and, for desktop-specific behaviour, the interactive qualification result.

| Track | Acceptance contract | State |
| --- | --- | --- |
| Q01 Classification | Every policy selection maps to a runtime entry and all localisations; unspecified colours neutral; explicit colours preserved; metadata cannot alter colour; legacy markings handled deliberately. | Corrections implemented; Windows result pending |
| Q02 Presentation | Existing monitor surfaces consume one consistent policy snapshot; text updates without unnecessary appbar churn; topology changes remain isolated; dispatcher affinity preserved. | Snapshot/change detection and polling implemented; interactive Windows qualification pending |
| Q03 Reliability | Required surface health observable; bounded recovery and cancellation; elapsed deadlines monotonic; shutdown and diagnostics qualified. | Surface recovery, production forwarding, readiness validation, dispatcher handling, monotonic deadlines and cancellation implemented; interactive qualification pending |
| Q04 Architecture | Document trust and process supervision contracts; retain existing protections pending independent qualification; remove dead code only after reference checks. | Pending |
| Q05 Build and docs | CI includes resources and installer changes; documentation reflects implemented behaviour; configuration and packaging qualified. | CI paths and documentation corrected; packaging pending |

Windows qualification must cover startup, policy refresh, multiple monitors, fullscreen transitions, display changes, partial surface failure, service restart and shutdown, and install/upgrade/uninstall. Code signing and national marking authority remain deployment-policy decisions.
