using AgentSwarm.Master.Forges;

namespace AgentSwarm.Master.Tests;

/// <summary>A forge registry over the given repositories; none for a catalog without forges.</summary>
internal sealed class FakeForges(IReadOnlyList<ForgeRepository> repositories) : IForgeRegistry
{
    public IReadOnlyList<ForgeRepository> Repositories => repositories;

    public ForgeRepository? Find(string name) => repositories.FirstOrDefault(r => r.Name == name);
}
