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
- CI is `.github/workflows/ci.yml` on GitHub. `.forgejo/workflows/ci.yml` is for a Forgejo with a runner of its own, set up outside this
  repository; Forgejo passes over `.github` where it finds that folder. Neither gets secrets or more than the right to read
  for its tests, because both run whatever a pull request holds, agents' and strangers' ones included. Only the job `release` of GitHub's gets more, on `master`
  ([deployment.md](deployment.md#releases)).
- The machine's git is 2.25: no `git init -b`, no newer porcelain flags.
- `dotnet run` uses the Development environment; what that changes for each node is in
  [deployment.md](deployment.md).
