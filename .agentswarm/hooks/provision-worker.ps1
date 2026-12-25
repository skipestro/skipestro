# Prepares a worker for this repository before its first task, under the worker's own account and without
# administrator rights. The .NET SDK comes from .agentswarm/setup-worker.ps1, which an administrator runs once
# per worker, and Docker with the worker itself (deploy/install-herdr-worker.ps1 -Docker); this hook only checks them
# and fills the package cache, so that the agent's first build does not spend its time downloading.
$ErrorActionPreference = 'Stop'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "dotnet is not on this worker's PATH: run .agentswarm/setup-worker.ps1 as an administrator (see the README)."
}

dotnet restore AgentSwarm.slnx
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# The tests that start containers need Docker; the rest run without it, so its absence is only reported.
docker info --format '{{.ServerVersion}}' *> $null
if ($LASTEXITCODE -ne 0) {
    Write-Warning 'Docker is not reachable from this account: the messaging, full-cycle and Forgejo tests will fail.'
}
