namespace D365ConsultantAgent.Jobs;

/// <summary>Unpacks a solution zip into source format. Seam for tests (pac CLI is slow and external).</summary>
public interface ISolutionUnpacker
{
    Task UnpackAsync(string zipPath, string outputDirectory, CancellationToken cancellationToken = default);
}

/// <summary>`pac solution unpack` wrapper (SolutionPackager source format).</summary>
public sealed class PacSolutionUnpacker : ISolutionUnpacker
{
    private readonly string _pacExecutable;

    public PacSolutionUnpacker(SnapshotOptions options)
    {
        _pacExecutable = ResolvePacExecutable(options.PacExecutable);
    }

    public async Task UnpackAsync(string zipPath, string outputDirectory, CancellationToken cancellationToken = default)
    {
        var (exitCode, output) = await ProcessRunner.RunAsync(
            _pacExecutable,
            ["solution", "unpack", "--zipfile", zipPath, "--folder", outputDirectory, "--packagetype", "Unmanaged", "--allowDelete"],
            workingDirectory: null,
            TimeSpan.FromMinutes(5),
            cancellationToken);

        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"pac solution unpack failed (exit {exitCode}). Output tail: {output[^Math.Min(output.Length, 1500)..]}");
        }
    }

    public static string ResolvePacExecutable(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var launcher = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "PowerAppsCLI", "pac.cmd");
        return File.Exists(launcher) ? launcher : "pac";
    }
}
