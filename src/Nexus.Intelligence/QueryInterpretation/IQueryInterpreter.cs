namespace Nexus.Intelligence.QueryInterpretation;

/// <summary>Local-only natural-language to structured NEXUS query interpreter.</summary>
public interface IQueryInterpreter
{
    /// <summary>Attempts to interpret a human query into safe NEXUS filter syntax.</summary>
    Task<QueryInterpretationResult> InterpretAsync(string input, CancellationToken cancellationToken = default);
}

/// <summary>Safe interpretation result. No commands or actions are represented.</summary>
public sealed record QueryInterpretationResult(
    bool Succeeded,
    string VisibleQuery,
    string Message,
    string? RawJson = null);
