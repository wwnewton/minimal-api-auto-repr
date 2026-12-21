namespace MinimalApiAutoRepr.Tests.Generators;

using System.Runtime.Loader;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using MinimalApiAutoRepr.Generators;

public class ConsumerCompilationTests
{
    [Fact]
    public void WhenConsumerDisablesImplicitUsings_ThenGeneratedInterfacesCompile()
    {
        Compile(
            """
            using Microsoft.AspNetCore.Routing;
            using MinimalApiAutoRepr.Generated;
            public class Endpoint : IEndpoint
            {
                public static void Map(IEndpointRouteBuilder app) { }
            }
            """,
            out var compilation, implicitUsings: false);

        AssertCompiles(compilation);
    }

    [Fact]
    public async Task WhenEndpointHasAnotherMapOverload_ThenRegistersTheInterfaceImplementation()
    {
        var routes = await GetRoutes("""
            public class Endpoint : IEndpoint
            {
                public static void Map(string value) { }
                public static void Map(IEndpointRouteBuilder app) => app.MapGet("/overload", () => "ok");
            }
            """);

        Assert.Equal("/overload", Assert.Single(routes));
    }

    [Fact]
    public async Task WhenGroupAndEndpointImplementMapExplicitly_ThenRegistersTheGroupedRoute()
    {
        var routes = await GetRoutes("""
            public class Group : IGroupEndpoint
            {
                static IEndpointRouteBuilder IGroupEndpoint.Map(IEndpointRouteBuilder app) => app.MapGroup("/explicit");
            }
            public class Endpoint : IEndpoint<Group>
            {
                static void IEndpoint.Map(IEndpointRouteBuilder app) => app.MapGet("/endpoint", () => "ok");
            }
            """);

        Assert.Equal("/explicit/endpoint", Assert.Single(routes));
    }

    [Fact]
    public async Task WhenRecordClassesImplementMappingInterfaces_ThenRegistersTheGroupedRoute()
    {
        var routes = await GetRoutes("""
            public record Group : IGroupEndpoint
            {
                public static IEndpointRouteBuilder Map(IEndpointRouteBuilder app) => app.MapGroup("/record");
            }
            public record Endpoint : IEndpoint<Group>
            {
                public static void Map(IEndpointRouteBuilder app) => app.MapGet("/endpoint", () => "ok");
            }
            """);

        Assert.Equal("/record/endpoint", Assert.Single(routes));
    }

    [Fact]
    public void WhenMappingsHaveUnboundTypeParameters_ThenReportsThemWithoutBreakingGeneratedCode()
    {
        var result = Compile(
            """
            using MinimalApiAutoRepr.Generated;
            public class Group<T> : IGroupEndpoint
            {
                public static IEndpointRouteBuilder Map(IEndpointRouteBuilder app) => app;
                public class NestedEndpoint : IEndpoint
                {
                    public static void Map(IEndpointRouteBuilder app) { }
                }
            }
            public class Endpoint<T> : IEndpoint
            {
                public static void Map(IEndpointRouteBuilder app) { }
            }
            """,
            out var compilation);

        AssertCompiles(compilation);
        Assert.Equal(
            new[] { "Endpoint", "Group", "NestedEndpoint" },
            ReportedTypes(result, "MAAR005"));
    }

    [Fact]
    public void WhenGroupDependsOnACycle_ThenOnlyCycleMembersReceiveTheCycleDiagnostic()
    {
        var result = Compile(
            """
            using MinimalApiAutoRepr.Generated;
            public class A : IGroupEndpoint<B>
            {
                public static IEndpointRouteBuilder Map(IEndpointRouteBuilder app) => app;
            }
            public class B : IGroupEndpoint<A>
            {
                public static IEndpointRouteBuilder Map(IEndpointRouteBuilder app) => app;
            }
            public class Child : IGroupEndpoint<A>
            {
                public static IEndpointRouteBuilder Map(IEndpointRouteBuilder app) => app;
            }
            public class Grandchild : IGroupEndpoint<Child>
            {
                public static IEndpointRouteBuilder Map(IEndpointRouteBuilder app) => app;
            }
            """,
            out var compilation);

        AssertCompiles(compilation);
        Assert.Equal(new[] { "A", "B" }, ReportedTypes(result, "MAAR001"));
        Assert.Equal(new[] { "Child", "Grandchild" }, ReportedTypes(result, "MAAR006"));
    }

    private static GeneratorDriverRunResult Compile(string source, out Compilation compilation, bool implicitUsings = true) =>
        GeneratorTestHelper.RunGenerators(
            source, implicitUsings, out compilation, new EndpointInterfaceGenerator(), new EndpointMapperGenerator());

    private static IEnumerable<string> ReportedTypes(GeneratorDriverRunResult result, string id) =>
        result.Diagnostics.Where(d => d.Id == id)
            .Select(d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan))
            .Order(StringComparer.Ordinal);

    private static void AssertCompiles(Compilation compilation) =>
        Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);

    private static async Task<string?[]> GetRoutes(string source)
    {
        var result = Compile("using Microsoft.AspNetCore.Builder;\nusing MinimalApiAutoRepr.Generated;\n" + source, out var compilation);
        Assert.Empty(result.Diagnostics);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;

        var loadContext = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(stream);
            var mapper = assembly.GetType("MinimalApiAutoRepr.Generated.GeneratedEndpointMappings", throwOnError: true)!;
            await using var app = WebApplication.CreateSlimBuilder().Build();
            mapper.GetMethod("MapAutoReprEndpoints")!.Invoke(null, [app]);
            return ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
                .OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText).ToArray();
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
