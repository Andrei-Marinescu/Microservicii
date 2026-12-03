[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace NotificationService.Tests;

/// <summary>Locul fișierelor de contract Pact: directorul „pacts” din rădăcina depozitului.</summary>
internal static class PactPaths
{
    public static string RepoRoot { get; } = FindRoot();

    public static string PactDir => Path.Combine(RepoRoot, "pacts");

    public static FileInfo PactFile(string consumer, string provider) =>
        new(Path.Combine(PactDir, $"{consumer}-{provider}.json"));

    public static IReadOnlyList<FileInfo> PactFilesFor(string provider) =>
        Directory.Exists(PactDir) ? new DirectoryInfo(PactDir).GetFiles($"*-{provider}.json") : [];

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Integrare.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Nu găsesc rădăcina depozitului (Integrare.slnx).");
    }
}
