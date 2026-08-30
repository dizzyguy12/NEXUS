namespace Nexus.Intelligence.Speech;

/// <summary>
/// Raised when work genuinely needs the FFmpeg toolchain and it is not installed.
///
/// This is deliberately distinct from an ordinary processing failure: the caller reports
/// a missing prerequisite the user can fix, rather than counting the item as broken.
/// </summary>
public sealed class MediaToolchainUnavailableException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public MediaToolchainUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with an inner cause.</summary>
    public MediaToolchainUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception with the default message.</summary>
    public MediaToolchainUnavailableException()
        : base("The FFmpeg toolchain is not installed.")
    {
    }
}
