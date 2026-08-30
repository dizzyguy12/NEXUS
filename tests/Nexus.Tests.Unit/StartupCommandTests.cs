namespace Nexus.Tests.Unit;

using System.IO;
using Nexus.App.Services;
using Xunit;

public sealed class StartupCommandTests
{
    [Fact]
    public void Parse_accepts_existing_directory_for_explorer_search()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-startup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var command = StartupCommand.Parse(["--search-path", root]);

            Assert.Equal(StartupCommandKind.SearchPath, command.Kind);
            Assert.Equal(Path.GetFullPath(root), command.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Parse_accepts_existing_file_for_file_actions()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-startup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "asset.txt");
        File.WriteAllText(file, "asset");

        try
        {
            var open = StartupCommand.Parse(["--open-file", file]);
            var related = StartupCommand.Parse(["--find-related", file]);

            Assert.Equal(StartupCommandKind.OpenFile, open.Kind);
            Assert.Equal(Path.GetFullPath(file), open.Path);
            Assert.Equal(StartupCommandKind.FindRelated, related.Kind);
            Assert.Equal(Path.GetFullPath(file), related.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Parse_ignores_missing_or_wrong_path_kinds()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-startup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "asset.txt");
        File.WriteAllText(file, "asset");

        try
        {
            Assert.Equal(StartupCommandKind.Activate, StartupCommand.Parse(["--search-path", file]).Kind);
            Assert.Equal(StartupCommandKind.Activate, StartupCommand.Parse(["--open-file", root]).Kind);
            Assert.Equal(StartupCommandKind.Activate, StartupCommand.Parse(["--find-related"]).Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
