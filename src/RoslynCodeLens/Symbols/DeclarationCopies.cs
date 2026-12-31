using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// Groups what the compilations have of the same declarations, so that a tool that reads every target framework reports
/// a type or member once. Two copies are the same declaration when
/// <list type="bullet">
/// <item>they share a place in a file, though <c>#if</c> may give them different signatures, or</item>
/// <item>they have the same signature in two target frameworks of one project, which can each write it themselves, under
/// <c>#if</c> or in a file of their own.</item>
/// </list>
/// Two declarations of one compilation are never the same one: they are overloads, or members of two extension blocks,
/// which the signature comparer cannot tell apart. The groups are made once every copy is known, places first, because a
/// copy can connect two others, whichever order the frameworks come in.
/// </summary>
/// <typeparam name="TPlace">What identifies a place. Copies in projects that must stay apart need different places.</typeparam>
internal sealed class DeclarationCopies<TPlace, T>(SymbolResolver resolver) where TPlace : notnull
{
    private readonly List<Copy> _copies = [];

    /// <param name="signature">The symbol to compare by signature, or null to match this copy by its places only.</param>
    public void Add(in ProjectInstance project, IEnumerable<TPlace> places, ISymbol? signature, T value)
        => _copies.Add(new Copy(project, places.ToArray(), signature, value));

    /// <summary>The copies per declaration, both in the order they were added.</summary>
    public IEnumerable<IReadOnlyList<T>> Groups()
    {
        // Only the copies of different compilations can be the same declaration.
        if (_copies.Exists(c => c.Project.Id != _copies[0].Project.Id))
        {
            ConnectByPlace();
            ConnectBySignature();
        }

        var groups = new Dictionary<Group, List<T>>();
        var ordered = new List<List<T>>();
        foreach (var copy in _copies)
        {
            if (!groups.TryGetValue(copy.Group, out var values))
            {
                groups[copy.Group] = values = [];
                ordered.Add(values);
            }

            values.Add(copy.Value);
        }

        return ordered;
    }

    private void ConnectByPlace()
    {
        var byPlace = new Dictionary<TPlace, List<Copy>>();
        foreach (var copy in _copies)
        {
            foreach (var place in copy.Places)
                Connect(copy, byPlace, place, static (_, _) => true);
        }
    }

    private void ConnectBySignature()
    {
        var bySignature = new Dictionary<ISymbol, List<Copy>>(new StaticAwareComparer(resolver.SymbolComparer));
        foreach (var copy in _copies)
        {
            if (copy.Signature is { } signature)
                Connect(copy, bySignature, signature, static (a, b) => a.Project.IsOtherFrameworkOf(b.Project));
        }
    }

    private static void Connect<TKey>(
        Copy copy, Dictionary<TKey, List<Copy>> index, TKey key, Func<Copy, Copy, bool> isCandidate) where TKey : notnull
    {
        ref var known = ref CollectionsMarshal.GetValueRefOrAddDefault(index, key, out _);
        foreach (var other in known ??= [])
        {
            if (isCandidate(copy, other))
                other.Group.TryAbsorb(copy.Group);
        }

        known.Add(copy);
    }

    private sealed class Copy
    {
        public Copy(ProjectInstance project, TPlace[] places, ISymbol? signature, T value)
        {
            (Project, Places, Signature, Value) = (project, places, signature, value);
            Group = new Group(this);
        }

        public ProjectInstance Project { get; }
        public TPlace[] Places { get; }
        public ISymbol? Signature { get; }
        public T Value { get; }
        public Group Group { get; set; }
    }

    private sealed class Group(Copy first)
    {
        private readonly List<Copy> _members = [first];
        private readonly HashSet<ProjectId> _projects = [first.Project.Id];

        /// <summary>Takes over the copies of <paramref name="other"/>, unless a compilation has one in both.</summary>
        public void TryAbsorb(Group other)
        {
            if (ReferenceEquals(this, other) || _projects.Overlaps(other._projects))
                return;

            _projects.UnionWith(other._projects);
            _members.AddRange(other._members);
            foreach (var copy in other._members)
                copy.Group = this;
        }
    }
}
