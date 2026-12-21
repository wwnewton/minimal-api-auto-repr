using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinimalApiAutoRepr.Generators;

[Generator]
public class EndpointMapperGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var provider = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                transform: static (ctx, _) => ctx.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)ctx.Node) as INamedTypeSymbol)
            .Where(static s => s != null)!
            .Select(static (s, _) => s!);

        var uniqueTypes = provider
            .Collect()
            .Select(static (items, _) => items.Distinct(INamedTypeSymbolComparer.Instance).ToImmutableArray());

        var compilationAndTypes = context.CompilationProvider.Combine(uniqueTypes);

        context.RegisterSourceOutput(compilationAndTypes, (spc, source) => Generate(spc, source.Left, source.Right));
    }

    private static HashSet<ISymbol> ReportGroupCycles(SourceProductionContext spc, List<GroupInfo> groups, Dictionary<ISymbol, List<ISymbol>> children, Dictionary<ISymbol, GroupInfo> groupBySymbol)
    {
        // Peel leaves toward their parents so descendants of a cycle are not mistaken for its members.
        var childCounts = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
        foreach (var g in groups)
        {
            childCounts[g.Symbol] = children.TryGetValue(g.Symbol, out var childList) ? childList.Count : 0;
        }

        var queue = new Queue<ISymbol>(childCounts.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        while (queue.Count > 0)
        {
            var symbol = queue.Dequeue();
            childCounts.Remove(symbol);
            var parent = groupBySymbol[symbol].Parent;
            if (parent != null && childCounts.TryGetValue(parent, out var count))
            {
                childCounts[parent] = count - 1;
                if (count == 1)
                {
                    queue.Enqueue(parent);
                }
            }
        }

        var affectedGroups = new HashSet<ISymbol>(childCounts.Keys, SymbolEqualityComparer.Default);
        if (affectedGroups.Count == 0)
        {
            return affectedGroups;
        }

        var cycleDiagnostic = new DiagnosticDescriptor(
            "MAAR001",
            "IGroupEndpoint parent cycle",
            "IGroupEndpoint parent cycle detected: '{0}' is in a cycle of parent references",
            "Generator",
            DiagnosticSeverity.Warning,
            true);
        var descendantDiagnostic = new DiagnosticDescriptor(
            "MAAR006",
            "IGroupEndpoint depends on a parent cycle",
            "Group '{0}' depends on a parent cycle. Group mapping was skipped.",
            "Generator",
            DiagnosticSeverity.Warning,
            true);

        foreach (var group in groups.Where(g => childCounts.ContainsKey(g.Symbol)))
        {
            var symbol = group.Symbol;
            spc.ReportDiagnostic(Diagnostic.Create(cycleDiagnostic, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString()));
            queue.Enqueue(symbol);
        }

        while (queue.Count > 0)
        {
            if (children.TryGetValue(queue.Dequeue(), out var childList))
            {
                foreach (var child in childList)
                {
                    if (affectedGroups.Add(child))
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(descendantDiagnostic, child.Locations.FirstOrDefault(), child.ToDisplayString()));
                        queue.Enqueue(child);
                    }
                }
            }
        }

        return affectedGroups;
    }

    private static void Generate(SourceProductionContext spc, Compilation compilation, ImmutableArray<INamedTypeSymbol> types)
    {
        var groups = new List<GroupInfo>();
        var endpoints = new List<EndpointInfo>();

        var groupEndpointInterfaceSymbol = compilation.GetTypeByMetadataName("MinimalApiAutoRepr.Generated.IGroupEndpoint");
        var genericGroupEndpointInterfaceSymbol = compilation.GetTypeByMetadataName("MinimalApiAutoRepr.Generated.IGroupEndpoint`1");
        var endpointInterfaceSymbol = compilation.GetTypeByMetadataName("MinimalApiAutoRepr.Generated.IEndpoint");
        var genericEndpointInterfaceSymbol = compilation.GetTypeByMetadataName("MinimalApiAutoRepr.Generated.IEndpoint`1");

        ParseTypes(
            spc,
            types,
            groups,
            endpoints,
            groupEndpointInterfaceSymbol,
            genericGroupEndpointInterfaceSymbol,
            endpointInterfaceSymbol,
            genericEndpointInterfaceSymbol);

        groups = groups
            .OrderBy(static g => g.Symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal)
            .ToList();

        endpoints = endpoints
            .OrderBy(static e => e.Symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();

        sb.AppendLine("// <auto-generated />");
        sb.AppendLine();
        sb.AppendLine("namespace MinimalApiAutoRepr.Generated;");
        sb.AppendLine();
        sb.AppendLine("using global::Microsoft.AspNetCore.Routing;");
        sb.AppendLine();
        sb.AppendLine("public static class GeneratedEndpointMappings");
        sb.AppendLine("{");
        sb.AppendLine("    public static IEndpointRouteBuilder MapAutoReprEndpoints(this IEndpointRouteBuilder app)");
        sb.AppendLine("    {");

        var groupBySymbol = groups.ToDictionary(g => (ISymbol)g.Symbol, SymbolEqualityComparer.Default);
        var children = BuildChildrenMap(groups);

        var excludedGroups = ReportGroupCycles(spc, groups, children, groupBySymbol);
        excludedGroups.UnionWith(ReportMissingGroupParents(spc, groups, groupBySymbol));

        var groupVarByType = EmitGroups(sb, groups, children, groupBySymbol, excludedGroups);

        var emittedEndpoint = EmitEndpoints(spc, sb, endpoints, groupVarByType);

        sb.AppendLine("        return app;");
        sb.AppendLine("    }");
        if (groupVarByType.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("    private static IEndpointRouteBuilder MapGroup<T>(IEndpointRouteBuilder app) where T : IGroupEndpoint => T.Map(app);");
        }
        if (emittedEndpoint)
        {
            sb.AppendLine();
            sb.AppendLine("    private static void MapEndpoint<T>(IEndpointRouteBuilder app) where T : IEndpoint => T.Map(app);");
        }
        sb.AppendLine("}");

        spc.AddSource("GeneratedEndpointMappings.g.cs", sb.ToString());
    }

    private static HashSet<ISymbol> ReportMissingGroupParents(SourceProductionContext spc, List<GroupInfo> groups, Dictionary<ISymbol, GroupInfo> groupBySymbol)
    {
        var result = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var desc = new DiagnosticDescriptor(
            "MAAR003",
            "IGroupEndpoint parent not found",
            "IGroupEndpoint parent '{0}' for '{1}' was not discovered. Group mapping was skipped.",
            "Generator",
            DiagnosticSeverity.Warning,
            true);

        foreach (var group in groups)
        {
            if (group.Parent != null && !groupBySymbol.ContainsKey(group.Parent))
            {
                result.Add(group.Symbol);
                spc.ReportDiagnostic(Diagnostic.Create(
                    desc,
                    group.Symbol.Locations.FirstOrDefault(),
                    group.Parent.ToDisplayString(),
                    group.Symbol.ToDisplayString()));
            }
        }

        return result;
    }

    private static void ParseTypes(
        SourceProductionContext spc,
        IEnumerable<INamedTypeSymbol> types,
        List<GroupInfo> groups,
        List<EndpointInfo> endpoints,
        INamedTypeSymbol? groupEndpointInterfaceSymbol,
        INamedTypeSymbol? genericGroupEndpointInterfaceSymbol,
        INamedTypeSymbol? endpointInterfaceSymbol,
        INamedTypeSymbol? genericEndpointInterfaceSymbol)
    {
        var groupMap = groupEndpointInterfaceSymbol?.GetMembers("Map").OfType<IMethodSymbol>().SingleOrDefault();
        var endpointMap = endpointInterfaceSymbol?.GetMembers("Map").OfType<IMethodSymbol>().SingleOrDefault();
        foreach (var symbol in types)
        {
            if (symbol.TypeKind != TypeKind.Class)
            {
                continue;
            }

            var isGroup = ImplementsInterface(symbol, groupEndpointInterfaceSymbol);
            var isEndpoint = ImplementsInterface(symbol, endpointInterfaceSymbol);
            if ((isGroup || isEndpoint) && symbol.IsGenericType)
            {
                var descriptor = new DiagnosticDescriptor(
                    "MAAR005",
                    "Open generic mapping type",
                    "Type '{0}' has unbound type parameters. Mapping was skipped.",
                    "Generator",
                    DiagnosticSeverity.Warning,
                    true);
                spc.ReportDiagnostic(Diagnostic.Create(descriptor, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString()));
                continue;
            }

            if (isGroup)
            {
                INamedTypeSymbol? parent = null;
                var genericGroup = symbol.AllInterfaces.FirstOrDefault(i =>
                    genericGroupEndpointInterfaceSymbol != null
                    && SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, genericGroupEndpointInterfaceSymbol));

                if (genericGroup is INamedTypeSymbol gis && gis.TypeArguments.Length == 1 && gis.TypeArguments[0] is INamedTypeSymbol arg)
                {
                    parent = arg;
                }

                if (HasMapImplementation(symbol, groupMap))
                {
                    groups.Add(new GroupInfo(symbol, parent));
                }
                else
                {
                    ReportInvalidMapMethod(spc, symbol, "IGroupEndpoint");
                }
            }

            if (isEndpoint)
            {
                INamedTypeSymbol? groupType = null;
                var genericEndpoint = symbol.AllInterfaces.FirstOrDefault(i =>
                    genericEndpointInterfaceSymbol != null
                    && SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, genericEndpointInterfaceSymbol));

                if (genericEndpoint is INamedTypeSymbol eis && eis.TypeArguments.Length == 1 && eis.TypeArguments[0] is INamedTypeSymbol eag)
                {
                    groupType = eag;
                }

                if (HasMapImplementation(symbol, endpointMap))
                {
                    endpoints.Add(new EndpointInfo(symbol, groupType));
                }
                else
                {
                    ReportInvalidMapMethod(spc, symbol, "IEndpoint");
                }
            }
        }
    }

    private static bool ImplementsInterface(INamedTypeSymbol symbol, INamedTypeSymbol? interfaceSymbol)
    {
        if (interfaceSymbol == null)
        {
            return false;
        }

        return symbol.AllInterfaces.Any(i =>
            SymbolEqualityComparer.Default.Equals(i, interfaceSymbol)
            || SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, interfaceSymbol));
    }

    private static bool HasMapImplementation(INamedTypeSymbol symbol, IMethodSymbol? contract) =>
        contract != null
        && symbol.FindImplementationForInterfaceMember(contract) is IMethodSymbol implementation
        && SymbolEqualityComparer.Default.Equals(implementation.ContainingType, symbol);

    private static void ReportInvalidMapMethod(SourceProductionContext spc, INamedTypeSymbol symbol, string interfaceName)
    {
        var desc = new DiagnosticDescriptor(
            "MAAR002",
            "Invalid static Map method",
            "Type '{0}' does not declare the static Map implementation required by '{1}'. Mapping was skipped.",
            "Generator",
            DiagnosticSeverity.Warning,
            true);

        spc.ReportDiagnostic(Diagnostic.Create(
            desc,
            symbol.Locations.FirstOrDefault(),
            symbol.ToDisplayString(),
            interfaceName));
    }

    private static Dictionary<ISymbol, List<ISymbol>> BuildChildrenMap(List<GroupInfo> groups)
    {
        var children = new Dictionary<ISymbol, List<ISymbol>>(SymbolEqualityComparer.Default);
        foreach (var g in groups)
        {
            if (g.Parent != null)
            {
                if (!children.TryGetValue(g.Parent, out var list))
                {
                    list = [];
                    children[g.Parent] = list;
                }
                list.Add(g.Symbol);
            }
        }

        foreach (var childList in children.Values)
        {
            childList.Sort(static (x, y) => StringComparer.Ordinal.Compare(
                x.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                y.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        }

        return children;
    }

    private static Dictionary<ISymbol, string> EmitGroups(StringBuilder sb, List<GroupInfo> groups, Dictionary<ISymbol, List<ISymbol>> children, Dictionary<ISymbol, GroupInfo> groupBySymbol, HashSet<ISymbol> excludedGroups)
    {
        var groupVarByType = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        int gi = 0;
        var reservedVariableNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "app"
        };

        var emitted = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var parentVarBySymbol = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        var q = new Queue<ISymbol>();

        foreach (var g in groups.Where(g => g.Parent == null)
            .OrderBy(static x => x.Symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal))
        {
            if (excludedGroups.Contains(g.Symbol))
            {
                continue;
            }

            parentVarBySymbol[g.Symbol] = "app";
            q.Enqueue(g.Symbol);
        }

        while (q.Count > 0)
        {
            var symbol = q.Dequeue();
            if (emitted.Contains(symbol))
            {
                continue;
            }

            if (!groupBySymbol.TryGetValue(symbol, out var ginfo))
            {
                continue;
            }

            if (excludedGroups.Contains(symbol))
            {
                continue;
            }

            var parentVar = parentVarBySymbol.TryGetValue(symbol, out var pv) ? pv : "app";

            var baseName = ToCamelCase(symbol.Name ?? ("group" + (++gi)));
            if (string.Equals(baseName, "app", StringComparison.Ordinal) || SyntaxFacts.GetKeywordKind(baseName) != SyntaxKind.None)
            {
                baseName += "Group";
            }

            var varName = baseName;
            var suffix = 1;
            while (reservedVariableNames.Contains(varName))
            {
                varName = baseName + (++suffix).ToString();
            }

            groupVarByType[symbol] = varName;
            reservedVariableNames.Add(varName);

            // Invoke the group's static Map method with the parent builder and capture the returned builder
            var containingGroup = ginfo.Symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            sb.AppendLine($"        var {varName} = MapGroup<{containingGroup}>({parentVar});");

            // No further group-level Map invocation required; groups implement their mapping in their Map method

            emitted.Add(symbol);

            if (children.TryGetValue(symbol, out var childList))
            {
                foreach (var childSym in childList)
                {
                    if (excludedGroups.Contains(childSym))
                    {
                        continue;
                    }

                    if (!parentVarBySymbol.ContainsKey(childSym))
                    {
                        parentVarBySymbol[childSym] = varName;
                    }

                    q.Enqueue(childSym);
                }
            }
        }

        return groupVarByType;
    }

    private static bool EmitEndpoints(SourceProductionContext spc, StringBuilder sb, List<EndpointInfo> endpoints, Dictionary<ISymbol, string> groupVarByType)
    {
        var groupedEndpointSkippedDesc = new DiagnosticDescriptor(
            "MAAR004",
            "Endpoint group mapping skipped",
            "Endpoint '{0}' references group '{1}', but that group could not be mapped. Endpoint mapping was skipped.",
            "Generator",
            DiagnosticSeverity.Warning,
            true);

        var emitted = false;
        foreach (var ep in endpoints)
        {
            var target = "app";
            if (ep.GroupType != null)
            {
                if (groupVarByType.TryGetValue(ep.GroupType, out var gv))
                {
                    target = gv;
                }
                else
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        groupedEndpointSkippedDesc,
                        ep.Symbol.Locations.FirstOrDefault(),
                        ep.Symbol.ToDisplayString(),
                        ep.GroupType.ToDisplayString()));
                    continue;
                }
            }

            var containing = ep.Symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            // Call the endpoint's static Map method, passing the parent (group route builder or app)
            sb.AppendLine($"        MapEndpoint<{containing}>({target});");
            emitted = true;
        }

        return emitted;
    }

    private static string ToCamelCase(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return s;
        }

        if (s.Length == 1)
        {
            return char.ToLowerInvariant(s[0]).ToString();
        }

        return char.ToLowerInvariant(s[0]) + s.Substring(1);
    }

    // Helper types (avoid C# record types to remain compatible with netstandard2.0)
    private class GroupInfo(INamedTypeSymbol symbol, INamedTypeSymbol? parent)
    {
        public INamedTypeSymbol Symbol { get; } = symbol;
        public INamedTypeSymbol? Parent { get; } = parent;
    }

    private class EndpointInfo(INamedTypeSymbol symbol, INamedTypeSymbol? groupType)
    {
        public INamedTypeSymbol Symbol { get; } = symbol;
        public INamedTypeSymbol? GroupType { get; } = groupType;
    }

    private sealed class INamedTypeSymbolComparer : IEqualityComparer<INamedTypeSymbol>
    {
        public static INamedTypeSymbolComparer Instance { get; } = new();

        public bool Equals(INamedTypeSymbol? x, INamedTypeSymbol? y)
        {
            return SymbolEqualityComparer.Default.Equals(x, y);
        }

        public int GetHashCode(INamedTypeSymbol obj)
        {
            return SymbolEqualityComparer.Default.GetHashCode(obj);
        }
    }
}
