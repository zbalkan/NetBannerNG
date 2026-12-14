# Review qualification

Baseline: b024b70b467f20802d77322886bfeb9e91ca0251.

No finding is closed solely because a patch exists. Record the Windows Release build and test result and, for desktop-specific behaviour, the interactive qualification result.

| Track | Acceptance contract | State |
| --- | --- | --- |
| Q01 Classification | Every policy selection maps to a runtime entry and all localisations; unspecified colours neutral; explicit colours preserved; metadata cannot alter colour; legacy markings handled deliberately. | Corrected; Windows baseline 5 expected failures and corrective 147/147 passing |
| Q02 Presentation | Existing monitor surfaces consume one consistent policy snapshot; text updates without unnecessary appbar churn; topology changes remain isolated; dispatcher affinity preserved. | Snapshot/change detection and polling implemented; 149/149 passing; interactive Windows qualification pending |
| Q03 Reliability | Required surface health observable; bounded recovery and cancellation; elapsed deadlines monotonic; shutdown and diagnostics qualified. | Surface recovery, production forwarding, readiness validation, dispatcher handling, monotonic deadlines and cancellation implemented; interactive qualification pending |
| Q04 Architecture | Document trust and process supervision contracts; retain existing protections pending independent qualification; remove dead code only after reference checks. | Contracts documented; no speculative trust or process-supervision rewrite |
| Q05 Build and docs | CI includes resources and installer changes; documentation reflects implemented behaviour; configuration and packaging qualified. | CI paths and documentation corrected; duplicate defaults removed; non-publishing installer compilation added |

Windows qualification must cover startup, policy refresh, multiple monitors, fullscreen transitions, display changes, partial surface failure, service restart and shutdown, and install/upgrade/uninstall. Code signing and national marking authority remain deployment-policy decisions.


## Explicit dispositions

| Finding | Disposition |
| --- | --- |
| S3, S9, S10 | Retain current defensive identity/process model until a replacement is separately specified and qualified. |
| S5 | Preserve existing recovery windows and SCM policy pending an agreed availability objective. |
| S6 | Non-activating surfaces and scheduled recovery; desktop qualification remains required. |
| M1 | Retain checksum as a corruption-detection protocol field, not authentication. |
| M2 | Do not remove bootstrap or native helpers without a full reference and compatibility audit. |
| M4 | Duplicate bounds resolve to visible markings; bound the existing z-order traversal. EnumWindows ordering and desktop behaviour need separate qualification before changing the traversal contract. |
| M7 | Register the shutdown callback and request an SCM wait hint for normal stop. Actual OS shutdown budget remains an interactive test. |
| M8 | Bounded latest UI diagnostics; service relies on Windows Event Log. |
| Build | Compile installer in CI; signing and deployment policy remain operator choices. |
