namespace Nexus.Tests.Unit;

using Xunit;

/// <summary>
/// Groups every test that redirects <see cref="Nexus.Core.NexusPaths"/> to a temporary
/// root. That override is process-wide, so these tests must not run concurrently with
/// each other or they would observe one another's data directory.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NexusPathsCollection
{
    /// <summary>Collection name shared by every path-redirecting test class.</summary>
    public const string Name = "NexusPaths";
}
