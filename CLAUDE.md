# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

AgentSwarm: a master node schedules coding tasks onto worker nodes; each worker runs a session of a coding agent
(Claude Code or Qwen Code) in a herdr terminal, in a git worktree, and reports back over NATS JetStream. What the code
does and why is in the wiki below; work still to do is in the Forgejo issues.

## Wiki

@wiki/INDEX.md

## Commands

```shell
dotnet build AgentSwarm.slnx
dotnet test --solution AgentSwarm.slnx                      # all .NET tests but those against real forges; needs Docker running
dotnet run --project tests/AgentSwarm.Forges.IntegrationTests -- -trait Forge=Forgejo   # those of one forge, on demand
dotnet test --project tests/AgentSwarm.Master.Tests          # one project
dotnet test --project tests/AgentSwarm.Worker.Tests -- --filter-method "*Successful_run*"   # one test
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
- Until version 1.0 is out, never mark a commit as breaking, neither with `!` after its type nor with a `BREAKING CHANGE:` footer:
  GitVersion would raise the major version. Say in the message what breaks instead.
- Never merge the base branch into a working branch; rebase the branch onto it instead.
- Code, comments and docs in English. Files use LF line endings (`.gitattributes`, `.editorconfig`); test method
  names use underscores.
