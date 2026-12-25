# Windows Network Manager
Preserve intended behavior, safety boundaries, and recovery invariants. Document evidence and regression cases in the project.
Windows 11 x64 only. The sole public launcher is NetworkManager.exe with --menu as fallback.

Never change the user's network, run rollback or apply live system changes without explicit user confirmation. No part of development authorizes elevation on the user's machine, browser launches for testing, or live Claude/Anthropic access. Use offline strings, fixtures and mocks only. Report actual service, account, browser and virtual network behavior as unverified. Never install Claude or log in. Never infer a replacement node, change default browser profiles or language, or replace an original baseline. Only managed, reversible WebRTC policy changes are in scope in a future authorized deployment.

Keep plans, test output, local data, snapshots, credentials, release artifacts and caches under ignored .local/. Do not run live personal installations inside the repository's .local/ directory; keep personal runtime deployments in a separate fixed, versionless folder outside the Git repository. Do not publish machine data. Use only local IPC for the desktop. Do not install system dependencies or change system environment. Review the diff and run the local checks before release. No remote publication without user approval.
