namespace Nexus.Tests.Integration;

using Nexus.Core.Release;
using Xunit;

/// <summary>
/// Groups tests that pin the release tier. <see cref="ReleaseFeatures"/> is process-wide,
/// so these must not run alongside each other or they would observe one another's tier.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ReleaseTierCollection
{
    /// <summary>Collection name shared by every tier-pinning test class.</summary>
    public const string Name = "ReleaseTier";
}

/// <summary>
/// Pins the release tier for the lifetime of a test and restores the build's own tier
/// afterwards, so a tier-specific assertion means the same thing in every release build.
/// </summary>
public sealed class ReleaseTierScope : IDisposable
{
    /// <summary>Pins the tier.</summary>
    public ReleaseTierScope(ReleaseTier tier) => ReleaseFeatures.OverrideTier(tier);

    /// <inheritdoc />
    public void Dispose() => ReleaseFeatures.OverrideTier(null);
}
