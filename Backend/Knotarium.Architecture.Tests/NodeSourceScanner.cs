// Copyright 2026 Andre Kaufmann
// SPDX-License-Identifier: Apache-2.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Knotarium.Architecture.Tests;

/// <summary>
/// Finds the Knotarium projects that C# source text uses, by the names in its syntax tree.
/// Comments and strings are not looked at, but the code inside of interpolated strings is.
/// Covers names written out in full, names after global::, names that are shortened because the
/// packages are in a namespace below Knotarium (Features.X), and aliases (using K = Knotarium).
/// Nothing is compiled, so a local variable that has the name of a project (Core.X) is taken for
/// it. A global alias counts only in the file that declares it.
/// </summary>
internal static class NodeSourceScanner
{
    private const string OwnNs = "Knotarium.Nodes";
    private const string Global = "global::";

    // Aliases can name other aliases. The limit ends those that name themselves.
    private const int MaxAliasDepth = 5;

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    /// <summary>
    /// Returns the subset of <paramref name="knownProjects"/> referenced in
    /// <paramref name="source"/>. Knotarium.Nodes is never returned.
    /// </summary>
    public static IReadOnlySet<string> FindUsedProjects(
        string source, IReadOnlyList<string> knownProjects)
    {
        // Exclude own namespace; longest-first so the most-specific project wins.
        var sorted = knownProjects
            .Where(p => p != OwnNs && !p.StartsWith(OwnNs + ".", StringComparison.Ordinal))
            .OrderByDescending(p => p.Length)
            .ToList();

        var nodes = CSharpSyntaxTree.ParseText(source, ParseOptions).GetRoot().DescendantNodes().ToList();

        // An alias counts in the whole file, wherever it is declared: too much rather than too little.
        var aliases = nodes.OfType<UsingDirectiveSyntax>()
            .Where(u => u is { Alias: not null, NamespaceOrType: NameSyntax })
            .ToLookup(u => u.Alias!.Name.Identifier.ValueText,
                u => GetDottedName((NameSyntax)u.NamespaceOrType), StringComparer.Ordinal);

        return nodes
            .Select(NameAt)
            .OfType<string>()
            .SelectMany(name => Meanings(name, aliases, MaxAliasDepth))
            .Select(name => sorted.FirstOrDefault(p =>
                name == p || name.StartsWith(p + ".", StringComparison.Ordinal)))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    // The dotted name that begins at this node, or null. Only the outermost node of a name counts.
    private static string? NameAt(SyntaxNode node) => node switch
    {
        QualifiedNameSyntax or AliasQualifiedNameSyntax when node.Parent is not NameSyntax
            => GetDottedName((NameSyntax)node),
        // A name without a dot can only be a namespace in a using directive.
        IdentifierNameSyntax { Parent: UsingDirectiveSyntax } id => GetDottedName(id),
        MemberAccessExpressionSyntax ma when ma.Parent is not MemberAccessExpressionSyntax
            => GetDottedChain(ma),
        _ => null,
    };

    // Everything that a name can stand for, written out in full.
    private static IEnumerable<string> Meanings(string name, ILookup<string, string> aliases, int depth)
    {
        if (name.StartsWith(Global, StringComparison.Ordinal))
            return [name[Global.Length..]];

        var first = name.Split('.')[0];
        var behindAlias = depth == 0
            ? []
            : aliases[first].SelectMany(target => Meanings(target + name[first.Length..], aliases, depth - 1));
        return [name, "Knotarium." + name, .. behindAlias];
    }

    // The identifiers of a name with dots between them, without generic type arguments.
    private static string GetDottedName(NameSyntax name) => name switch
    {
        QualifiedNameSyntax qn => GetDottedName(qn.Left) + "." + GetDottedName(qn.Right),
        AliasQualifiedNameSyntax { Alias.Identifier.RawKind: (int)SyntaxKind.GlobalKeyword } aq
            => Global + GetDottedName(aq.Name),
        AliasQualifiedNameSyntax aq => GetDottedName(aq.Alias) + "." + GetDottedName(aq.Name),
        SimpleNameSyntax sn => sn.Identifier.ValueText,
        _ => name.ToString(),
    };

    // The same for a chain such as Knotarium.Features.X.Do. Null if it does not begin with a name,
    // as in this.Features.X.
    private static string? GetDottedChain(ExpressionSyntax node) => node switch
    {
        MemberAccessExpressionSyntax ma when GetDottedChain(ma.Expression) is { } left
            => left + "." + ma.Name.Identifier.ValueText,
        NameSyntax name => GetDottedName(name),
        _ => null,
    };
}
