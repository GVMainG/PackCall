using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using PackCall.Infrastructure;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Unit")]
[Trait("Module", "Operators")]
public sealed class OperatorAssemblyBoundaryTests
{
    private static readonly string[] AllowedOperatorLibraries =
    [
        "Microsoft.Extensions.Configuration.Abstractions/10.0.0",
        "Microsoft.Extensions.DependencyInjection.Abstractions/10.0.0",
        "Microsoft.Extensions.Logging.Abstractions/10.0.0",
        "Microsoft.Extensions.Primitives/10.0.0",
        "PackCall.Core/1.0.0"
    ];

    [Fact]
    public void ProductProjectsHaveOnlyTheDeclaredDirectReferences()
    {
        Assert.Empty(ProjectReferences("PackCall.Core"));
        Assert.Equal([CoreProject], ProjectReferences("PackCall.Operators"));
        Assert.Equal([CoreProject], ProjectReferences("PackCall.Infrastructure"));
        Assert.Equal(
            new[] { CoreProject, OperatorsProject, InfrastructureProject }.Order(StringComparer.Ordinal),
            ProjectReferences("PackCall.Api").Order(StringComparer.Ordinal));
        Assert.Equal(
            new[] { CoreProject, OperatorsProject, InfrastructureProject }.Order(StringComparer.Ordinal),
            ProjectReferences("PackCall.Worker").Order(StringComparer.Ordinal));
        Assert.Equal([InfrastructureProject], ProjectReferences("PackCall.Migrator"));
        Assert.Contains(OperatorsProject, TestProjectReferences());
        Assert.Contains(InfrastructureProject, TestProjectReferences());
    }

    [Fact]
    public void OperatorsReferencesOnlyAllowedPackagesAndNoInfrastructure()
    {
        var packages = Packages("PackCall.Operators");
        Assert.Equal(
            new[]
            {
                ("Microsoft.Extensions.Configuration.Abstractions", "10.0.0"),
                ("Microsoft.Extensions.DependencyInjection.Abstractions", "10.0.0"),
                ("Microsoft.Extensions.Logging.Abstractions", "10.0.0")
            },
            packages.OrderBy(package => package.Id, StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(packages, package => ForbiddenDependency(package.Id));
    }

    [Fact]
    public void OperatorsMetadataAndResolvedAssetsContainNoForbiddenDependencies()
    {
        var assembly = typeof(OperatorModules).Assembly;
        var references = assembly.GetReferencedAssemblies().Select(reference => reference.Name ?? "").ToArray();
        Assert.DoesNotContain(references, ForbiddenAssembly);
        Assert.Equal(AllowedOperatorLibraries.Order(StringComparer.Ordinal),
            AssetLibraries("PackCall.Operators").Order(StringComparer.Ordinal));

        var infrastructureAssembly = typeof(AppDbContext).Assembly;
        var infrastructureReferences = infrastructureAssembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? "").ToArray();
        Assert.DoesNotContain(infrastructureReferences, name =>
            name.Equals(assembly.GetName().Name, StringComparison.Ordinal) || name.Contains("Operators", StringComparison.Ordinal));
        Assert.DoesNotContain(AssetLibraries("PackCall.Infrastructure"), library =>
            library.StartsWith("PackCall.Operators/", StringComparison.Ordinal));
        Assert.DoesNotContain(infrastructureAssembly.GetTypes(), type => typeof(IOperatorModule).IsAssignableFrom(type));
    }

    [Fact]
    public void LibrariesDoNotExposeConfigurationOnlyParsingOrEnvironmentInference()
    {
        var configuration = typeof(IConfiguration);
        Assert.Null(typeof(TestOperatorSettings).GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [configuration]));
        Assert.Null(typeof(TelegramOperatorSettings).GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [configuration]));
        Assert.NotNull(typeof(TestOperatorSettings).GetMethod("Parse", BindingFlags.Public | BindingFlags.Static,
            [configuration, typeof(PackCall.Core.Hosting.PackCallEnvironment)]));
        var catalogOverloads = typeof(OperatorModules).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.Name == nameof(OperatorModules.AddOperatorCatalog)).ToArray();
        Assert.Equal(2, catalogOverloads.Length);
        Assert.All(catalogOverloads, method =>
        {
            Assert.Equal(typeof(PackCall.Core.Hosting.PackCallEnvironment), method.GetParameters()[2].ParameterType);
            Assert.Equal(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection), method.ReturnType);
        });
        var workerOverloads = typeof(OperatorModules).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.Name == nameof(OperatorModules.AddWorkerOperatorsAsync)).ToArray();
        Assert.Equal(2, workerOverloads.Length);
        Assert.All(workerOverloads, method =>
        {
            Assert.Equal(typeof(PackCall.Core.Hosting.PackCallEnvironment), method.GetParameters()[2].ParameterType);
            Assert.Equal(typeof(Task<Microsoft.Extensions.DependencyInjection.IServiceCollection>), method.ReturnType);
        });
        Assert.DoesNotContain(typeof(OperatorModules).GetMethods(BindingFlags.Public | BindingFlags.Static),
            method => method.Name == "AddOperatorModules");
        Assert.Null(typeof(OperatorModules).Assembly.GetType("PackCall.Operators.OperatorHostRole"));
        Assert.Null(typeof(IOperatorModule).GetMethod("IsEnabled"));
        Assert.Null(typeof(IOperatorModule).GetMethod("RegisterAsync"));
        Assert.Null(typeof(IOperatorModule).GetMethod("MeasurementProfile"));
        Assert.NotNull(typeof(IOperatorModule).GetMethod(nameof(IOperatorModule.DescribeRoute)));
        Assert.NotNull(typeof(IOperatorModule).GetMethod(nameof(IOperatorModule.RegisterWorkerAsync)));
    }

    private static bool ForbiddenDependency(string name) =>
        name.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Microsoft.Extensions.Hosting", StringComparison.Ordinal)
        || name.StartsWith("Serilog", StringComparison.Ordinal)
        || name.Equals("PackCall.Infrastructure", StringComparison.Ordinal);

    private static bool ForbiddenAssembly(string name) =>
        ForbiddenDependency(name) || name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);

    private static string[] AssetLibraries(string project)
    {
        var path = Path.Combine(RepositoryRoot(), "src", project, "obj", "project.assets.json");
        Assert.True(File.Exists(path), $"Resolved assets were not found: {path}");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("libraries").EnumerateObject().Select(property => property.Name).ToArray();
    }

    private static string[] ProjectReferences(string project) =>
        ReadProjectReferences(Path.Combine(RepositoryRoot(), "src", project, $"{project}.csproj"));

    private static string[] TestProjectReferences() =>
        ReadProjectReferences(Path.Combine(RepositoryRoot(), "tests", "PackCall.Test", "PackCall.Test.csproj"));

    private static string[] ReadProjectReferences(string projectPath)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        return XDocument.Load(projectPath).Descendants("ProjectReference")
            .Select(element => Path.GetFullPath(Path.Combine(directory, element.Attribute("Include")!.Value.Replace('\\', Path.DirectorySeparatorChar))))
            .ToArray();
    }

    private static (string Id, string Version)[] Packages(string project)
    {
        var path = Path.Combine(RepositoryRoot(), "src", project, $"{project}.csproj");
        return XDocument.Load(path).Descendants("PackageReference")
            .Select(element => (element.Attribute("Include")!.Value, element.Attribute("Version")!.Value)).ToArray();
    }

    private static string CoreProject => Path.Combine(RepositoryRoot(), "src", "PackCall.Core", "PackCall.Core.csproj");
    private static string OperatorsProject => Path.Combine(RepositoryRoot(), "src", "PackCall.Operators", "PackCall.Operators.csproj");
    private static string InfrastructureProject => Path.Combine(RepositoryRoot(), "src", "PackCall.Infrastructure", "PackCall.Infrastructure.csproj");

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        while (directory is not null && !(Directory.Exists(Path.Combine(directory.FullName, "src", "PackCall.Worker"))
            && Directory.Exists(Path.Combine(directory.FullName, "tests", "PackCall.Test"))))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
