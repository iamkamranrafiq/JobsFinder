using Xunit.Sdk;

namespace JobsFinder.UnitTests.Architecture.Fixtures;

/// <summary>A type with a known dependency (Xunit), used only to prove the type rule reports violations.</summary>
internal static class ForbiddenDependencyFixture
{
    public static XunitException Create() => new("fixture");
}
