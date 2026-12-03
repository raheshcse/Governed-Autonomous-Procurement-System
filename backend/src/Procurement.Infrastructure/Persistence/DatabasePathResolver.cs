namespace Procurement.Infrastructure.Persistence;

/// <summary>
/// Works out where the SQLite database file lives, so the API, the EF tools and anything else agree.
/// Order of preference: the PROCUREMENT_DB_PATH environment variable, then backend/data/procurement.db
/// found by walking up the folder tree from the current folder (or the program's folder).
/// </summary>
public static class DatabasePathResolver
{
    public const string EnvironmentVariableName = "PROCUREMENT_DB_PATH";
    public const string FileName = "procurement.db";

    public static string ResolveDefaultDatabasePath()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                // Case 1: we are somewhere above or at the project root, which contains backend/data.
                var nested = Path.Combine(directory.FullName, "backend", "data");
                if (Directory.Exists(nested))
                {
                    return Path.Combine(nested, FileName);
                }

                // Case 2: we are inside the backend folder itself, which contains data.
                if (string.Equals(directory.Name, "backend", StringComparison.OrdinalIgnoreCase))
                {
                    var direct = Path.Combine(directory.FullName, "data");
                    if (Directory.Exists(direct))
                    {
                        return Path.Combine(direct, FileName);
                    }
                }

                directory = directory.Parent;
            }
        }

        throw new InvalidOperationException(
            "Could not find the backend/data folder. Set the " + EnvironmentVariableName +
            " environment variable to the full path of the SQLite database file.");
    }
}
