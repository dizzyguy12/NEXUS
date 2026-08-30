namespace Nexus.Intelligence.Indexing;

using Nexus.Intelligence.Models;

/// <summary>Reads text-bearing items that can be embedded semantically.</summary>
public interface ISemanticTextSource
{
    /// <summary>Returns a bounded batch of local text candidates.</summary>
    Task<IReadOnlyList<SemanticTextCandidate>> GetCandidatesAsync(
        int limit,
        CancellationToken cancellationToken = default);
}
