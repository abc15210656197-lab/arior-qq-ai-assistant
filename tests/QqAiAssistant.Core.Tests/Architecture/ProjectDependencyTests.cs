using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace QqAiAssistant.Core.Tests.Architecture;

public sealed class ProjectDependencyTests
{
    private const string SolutionFile = "QqAiAssistant.sln";
    private const string RepositoryRootMetadata = "ProjectDependencyTestRepositoryRoot";
    private static readonly StringComparer ProjectPathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Regex SolutionProject = new(
        """^Project\("[^"]+"\)\s*=\s*"[^"]*"\s*,\s*"(?<path>[^"]+\.[a-z]+proj)"\s*,""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Lazy<ProjectGraph> RepositoryGraph = new(ReadProjectGraph);

    [Fact]
    public void Production_projects_do_not_reference_test_projects()
    {
        var graph = RepositoryGraph.Value;
        foreach (var project in graph.ProductionProjects)
        foreach (var reference in project.References)
        {
            Assert.False(graph.Projects[reference].IsTest,
                $"Production project references a test project: {graph.Describe([project.Path, reference])}");
        }
    }

    [Theory]
    [InlineData("QqAiAssistant.Core")]
    [InlineData("QqAiAssistant.Contracts")]
    public void Portable_layers_do_not_depend_on_windows_projects(string projectName)
    {
        var graph = RepositoryGraph.Value;
        var rootProject = Assert.Single(graph.ProductionProjects,
            project => ProjectPathComparer.Equals(Path.GetFileNameWithoutExtension(project.Path), projectName));
        var path = FindPath(graph, rootProject.Path, project => project.RequiresWindows);
        Assert.True(path is null,
            path is null ? null : $"Portable layer depends on a Windows project: {graph.Describe(path)}");
    }

    [Fact]
    public void Production_project_references_have_no_cycles()
    {
        var graph = RepositoryGraph.Value;
        foreach (var project in graph.ProductionProjects)
        foreach (var reference in project.References)
        {
            var cycle = FindPath(graph, reference, target => ProjectPathComparer.Equals(target.Path, project.Path));
            Assert.True(cycle is null,
                cycle is null ? null : $"Production project reference cycle: {graph.Describe(cycle.Prepend(project.Path))}");
        }
    }

    private static IReadOnlyList<string>? FindPath(ProjectGraph graph, string start, Func<Project, bool> matches)
    {
        var visited = new HashSet<string>(ProjectPathComparer);
        var path = new List<string>();
        return Visit(start) ? path : null;

        bool Visit(string current)
        {
            if (!visited.Add(current)) return false;

            path.Add(current);
            var project = graph.Projects[current];
            if (matches(project)) return true;

            foreach (var reference in project.References)
                if (Visit(reference)) return true;

            path.RemoveAt(path.Count - 1);
            return false;
        }
    }

    private static ProjectGraph ReadProjectGraph()
    {
        var repository = typeof(ProjectDependencyTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == RepositoryRootMetadata).Value;
        Assert.False(string.IsNullOrWhiteSpace(repository), "The test assembly must identify its source checkout.");
        var root = repository!;
        var solution = Path.Combine(root, SolutionFile);
        Assert.True(File.Exists(solution), $"Cannot find the source solution at {solution}.");

        // Start with solution members and follow local production references. Files generated beside
        // the project, such as WPF temporary projects, cannot become nodes by merely existing.
        var solutionPaths = File.ReadLines(solution)
            .Select(line => SolutionProject.Match(line))
            .Where(match => match.Success)
            .Select(match => ResolvePath(root, match.Groups["path"].Value))
            .ToHashSet(ProjectPathComparer);
        Assert.NotEmpty(solutionPaths);

        var pending = new Queue<string>(solutionPaths);
        var projects = new Dictionary<string, Project>(ProjectPathComparer);
        var testDirectory = Path.Combine(root, "tests");
        while (pending.TryDequeue(out var path))
        {
            if (projects.ContainsKey(path)) continue;

            var xml = XDocument.Load(path);
            var properties = xml.Descendants().Where(element => element.Parent?.Name.LocalName == "PropertyGroup").ToArray();
            var isTest = IsUnderDirectory(testDirectory, path) || HasTrueProperty(properties, "IsTestProject");
            var requiresWindows = HasTrueProperty(properties, "UseWPF") || HasTrueProperty(properties, "UseWindowsForms") ||
                properties
                    .Any(property => property.Name.LocalName is "TargetFramework" or "TargetFrameworks" &&
                        property.Value.Contains("-windows", StringComparison.OrdinalIgnoreCase));
            string[] references = isTest
                ? []
                : xml.Descendants().Where(item => item.Name.LocalName == "ProjectReference" &&
                    item.Parent?.Name.LocalName == "ItemGroup")
                    .SelectMany(item => (item.Attribute("Include")?.Value ?? "").Split(';',
                        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    .Select(include => ResolvePath(Path.GetDirectoryName(path)!, include))
                    .Where(reference => solutionPaths.Contains(reference) || IsUnderDirectory(root, reference))
                    .Distinct(ProjectPathComparer)
                    .ToArray();

            projects.Add(path, new Project(path, isTest, requiresWindows, references));
            foreach (var reference in references)
                pending.Enqueue(reference);
        }

        return new(root, projects);
    }

    private static bool HasTrueProperty(IEnumerable<XElement> properties, string name) =>
        properties.Any(property => property.Name.LocalName == name &&
            string.Equals(property.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));

    private static string ResolvePath(string directory, string relativePath) =>
        Path.GetFullPath(relativePath.Replace('\\', Path.DirectorySeparatorChar), directory);

    private static bool IsUnderDirectory(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private sealed record Project(string Path, bool IsTest, bool RequiresWindows, string[] References);

    private sealed record ProjectGraph(string Root, Dictionary<string, Project> Projects)
    {
        public IEnumerable<Project> ProductionProjects => Projects.Values.Where(project => !project.IsTest);

        public string Describe(IEnumerable<string> path) =>
            string.Join(" -> ", path.Select(project => Path.GetRelativePath(Root, project)));
    }
}
