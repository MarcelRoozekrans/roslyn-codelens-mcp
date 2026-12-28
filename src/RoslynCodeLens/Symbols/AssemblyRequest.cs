using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// A request for a referenced assembly: its name, <c>Newtonsoft.Json</c>, optionally followed by parts of its identity,
/// <c>Newtonsoft.Json, Version=13.0.0.0</c>. A part that is not written fits any assembly of that name.
/// </summary>
internal sealed class AssemblyRequest
{
    /// <summary>The accepted form, for messages and parameter descriptions.</summary>
    public const string Form = "a name, or 'Name, Version=1.2.3.0'";

    private const AssemblyIdentityParts SupportedParts = AssemblyIdentityParts.Name | AssemblyIdentityParts.Version
        | AssemblyIdentityParts.Culture | AssemblyIdentityParts.PublicKeyToken;

    private readonly string _text;
    private readonly AssemblyIdentity _identity;
    private readonly AssemblyIdentityParts _parts;

    private AssemblyRequest(string text, AssemblyIdentity identity, AssemblyIdentityParts parts)
    {
        _text = text;
        _identity = identity;
        _parts = parts;
    }

    public string Name => _identity.Name;

    /// <exception cref="ArgumentException">The text is not in the accepted form. A part that is not known is refused
    /// rather than ignored, since the answer would be about another assembly than the one asked for.</exception>
    public static AssemblyRequest Parse(string text, string parameterName)
    {
        if (AssemblyIdentity.TryParseDisplayName(text.Trim(), out var identity, out var parts) && (parts | SupportedParts) == SupportedParts)
            return new AssemblyRequest(text, identity, parts);

        throw new ArgumentException($"'{text}' does not name an assembly. Pass {Form}.", parameterName);
    }

    public bool Matches(IAssemblySymbol? assembly)
        => assembly?.Identity is { } identity
            && string.Equals(identity.Name, Name, StringComparison.OrdinalIgnoreCase)
            && VersionMatches(identity.Version)
            && (!Has(AssemblyIdentityParts.Culture)
                || string.Equals(identity.CultureName, _identity.CultureName, StringComparison.OrdinalIgnoreCase))
            && (!Has(AssemblyIdentityParts.PublicKeyToken)
                || identity.PublicKeyToken.SequenceEqual(_identity.PublicKeyToken));

    public override string ToString() => _text;

    private bool VersionMatches(Version version)
        => (!Has(AssemblyIdentityParts.VersionMajor) || version.Major == _identity.Version.Major)
            && (!Has(AssemblyIdentityParts.VersionMinor) || version.Minor == _identity.Version.Minor)
            && (!Has(AssemblyIdentityParts.VersionBuild) || version.Build == _identity.Version.Build)
            && (!Has(AssemblyIdentityParts.VersionRevision) || version.Revision == _identity.Version.Revision);

    private bool Has(AssemblyIdentityParts part) => (_parts & part) == part;
}
