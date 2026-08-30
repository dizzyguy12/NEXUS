namespace Nexus.Tests.Unit;

using Nexus.Core.Release;

/// <summary>
/// Pins the release tier for the lifetime of a test and restores the build's own tier
/// afterwards, so a tier-specific assertion means the same thing whichever release the
/// test run was built for.
/// </summary>
public sealed class ReleaseTierScope : IDisposable
{
    /// <summary>Pins the tier.</summary>
    public ReleaseTierScope(ReleaseTier tier) => ReleaseFeatures.OverrideTier(tier);

    /// <inheritdoc />
    public void Dispose() => ReleaseFeatures.OverrideTier(null);
}
