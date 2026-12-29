// SPDX-License-Identifier: MIT
using Setzerei.Tests.Common;

namespace Setzerei.Tests.Clients;

/// <summary>Plakette enthält eine Kopie des Zugriffs auf die Setzerei; beide bleiben gleich, und die Dateien taugen für ein öffentliches Repository.</summary>
public sealed class ClientCopyTests
{
    private static readonly string Own = Path.Combine(CommonTests.RepositoryFolder(), "src", "Setzerei.Client");
    private static readonly string Copy = Path.Combine(CommonTests.RepositoryFolder(), "external", "plakette", "src", "Setzerei.Client");

    [Fact]
    public void The_client_is_the_same_in_both_repositories()
    {
        var files = Sources(Own);
        Assert.NotEmpty(files);
        Assert.Equal(files, Sources(Copy));
        Assert.All(files, f => Assert.True(Text(Path.Combine(Own, f)) == Text(Path.Combine(Copy, f)), f));
    }

    [Fact]
    public void The_client_does_not_point_to_documents_of_the_server()
    {
        foreach (var file in Sources(Own).Append("README.md").Append("Setzerei.Client.csproj"))
        {
            var text = Text(Path.Combine(Own, file));
            Assert.False(text.Contains("docs/", StringComparison.OrdinalIgnoreCase) || text.Contains("docs\\", StringComparison.OrdinalIgnoreCase) || text.Contains("ARCHITEKTUR", StringComparison.OrdinalIgnoreCase), file);
        }
    }

    private static List<string> Sources(string folder) => [.. Directory.GetFiles(folder, "*.cs").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private static string Text(string file) => File.ReadAllText(file).ReplaceLineEndings("\n");
}
