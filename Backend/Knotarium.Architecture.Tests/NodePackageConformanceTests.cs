// Copyright 2026 Andre Kaufmann
// SPDX-License-Identifier: Apache-2.0

using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Knotarium.Architecture.Tests;

/// <summary>
/// Checks that node packages under nodes/ reference only the Knotarium projects that
/// nodes/module.yaml explicitly allows. Each source file is parsed with Roslyn: using directives
/// (all forms including global::), qualified names in type positions, member-access chains
/// starting with Knotarium or global::Knotarium, partial names within namespace Knotarium.Nodes,
/// and aliases are all covered. Comments, string literals, and raw strings are not visited. Knotarium.Nodes is
/// never treated as a project dependency.
/// </summary>
public class NodePackageConformanceTests
{
    [Fact]
    public void Node_packages_use_only_allowed_knotarium_projects()
    {
        var backend = ModuleManifest.BackendRoot();
        var nodesRoot = Path.GetFullPath(Path.Combine(backend, "..", "nodes"));

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var doc = deserializer.Deserialize<NodeManifestFile>(
            File.ReadAllText(Path.Combine(nodesRoot, "module.yaml")));
        var m = doc?.Module ?? throw new InvalidOperationException("Empty nodes/module.yaml.");
        var allowed  = (m.AllowedProjectDependencies  ?? []).ToHashSet(StringComparer.Ordinal);
        var forbidden = (m.ForbiddenProjectDependencies ?? []).ToHashSet(StringComparer.Ordinal);

        // Known project names from Backend (sorting is done inside FindUsedProjects).
        var knownProjects = Directory.GetDirectories(backend)
            .Select(Path.GetFileName)
            .Where(n => n is not null && n.StartsWith("Knotarium.", StringComparison.Ordinal))
            .Select(n => n!)
            .ToList();

        var sourceFiles = Directory.GetFiles(nodesRoot, "*.cs", SearchOption.AllDirectories);
        Assert.True(sourceFiles.Length > 0,
            "No .cs source files found under nodes/ — the scanner may have an incorrect path.");

        var problems = new List<string>();
        foreach (var file in sourceFiles)
        {
            var used = NodeSourceScanner.FindUsedProjects(File.ReadAllText(file), knownProjects);
            problems.AddRange(FindViolations(used, allowed, forbidden,
                Path.GetRelativePath(nodesRoot, file)));
        }

        Assert.True(problems.Count == 0,
            "Node package source files violate nodes/module.yaml:\n  " + string.Join("\n  ", problems));
    }

    // Shared violation-checking logic used by the main conformance test and the decision test.
    private static IReadOnlyList<string> FindViolations(
        IReadOnlySet<string> used,
        IReadOnlySet<string> allowed,
        IReadOnlySet<string> forbidden,
        string label)
    {
        var problems = new List<string>();
        foreach (var p in used)
        {
            if (!allowed.Contains(p))
                problems.Add($"{label}: uses project '{p}' which is not in allowed_project_dependencies");
            if (forbidden.Contains(p))
                problems.Add($"{label}: uses project '{p}' which is in forbidden_project_dependencies");
        }
        return problems;
    }

    // ---- Scanner unit tests ----

    // Projects used as the known list in every detection test below.
    private static readonly string[] S = ["Knotarium.Core", "Knotarium.Features", "Knotarium.Features.Condition"];
    private static IReadOnlySet<string> Find(string src) => NodeSourceScanner.FindUsedProjects(src, S);

    [Fact]
    public void Scanner_finds_all_reference_forms()
    {
        // All four using-directive forms
        Assert.Contains("Knotarium.Core", Find("using Knotarium.Core.Contracts;"));
        Assert.Contains("Knotarium.Core", Find("using static Knotarium.Core.Domain.NodeResult;"));
        Assert.Contains("Knotarium.Core", Find("global using Knotarium.Core.Contracts;"));
        Assert.Contains("Knotarium.Core", Find("using X = Knotarium.Core.Domain.NodeResult;"));
        // Fully qualified name as a type in code
        Assert.Contains("Knotarium.Features", Find("var x = new Knotarium.Features.X();"));
        // A URL-like string must not confuse the scanner — the name after it is real code
        Assert.Contains("Knotarium.Features", Find("var u = \"https://a.b\"; var x = new Knotarium.Features.X();"));
        // A name inside an interpolated-string hole is code, not a literal
        Assert.Contains("Knotarium.Features", Find("_ = $\"{Knotarium.Features.X.Name}\";"));
        // Whitespace trivia (including newlines) inside a qualified name must not break matching
        Assert.Contains("Knotarium.Core", Find("using Knotarium\n    .Core.Contracts;"));
        // Partial name in type position (within own namespace)
        Assert.Contains("Knotarium.Core", Find("namespace Knotarium.Nodes; class X : Core.Domain.SomeBase {}"));
        // global:: prefix — using directive, type position, and expression
        Assert.Contains("Knotarium.Features", Find("using global::Knotarium.Features;"));
        Assert.Contains("Knotarium.Features", Find("var x = new global::Knotarium.Features.X();"));
        Assert.Contains("Knotarium.Features", Find("_ = global::Knotarium.Features.X.Do();"));
        // Partial name in an expression (within own namespace); may also fire for a local named
        // after a project segment, which is an accepted false positive — see NodeSourceScanner.
        Assert.Contains("Knotarium.Features",
            Find("namespace Knotarium.Nodes; class X { void M() { Features.X.Do(); } }"));
    }

    [Fact]
    public void Scanner_finds_single_names_in_using_directives()
    {
        Assert.Contains("Knotarium.Features", Find("namespace Knotarium.Nodes { using Features; class X { } }"));
        Assert.Contains("Knotarium.Features", Find("namespace Knotarium.Nodes { using F = Features; class X { } }"));
    }

    [Fact]
    public void Scanner_follows_aliases()
    {
        Assert.Contains("Knotarium.Features", Find("using K = Knotarium; class X { K.Features.Y z; }"));
        Assert.Contains("Knotarium.Features", Find("using K = Knotarium; class X { K::Features.Y z; }"));
        Assert.Contains("Knotarium.Features", Find("using K = global::Knotarium; class X { void M() { K.Features.Y.Do(); } }"));
        // An alias inside of a namespace can use one from outside
        Assert.Contains("Knotarium.Features",
            Find("using K = Knotarium; namespace N { using L = K; class X { L.Features.Y z; } }"));
        // However many there are in between
        var chain = string.Concat(Enumerable.Range(1, 9).Select(i => $"namespace N{i} {{ using A{i} = A{i - 1}; "));
        Assert.Contains("Knotarium.Features",
            Find("using A0 = Knotarium; " + chain + "class X { A9.Features.Y z; }" + new string('}', 9)));
        // The same name can mean something else in another namespace
        Assert.Contains("Knotarium.Features",
            Find("namespace A { using K = Knotarium; class X { K.Features.Y z; } } namespace B { using K = System; }"));

        Assert.Empty(Find("using K = Knotarium; class X { }"));
        Assert.Empty(Find("using S = System; class X { S.Features.Y z; }"));
        // An alias that names itself must not run in circles
        Assert.Empty(Find("using K = K.L; class X { K.Y z; }"));
    }

    [Fact]
    public void Scanner_does_not_shorten_global_names()
    {
        Assert.Empty(Find("class X { global::Features.Widget w; }"));
        Assert.Empty(Find("class X { void M() { global::Features.Widget.Do(); } }"));
        Assert.Empty(Find("using global::Features;"));
    }

    [Fact]
    public void Scanner_ignores_references_in_comments_and_strings()
    {
        Assert.Empty(Find("// using Knotarium.Features.X;"));                // line comment
        Assert.Empty(Find("/* Knotarium.Features.X */"));                     // block comment
        Assert.Empty(Find("var s = \"Knotarium.Features.X\";"));             // regular string
        Assert.Empty(Find("var s = \"\"\" Knotarium.Features.X \"\"\";"));   // raw string
    }

    [Fact]
    public void Scanner_ignores_instance_member_access_and_own_namespace()
    {
        // Leftmost identifier is not a project segment — no match.
        Assert.Empty(Find("var context = new object(); _ = context.Core.Z;"));
        // Receiver is ThisExpressionSyntax, not IdentifierNameSyntax — ExtractChain returns "".
        Assert.Empty(Find("class X { void M() { this.Features.Z(); } }"));
        // The namespace declaration of the package itself must not be counted.
        Assert.Empty(Find("namespace Knotarium.Nodes;\npublic class X {}"));
    }

    [Fact]
    public void Scanner_decision_respects_allowed_and_forbidden()
    {
        var ps  = new[] { "Knotarium.Core", "Knotarium.Features" };
        var allowed  = new HashSet<string>(StringComparer.Ordinal) { "Knotarium.Core" };
        var forbidden = new HashSet<string>(StringComparer.Ordinal) { "Knotarium.Features" };
        var src = "using Knotarium.Core.Contracts; using Knotarium.Features.X;";

        var problems = FindViolations(
            NodeSourceScanner.FindUsedProjects(src, ps), allowed, forbidden, "test");

        // Core is used but allowed — FindViolations must add no problem for it.
        Assert.DoesNotContain(problems, p => p.Contains("'Knotarium.Core'"));
        // Features is used and not in allowed → "not in allowed_project_dependencies" problem.
        Assert.Contains(problems, p => p.Contains("allowed") && p.Contains("'Knotarium.Features'"));
        // Features is also in the forbidden list → "in forbidden_project_dependencies" problem.
        Assert.Contains(problems, p => p.Contains("forbidden") && p.Contains("'Knotarium.Features'"));
    }

    // ---- YAML shape ----
    private sealed class NodeManifestFile { public NodeModuleNode? Module { get; set; } }
    private sealed class NodeModuleNode
    {
        public List<string>? AllowedProjectDependencies { get; set; }
        public List<string>? ForbiddenProjectDependencies { get; set; }
    }
}
