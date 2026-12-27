namespace Procurement.Governance.Tests;

/// <summary>Finds the backend folder (the one that holds Procurement.slnx) from the test output folder.</summary>
internal static class BoundaryPaths
{
    public static string BackendRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Procurement.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not find Procurement.slnx above the test output folder.");
    }

    public static string GovernanceProjectFile() =>
        Path.Combine(BackendRoot(), "governance", "Procurement.Governance", "Procurement.Governance.csproj");
}
