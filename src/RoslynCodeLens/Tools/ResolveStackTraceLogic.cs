using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.StackTrace;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

/// <summary>Resolved trace plus the count of frame-like lines that failed all grammars
/// (those are also present in Frames as Kind="unknown"/Origin="unresolved" items, in order).</summary>
public sealed record StackTraceResolution(IReadOnlyList<StackFrameInfo> Frames, int SkippedFrameLike);

public static class ResolveStackTraceLogic
{
    public static StackTraceResolution Execute(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string stackTrace)
        => Execute(resolver, metadata, stackTrace, new ResolutionCache());

    internal static StackTraceResolution Execute(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string stackTrace, ResolutionCache cache)
    {
        var parsed = StackTraceParser.Parse(stackTrace);
        if (parsed.Lines.Count == 0)
        {
            throw new McpToolException(ToolErrorCode.InvalidArgument,
                "No stack frames recognized in input.", new { });
        }

        var frames = new List<StackFrameInfo>(parsed.Lines.Count);
        var skippedFrameLike = 0;
        foreach (var line in parsed.Lines)
        {
            if (line.IsFrameLikeUnparsed)
            {
                // Keep trace structure complete: emit the unrecognized frame-like line
                // as an unknown item at its original position.
                skippedFrameLike++;
                frames.Add(new StackFrameInfo(frames.Count, line.Raw, "unknown", line.Raw,
                    null, null, null, "unresolved", null));
                continue;
            }
            frames.Add(line.IsExceptionHeader
                ? ResolveException(resolver, metadata, line, frames.Count)
                : ResolveFrame(resolver, metadata, line, frames.Count, cache));
        }
        return new StackTraceResolution(frames, skippedFrameLike);
    }

    /// <summary>
    /// What one Execute call has already worked out. A trace repeats frames, as a recursion does, and the explicit
    /// implementation lookup tries several splits of one name against the same types: each is worked out once.
    /// </summary>
    internal sealed class ResolutionCache
    {
        /// <summary>The method a frame names, keyed by the frame without its text and location, which do not decide it.</summary>
        public Dictionary<ParsedTraceLine, ISymbol?> Methods { get; } = [];

        /// <summary>The members that explicitly implement an interface member, by type name and stated arities.</summary>
        public Dictionary<(string TypeName, string? ArityTypeName), List<IMethodSymbol>> ExplicitImplementations { get; } = [];
    }

    private static StackFrameInfo ResolveException(
        SymbolResolver resolver, MetadataSymbolResolver metadata, ParsedTraceLine line, int index)
    {
        var typeName = line.TypeFullName; // parser emits headers already display-normalized
        var type = resolver.FindSymbols(typeName).FirstOrDefault() ?? metadata.Resolve(typeName)?.Symbol;
        var (origin, file, srcLine, project) = Locate(resolver, type);
        return new StackFrameInfo(index, line.Raw, "exception", typeName,
            null, file, srcLine, origin, project);
    }

    private static StackFrameInfo ResolveFrame(
        SymbolResolver resolver, MetadataSymbolResolver metadata, ParsedTraceLine line, int index, ResolutionCache cache)
    {
        var target = line.IsDemystified
            ? DemystifiedTarget(line)
            : StackFrameDemangler.Demangle(line.TypeFullName, line.MethodName);

        // The lookup name of a demystified frame has its <...> blocks stripped; the frame's own
        // spelling keeps them, and an explicit implementation needs them to pick its interface.
        var spelledTypeName = line.IsDemystified ? TypeNameNormalizer.Normalize(line.TypeFullName) : target.TypeName;
        // A runtime frame states a generic type's arity with a backtick ("Box`1"), a demystified one with its type
        // parameters ("Box<T>"); both become the backtick form.
        var arityTypeName = line.IsDemystified ? ExplicitImplementationLookup.BacktickArities(spelledTypeName) : target.RuntimeTypeName;
        // A frame writes a generic method's type parameters ("Run[T]", "Run<T>"), so a plain
        // method frame without them names a non-generic method. A runtime frame of generated code
        // names the method only through its generated type or member: type parameters it writes
        // ("<Work>g__Local|0_0[T]") belong to that generated member, so they say nothing about the
        // method. A demystified frame writes the method itself ("Work<T>(T x)+Local()").
        // A name pasted without parentheses states no type arguments unless it writes them, so its arity is unknown.
        int? statedOrNone = line.Parameters == null ? null : 0;
        int? methodArity = target.Kind == DemangledKind.Plain
            ? line.MethodArity ?? statedOrNone
            : line.IsDemystified ? line.MethodArity ?? 0 : null;
        // A runtime frame of generated code lists the parameters of MoveNext or of the lambda, not of the method it
        // stands for, so they cannot pick an overload. A demystified frame lists the method's own.
        // A bare method name pasted without parentheses lists none, so it names no overload either.
        var parameters = line.Parameters != null
            && (target.Kind is DemangledKind.Plain or DemangledKind.Constructor || line.IsDemystified)
            ? FrameParameters.Parse(line.Parameters, line.MethodTypeArguments)
            : null;
        var key = line with { Raw = "", File = null, Line = null };
        if (!cache.Methods.TryGetValue(key, out var method))
        {
            method = ResolveMethod(
                resolver, metadata, target, spelledTypeName, arityTypeName, methodArity, parameters, cache);
            cache.Methods[key] = method;
        }
        var kind = KindOf(target, method);
        var symbol = (method is IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 } implementation
                         ? ExplicitImplementationName(implementation)
                         : method?.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat))
                     ?? $"{target.TypeName}.{target.MethodName}";

        var (origin, file, srcLine, project) = Locate(resolver, method);
        // A trace-supplied location is exact — it wins over the declaration site.
        if (line.File != null)
        {
            file = line.File;
            srcLine = line.Line;
        }

        return new StackFrameInfo(index, line.Raw, kind, symbol,
            target.Kind is DemangledKind.Lambda or DemangledKind.LocalFunction ? target.EnclosingMethod : null,
            file, srcLine, origin, project);
    }

    /// <summary>
    /// An explicit implementation in full, the name peek_il takes: the short form, "Store.IStore.Save()", could be the
    /// full name of another type's member. An accessor keeps its runtime name, "Ns.Store.Ns.IStore.get_Count()", since
    /// the displayed "Ns.Store.Ns.IStore.Count.get" could be an ordinary method's.
    /// </summary>
    private static string ExplicitImplementationName(IMethodSymbol method)
    {
        if (method.AssociatedSymbol == null)
            return method.ToDisplayString();
        var parameters = method.Parameters.Select(p => p.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
        return $"{method.ContainingType.ToDisplayString()}.{method.Name}({string.Join(", ", parameters)})";
    }

    /// <summary>Demystifier lines carry display-form names plus optional
    /// '+LocalFunc(...)' / '+(...) =&gt; { }' suffixes mapped here. Generic types keep
    /// their '&lt;TKey, TValue&gt;' blocks in the parsed text; the lookup name strips them
    /// so the arity-stripped source index matches (RuntimeTypeName keeps the original).</summary>
    private static DemangledTarget DemystifiedTarget(ParsedTraceLine line)
    {
        var runtime = TypeNameNormalizer.StripInstantiations(line.TypeFullName);
        var typeName = TypeNameNormalizer.StripAngleGenerics(TypeNameNormalizer.Normalize(line.TypeFullName));
        if (line.DemystifiedLambda)
        {
            return new DemangledTarget(typeName, line.MethodName,
                DemangledKind.Lambda, line.MethodName, null, runtime);
        }
        if (line.DemystifiedLocalFunction is { } localFunction)
        {
            return new DemangledTarget(typeName, line.MethodName,
                DemangledKind.LocalFunction, line.MethodName, localFunction, runtime);
        }
        return new DemangledTarget(typeName, line.MethodName,
            line.DemystifiedAsync ? DemangledKind.StateMachine : DemangledKind.Plain,
            null, null, runtime);
    }

    private static ISymbol? ResolveMethod(
        SymbolResolver resolver, MetadataSymbolResolver metadata, DemangledTarget target,
        string spelledTypeName, string? arityTypeName, int? methodArity, FrameParameters? parameters,
        ResolutionCache cache)
    {
        var isConstructor = target.Kind == DemangledKind.Constructor;
        // The types the frame names, once, for every path below.
        var (types, arityCorrected) = ExplicitImplementationLookup.FindTypes(resolver, target.TypeName, arityTypeName);
        IReadOnlyList<ISymbol> candidates;
        if (isConstructor)
        {
            // Constructor: the constructors of every type the frame names, so a type declared in two assemblies is
            // seen as such. '.cctor' is the static (type) constructor, a distinct symbol set from InstanceConstructors.
            var isStatic = string.Equals(target.MethodName, ".cctor", StringComparison.Ordinal);
            candidates = types
                .SelectMany(type => isStatic ? type.StaticConstructors : type.InstanceConstructors)
                .Cast<ISymbol>()
                .ToList();
        }
        else
        {
            candidates = arityCorrected
                ? types.SelectMany(type => resolver.GetMembersOfAllInstances(type, target.MethodName)).ToList()
                : resolver.FindSymbols($"{target.TypeName}.{target.MethodName}")
                    .Where(symbol => symbol.ContainingType is { } type && ExplicitImplementationLookup.IsNamed(type, target.TypeName))
                    .ToList();
            if (candidates.Count == 0)
            {
                candidates = ExplicitImplementationLookup.Find(
                    resolver, $"{spelledTypeName}.{target.MethodName}", arityTypeName,
                    cache.ExplicitImplementations);
            }
        }

        // Overloads can differ in their type parameters alone: Pick<T>(int) and Pick<T, U>(int).
        if (methodArity is { } arity && !isConstructor)
            candidates = candidates.Where(c => c is not IMethodSymbol m || m.Arity == arity).ToList();

        return candidates.Count == 0
            ? ResolveViaMetadata(resolver, metadata, target, types, arityTypeName, isConstructor, methodArity, parameters)
            : PickOverload(candidates, parameters, resolver);
    }

    /// <summary>
    /// The one method of <paramref name="candidates"/> the frame names, else null. A frame that lists the method's own
    /// <paramref name="parameters"/> names an overload of that count and of the parameter types it writes; with no such
    /// overload, none of them ran. A frame that lists none, such as a runtime frame of a
    /// state machine, names no overload. Two assemblies can each declare "Ns.Store", and the frame does not say which
    /// ran; the copies a multi-targeted project compiles of one declaration are one method.
    /// </summary>
    private static ISymbol? PickOverload(
        IReadOnlyList<ISymbol> candidates, FrameParameters? parameters, SymbolResolver resolver)
    {
        if (parameters != null && candidates.Any(c => c is IMethodSymbol))
        {
            var sameCount = candidates
                .Where(c => c is IMethodSymbol m && m.Parameters.Length == parameters.Count)
                .ToList();
            if (sameCount.Count == 0)
                return null;
            // A type the frame writes but no overload takes rules that overload out; one it writes unreadably does not.
            candidates = sameCount.Where(c => parameters.Matches((IMethodSymbol)c)).ToList();
        }

        return LogicalMemberGroups.DistinctOverloads(candidates, resolver).Count == 1 ? candidates[0] : null;
    }

    /// <summary>Whether <paramref name="owner"/> is a base type or an interface of <paramref name="type"/>.</summary>
    private static bool Inherits(INamedTypeSymbol type, INamedTypeSymbol owner)
    {
        var definition = owner.OriginalDefinition;
        for (var current = type.BaseType; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, definition))
                return true;
        }
        return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, definition));
    }

    /// <summary>The members named <paramref name="name"/> of <paramref name="owners"/> that <paramref name="fits"/>.</summary>
    private static List<ISymbol> FittingMembers(IEnumerable<INamedTypeSymbol> owners, string name, Func<ISymbol, bool> fits)
    {
        var members = new List<ISymbol>();
        foreach (var owner in owners)
        {
            foreach (var member in owner.GetMembers(name))
            {
                if (fits(member) && !members.Contains(member, SymbolEqualityComparer.Default))
                    members.Add(member);
            }
        }
        return members;
    }

    /// <summary>
    /// The members named <paramref name="name"/> that each of <paramref name="types"/> inherits and does not see hidden.
    /// Two assemblies can each declare a type of the frame's name on other bases, so no one of them stands for the rest,
    /// and a member hides another only within the bases of one type.
    /// </summary>
    private static List<ISymbol> VisibleInheritedMembers(
        IEnumerable<INamedTypeSymbol> types, string name, Func<ISymbol, bool> fits)
    {
        var visible = new List<ISymbol>();
        foreach (var type in types)
        {
            foreach (var member in WithoutHidden(FittingMembers(InheritedTypes(type), name, fits)))
            {
                if (!visible.Contains(member, SymbolEqualityComparer.Default))
                    visible.Add(member);
            }
        }
        return visible;
    }

    /// <summary>The interfaces a type extends or the classes it derives from, nearest first: where a member access on it
    /// looks after the type itself.</summary>
    private static List<INamedTypeSymbol> InheritedTypes(INamedTypeSymbol type)
    {
        var owners = new List<INamedTypeSymbol>();
        if (type.TypeKind == TypeKind.Interface)
        {
            owners.AddRange(type.AllInterfaces);
        }
        else
        {
            for (var current = type.BaseType; current != null; current = current.BaseType)
                owners.Add(current);
        }
        return owners;
    }

    /// <summary>
    /// The members no other of them hides: a member with the same signature on a type that inherits this one's
    /// overrides or hides it. Two unrelated base interfaces with the same signature both stay, as the compiler sees them.
    /// </summary>
    private static List<ISymbol> WithoutHidden(List<ISymbol> members)
    {
        var visible = new List<ISymbol>(members.Count);
        foreach (var member in members)
        {
            if (!IsHiddenByAny(member, members))
                visible.Add(member);
        }
        return visible;
    }

    private static bool IsHiddenByAny(ISymbol member, List<ISymbol> members)
    {
        foreach (var other in members)
        {
            if (!ReferenceEquals(other, member) && member.ContainingType is { } owner && other.ContainingType is { } derived
                && Inherits(derived, owner) && (Overrides(other, member) || SameSignature(member, other)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Overrides(ISymbol member, ISymbol overridden)
    {
        for (var current = (member as IMethodSymbol)?.OverriddenMethod; current != null; current = current.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, overridden.OriginalDefinition))
                return true;
        }
        return false;
    }

    private static bool SameSignature(ISymbol first, ISymbol second)
    {
        if (first is not IMethodSymbol a || second is not IMethodSymbol b)
            return first.Kind == second.Kind;
        if (a.Arity != b.Arity || a.Parameters.Length != b.Parameters.Length)
            return false;
        for (var i = 0; i < a.Parameters.Length; i++)
        {
            if (a.Parameters[i].RefKind != b.Parameters[i].RefKind || !SameType(a.Parameters[i].Type, b.Parameters[i].Type))
                return false;
        }
        return true;
    }

    // A method's own type parameters are distinct symbols per declaration: a redeclared M<T>(List<T>) takes the T of its
    // own position, also inside a constructed type or an array.
    private static bool SameType(ITypeSymbol first, ITypeSymbol second)
    {
        switch (first, second)
        {
            case (ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } a,
                  ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } b):
                return a.Ordinal == b.Ordinal;
            case (IArrayTypeSymbol a, IArrayTypeSymbol b):
                return a.Rank == b.Rank && SameType(a.ElementType, b.ElementType);
            case (IPointerTypeSymbol a, IPointerTypeSymbol b):
                return SameType(a.PointedAtType, b.PointedAtType);
            case (INamedTypeSymbol { IsGenericType: true } a, INamedTypeSymbol { IsGenericType: true } b):
                if (!SymbolEqualityComparer.Default.Equals(a.OriginalDefinition, b.OriginalDefinition))
                    return false;
                for (var i = 0; i < a.TypeArguments.Length; i++)
                {
                    if (!SameType(a.TypeArguments[i], b.TypeArguments[i]))
                        return false;
                }
                return true;
            default:
                return SymbolEqualityComparer.Default.Equals(first, second);
        }
    }

    /// <summary>
    /// Metadata fallback. GetTypeByMetadataName speaks the runtime name form ('+' nesting,
    /// backtick arity), so RuntimeTypeName goes first, the display-normalized name second;
    /// member form before type-only. Constructor frames skip the member form entirely —
    /// a 'T..ctor' member name can never match a metadata member lookup. The display name has
    /// lost the backtick arity, so it is not tried when the runtime name states one: "Box`1" or
    /// an arity no type has would otherwise settle for the non-generic Box.
    /// <para>
    /// The member from the metadata resolver; for a constructor frame, the type. A method of another arity than the frame's
    /// <paramref name="methodArity"/> is no match, so the resolver skips it and goes on to the next member of that
    /// name: the generic method the arity filter rejected is not handed back, and an inherited overload of the right
    /// arity is not hidden by an earlier one of another arity. Among those, one that takes the frame's
    /// <paramref name="parameters"/> is looked for, and its overloads are picked from as source candidates are. A runtime frame also states the arity of
    /// the containing type, <paramref name="arityTypeName"/>: "Box" is not <c>Box&lt;T&gt;</c>, which the resolver's
    /// source lookup reaches by its arity-free name, so a member or type of other arities is no match either.
    /// </para>
    /// </summary>
    private static ISymbol? ResolveViaMetadata(
        SymbolResolver resolver, MetadataSymbolResolver metadata, DemangledTarget target,
        IReadOnlyList<INamedTypeSymbol> frameTypes, string? arityTypeName, bool isConstructor,
        int? methodArity, FrameParameters? parameters)
    {
        var skipDisplayName = string.Equals(target.RuntimeTypeName, target.TypeName, StringComparison.Ordinal)
            || target.RuntimeTypeName.Contains('`', StringComparison.Ordinal);
        var stated = arityTypeName == null ? null : ExplicitImplementationLookup.StatedArities(arityTypeName, target.TypeName);
        // Only a type of the frame's name answers for the arity the frame states. A member inherited from a base
        // ("Derived : Base<int>") is declared on another type, reached through the frame's own type.
        bool HasStatedArities(INamedTypeSymbol? type) => stated == null || type == null
            || !ExplicitImplementationLookup.IsNamed(type, target.TypeName) || ExplicitImplementationLookup.HasArities(type, stated);
        // The resolver looks in source first, by a name that can be partial: "Store" finds "Ns.Store". A frame names its
        // type in full, so a type answers only under that name, and a member only when declared on one of the
        // frameTypes or on a base or interface of any of their instances: a base can differ per target framework.
        bool OnFrameType(ISymbol symbol)
        {
            var owner = symbol as INamedTypeSymbol ?? symbol.ContainingType;
            if (owner == null || ExplicitImplementationLookup.IsNamed(owner, target.TypeName))
                return true;
            return symbol is not INamedTypeSymbol && frameTypes.Any(type =>
                resolver.GetAllInstances(type).Any(instance => Inherits(instance, owner)));
        }
        if (!isConstructor)
        {
            bool FitsArity(ISymbol symbol) => OnFrameType(symbol)
                && HasStatedArities(symbol as INamedTypeSymbol ?? symbol.ContainingType)
                && (symbol is not IMethodSymbol method || methodArity is not { } arity || method.Arity == arity);
            // The resolver hands back the first member that fits, from a type of the frame's name or else from one base.
            // It proves the name; which type it reads first does not decide the overloads. A frame names the type that
            // declares its method, so the overloads every type of the frame's name declares are the candidates. Only
            // when none declares one are the bases of all of them read: two base interfaces can each declare one, and a
            // member a more derived base overrides or hides is not one of them.
            var member = parameters == null
                ? ResolveMember(FitsArity)
                : ResolveMember(symbol => FitsArity(symbol) && (symbol is not IMethodSymbol m || parameters.Matches(m)));
            if (member != null)
            {
                var namesakes = frameTypes.SelectMany(resolver.GetAllInstances)
                    .Append(ResolveType()?.Symbol as INamedTypeSymbol).OfType<INamedTypeSymbol>().ToList();
                var visible = FittingMembers(namesakes, member.Symbol.Name, FitsArity);
                if (visible.Count == 0)
                    visible = VisibleInheritedMembers(namesakes, member.Symbol.Name, FitsArity);
                return PickOverload(visible.Count > 0 ? visible : [member.Symbol], parameters, resolver);
            }
        }

        // A constructor frame is answered by its type: a metadata constructor has no member form to look up. A method
        // frame whose method no member fits is unresolved, not its type (#781): the type is no method that ran.
        return isConstructor ? ResolveType()?.Symbol : null;

        bool FitsType(ISymbol symbol) => symbol is not INamedTypeSymbol type || (OnFrameType(type) && HasStatedArities(type));

        ResolvedSymbol? ResolveType()
            => metadata.Resolve(target.RuntimeTypeName, FitsType)
               ?? (skipDisplayName ? null : metadata.Resolve(target.TypeName, FitsType));

        ResolvedSymbol? ResolveMember(Func<ISymbol, bool> accept)
            => metadata.Resolve($"{target.RuntimeTypeName}.{target.MethodName}", accept)
               ?? (skipDisplayName ? null : metadata.Resolve($"{target.TypeName}.{target.MethodName}", accept));
    }

    private static string KindOf(DemangledTarget target, ISymbol? method) => target.Kind switch
    {
        DemangledKind.Lambda => "lambda",
        DemangledKind.LocalFunction => "localFunction",
        DemangledKind.Constructor => "constructor",
        DemangledKind.StateMachine when method is IMethodSymbol ms =>
            ms.IsAsync || ms.ReturnType.Name is "Task" or "ValueTask" ? "asyncMethod"
            : ms.ReturnType.Name.StartsWith("IEnumera", StringComparison.Ordinal)
              || ms.ReturnType.Name.StartsWith("IAsyncEnumera", StringComparison.Ordinal) ? "iterator"
            : "method",
        DemangledKind.StateMachine => "unknown",
        _ => method == null ? "unknown" : "method",
    };

    private static (string Origin, string? File, int? Line, string? Project) Locate(
        SymbolResolver resolver, ISymbol? symbol)
    {
        if (symbol == null)
            return ("unresolved", null, null, null);
        if (!symbol.Locations.Any(l => l.IsInSource))
            return ("metadata", null, null, null);
        var (file, line) = resolver.GetFileAndLine(symbol);
        return ("source", file, line, resolver.GetProjectName(symbol));
    }
}
