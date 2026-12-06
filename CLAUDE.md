# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

AgentSwarm: a master node schedules coding tasks onto worker nodes; each worker runs a Claude Agent SDK session in a
git worktree through a Python sidecar and reports back over NATS JetStream. The design and the staged MVP plan live in
`docs/concept.md` — read it before changing behaviour, and keep its stage status in step with the code.

## Wiki

@wiki/INDEX.md

## Commands

```shell
dotnet build AgentSwarm.slnx
dotnet test --solution AgentSwarm.slnx                      # all .NET tests; needs Docker running
dotnet test --project tests/AgentSwarm.Master.Tests          # one project
dotnet test --project tests/AgentSwarm.Worker.Tests -- --filter-method "*Successful_run*"   # one test
cd sidecar && uv run pytest                                  # sidecar tests (-k <name> for one)
docker compose up -d                                         # local NATS with JetStream for manual runs
dotnet run --project src/AgentSwarm.Master                   # API on http://localhost:5080
dotnet run --project src/AgentSwarm.Worker                   # set Worker__Repositories__<name>=<clone path>
```

What these commands do not show (the test platform, analyzers as errors, central package versions) is in
[wiki/build-run.md](wiki/build-run.md).

## Issues and pull requests

Issues and pull requests live on the project's Forgejo (`Its-my-diy/AgentSwarm`) and share one number sequence.

## Conventions

- Commit messages follow Conventional Commits (`feat:`, `docs:`, `chore:`), describing what changed and why.
- Never merge the base branch into a working branch; rebase the branch onto it instead.
- Code, comments and docs in English. Files use LF line endings (`.gitattributes`, `.editorconfig`); test method
  names use underscores.
