namespace GseTechPro.Oem;

/// <summary>Thrown when a package fails validation or a store operation cannot be completed safely.</summary>
public sealed class OemPackageException : Exception
{
    public OemPackageException(string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        Errors = errors ?? new[] { message };
    }

    /// <summary>The individual validation errors (a single entry for non-validation failures).</summary>
    public IReadOnlyList<string> Errors { get; }
}
