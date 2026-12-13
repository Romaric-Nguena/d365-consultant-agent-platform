using System.Diagnostics;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class GitWorkTrackerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));

    public GitWorkTrackerTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Git may hold transient locks on Windows.
        }
    }

    private string CreateSourceRepo()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        RunGit(source, "init");
        File.WriteAllText(Path.Combine(source, "First.cs"), "namespace A { public class First {} }");
        RunGit(source, "add", "-A");
        RunGit(source, "-c", "user.name=T", "-c", "user.email=t@t", "commit", "-m", "first");
        return source;
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0, p.StandardError.ReadToEnd());
    }

    [Fact]
    public async Task Clones_then_updates_the_working_copy()
    {
        var source = CreateSourceRepo();
        var tracker = new GitWorkTracker(new CodeIndexOptions { WorkRoot = Path.Combine(_root, "cache") });

        // First call: clone.
        var localPath = await tracker.CloneOrUpdateRepoAsync(source);
        File.Exists(Path.Combine(localPath, "First.cs")).Should().BeTrue();

        // New commit upstream → second call updates the same working copy.
        File.WriteAllText(Path.Combine(source, "Second.cs"), "namespace A { public class Second {} }");
        RunGit(source, "add", "-A");
        RunGit(source, "-c", "user.name=T", "-c", "user.email=t@t", "commit", "-m", "second");

        var samePath = await tracker.CloneOrUpdateRepoAsync(source);

        samePath.Should().Be(localPath);
        File.Exists(Path.Combine(localPath, "Second.cs")).Should().BeTrue("the update must pull new commits");
    }
}
