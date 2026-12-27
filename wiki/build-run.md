---
title: Build, Run and Test
---

The commands themselves are in `CLAUDE.md`. What they do not show:

- Tests run on Microsoft.Testing.Platform (set in `global.json`), so use `--solution` / `--project` and pass test
  filters after `--`. There is no VSTest adapter; do not add `Microsoft.NET.Test.Sdk`.
- `TreatWarningsAsErrors` plus `AnalysisLevel latest-recommended`: analyzer findings (CA1859, CA1822, CA1711, …)
  break the build. Fix them rather than suppressing, unless the suppression belongs repo-wide in
  `Directory.Build.props`.
- Package versions are central in `Directory.Packages.props`; `PackageReference` items carry no version.
- CI's runner is not part of this repository: it is set up in `forgejo-local`, which also keeps the NuGet packages between
  jobs. The workflow gets no secrets, because it runs whatever a pull request holds, agents' ones included.
- The machine's git is 2.25: no `git init -b`, no newer porcelain flags.
- `dotnet run` uses the Development environment; what that changes for each node is in
  [deployment.md](deployment.md).
