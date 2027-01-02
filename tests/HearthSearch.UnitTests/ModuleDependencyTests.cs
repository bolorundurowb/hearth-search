using System.Xml.Linq;
using Xunit;
using OmniAssert;

namespace HearthSearch.UnitTests;

public sealed class ModuleDependencyTests
{
    [Theory]
    [InlineData("Core")]
    [InlineData("Crawling", "Core")]
    [InlineData("Infrastructure", "Core")]
    [InlineData("Indexing", "Core")]
    [InlineData("Search", "Core")]
    [InlineData("Api", "Core", "Crawling", "Infrastructure", "Indexing", "Search")]
    public void ProjectReferencesRespectModuleBoundaries(string module, params string[] expectedModules)
    {
        var projectDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        while (projectDirectory is not null && !File.Exists(Path.Combine(projectDirectory.FullName, "HearthSearch.slnx")))
        {
            projectDirectory = projectDirectory.Parent;
        }

        Ensure.Must((object?)(projectDirectory)).NotBeNull();
        var projectName = $"HearthSearch.{module}";
        var projectPath = Path.Combine(projectDirectory.FullName, "src", projectName, $"{projectName}.csproj");
        var references = XDocument.Load(projectPath)
            .Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension((string?)reference.Attribute("Include")))
            .OrderBy(name => name, StringComparer.Ordinal);

        Ensure.Must(references).BeSequenceEqual(expectedModules.Select(name => $"HearthSearch.{name}").OrderBy(name => name, StringComparer.Ordinal));
    }
}
