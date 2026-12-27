namespace VslGovernanceDemo;

/// <summary>
/// Makes a TAMPERED COPY of a ledger file, to show that edits are detected. The original file is never changed.
/// </summary>
public static class LedgerTamper
{
    public static void CopyWithEdit(string sourcePath, string destinationPath, string target, string replacement, bool lastOccurrence = false)
    {
        var text = File.ReadAllText(sourcePath);
        var index = lastOccurrence ? text.LastIndexOf(target, StringComparison.Ordinal) : text.IndexOf(target, StringComparison.Ordinal);
        if (index < 0)
        {
            throw new InvalidOperationException($"'{target}' was not found in the ledger file.");
        }

        File.WriteAllText(destinationPath, text.Remove(index, target.Length).Insert(index, replacement));
    }
}
