namespace MinimalApiAutoRepr.Tests;

using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class GeneratorTestHelper
{
    private static readonly MetadataReference[] References =
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Append(typeof(IEndpointRouteBuilder).Assembly.Location)
        .Append(typeof(WebApplication).Assembly.Location)
        .Distinct()
        .Select(p => MetadataReference.CreateFromFile(p))
        .ToArray();

    /// <summary>Compiles <paramref name="source"/> and runs all <paramref name="generators"/> against it.</summary>
    internal static GeneratorDriverRunResult RunGenerators(string source, params IIncrementalGenerator[] generators) =>
        RunGenerators(source, implicitUsings: true, out _, generators);

    internal static GeneratorDriverRunResult RunGenerators(
        string source, bool implicitUsings, out Compilation output, params IIncrementalGenerator[] generators)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var syntaxTrees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, parseOptions) };
        if (implicitUsings)
        {
            syntaxTrees.Add(CSharpSyntaxTree.ParseText("global using Microsoft.AspNetCore.Routing;", parseOptions));
        }
        var compilation = CSharpCompilation.Create(
            assemblyName: "TestAssembly",
            syntaxTrees: syntaxTrees,
            references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: generators.Select(g => g.AsSourceGenerator()),
            parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out _);
        return driver.GetRunResult();
    }
}
