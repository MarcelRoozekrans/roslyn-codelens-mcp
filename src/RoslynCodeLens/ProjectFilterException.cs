namespace RoslynCodeLens;

/// <summary>A <see cref="ProjectFilter"/> that does not fit the projects of the solution.</summary>
public sealed class ProjectFilterException : InvalidOperationException
{
    public ProjectFilterException()
    {
    }

    public ProjectFilterException(string message) : base(message)
    {
    }

    public ProjectFilterException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
