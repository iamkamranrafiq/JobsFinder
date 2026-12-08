using JobsFinder.Application.Sourcing;

namespace JobsFinder.UnitTests.Architecture.Fixtures;

/// <summary>A class that implements an Application port, used only to prove the adapter rule reports it.</summary>
internal sealed class PortAdapterFixture : IFetchRunner
{
    public Guid? CurrentFetchId => null;

    public bool TryStart(Guid fetchId) => false;
}
