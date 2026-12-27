namespace VslGovernanceDemo;

public static class SampleDataLocator
{
    /// <summary>
    /// The folder for ledger files: <c>--data-dir &lt;path&gt;</c> if given, otherwise <c>sample-data</c> next to the project file,
    /// otherwise <c>sample-data</c> in the current directory.
    /// </summary>
    public static string Resolve(string[] args)
    {
        var flag = Array.IndexOf(args, "--data-dir");
        if (flag >= 0 && flag + 1 < args.Length)
        {
            return Path.GetFullPath(args[flag + 1]);
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VslGovernanceDemo.csproj")))
            {
                return Path.Combine(dir.FullName, "sample-data");
            }
        }

        return Path.Combine(Environment.CurrentDirectory, "sample-data");
    }
}
