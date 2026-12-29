// Copyright 2026 Andre Kaufmann
// SPDX-License-Identifier: Apache-2.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Knotarium.Architecture.Tests;

/// <summary>
/// Scans C# source text for Knotarium project references using the Roslyn syntax tree.
/// Comments and all string forms (regular, verbatim, interpolated literal parts, raw) are not
/// visited. Expression holes inside interpolated strings are visited as code.
/// Covers: all using-directive forms including global::; qualified names in type positions;
/// member-access chains starting with Knotarium or global::Knotarium; partial names whose first
/// segment, prepended with "Knotarium.", matches a known project (e.g. Core.Domain.X or
/// Features.X.Do() within namespace Knotarium.Nodes). For member-access chains the leftmost
/// plain identifier is taken as the potential namespace start — this may produce false positives
/// when a local variable happens to share the name of a project segment, which is acceptable.
/// </summary>
internal static class NodeSourceScanner
{
    private const string OwnNs = "Knotarium.Nodes";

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

        var root = CSharpSyntaxTree.ParseText(source, ParseOptions).GetRoot();
        var results = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in root.DescendantNodes())
        {
            // Extract the dotted name for the three node kinds we care about.
            // QualifiedNameSyntax / AliasQualifiedNameSyntax: name-syntax context (type
            //   positions, using directives, base lists).  Only the root of each name tree is
            //   processed — children whose parent is already a NameSyntax are skipped.
            // MemberAccessExpressionSyntax: expression context.  Only the root of each chain.
            //   Partial matching is applied here too; `this.X` and `base.X` are naturally
            //   excluded because their receiver is not an IdentifierNameSyntax.
            var name = node switch
            {
                QualifiedNameSyntax    qn when qn.Parent is not NameSyntax => GetDottedName(qn),
                AliasQualifiedNameSyntax aq when aq.Parent is not NameSyntax => GetDottedName(aq),
                MemberAccessExpressionSyntax ma
                    when ma.Parent is not MemberAccessExpressionSyntax => ExtractChain(ma),
                _ => null,
            };

            if (name is null or "") continue;
            TryAdd(name, sorted, results, full: name.StartsWith("Knotarium.", StringComparison.Ordinal));
        }

        return results;
    }

    private static void TryAdd(string name, List<string> sorted, HashSet<string> results, bool full)
    {
        var lookup = full ? name : "Knotarium." + name;
        var project = sorted.FirstOrDefault(p =>
            lookup == p || lookup.StartsWith(p + ".", StringComparison.Ordinal));
        if (project is not null)
            results.Add(project);
    }

    // Returns the dot-separated identifier chain of a NameSyntax, ignoring generic type args
    // and stripping any leading alias qualifier (global::).
    private static string GetDottedName(NameSyntax name) => name switch
    {
        QualifiedNameSyntax    qn => GetDottedName(qn.Left) + "." + GetDottedName(qn.Right),
        AliasQualifiedNameSyntax aq => GetDottedName(aq.Name),   // global::X → X
        GenericNameSyntax      gn => gn.Identifier.ValueText,
        IdentifierNameSyntax   id => id.Identifier.ValueText,
        _                         => name.ToString(),
    };

    // Rebuilds a MemberAccessExpressionSyntax chain into a dotted string.
    // Returns "" when the leftmost expression is not a plain identifier or alias-qualified name.
    private static string ExtractChain(MemberAccessExpressionSyntax node)
    {
        var parts = new List<string>();
        SyntaxNode current = node;
        while (current is MemberAccessExpressionSyntax ma)
        {
            parts.Add(ma.Name.Identifier.ValueText);
            current = ma.Expression;
        }
        if (current is IdentifierNameSyntax id)
            parts.Add(id.Identifier.ValueText);
        else if (current is AliasQualifiedNameSyntax aq)
            parts.Add(GetDottedName(aq));                         // global::Knotarium → Knotarium
        else
            return "";
        parts.Reverse();
        return string.Join(".", parts);
    }
}
