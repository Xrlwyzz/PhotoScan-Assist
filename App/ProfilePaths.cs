namespace PhotoScan;

internal static class ProfilePaths
{
    private static readonly string Profile = ResolveProfile();

    private static string? WorkspaceOverride => ReadOverride("PHOTOSCAN_ARBEITSORDNER", "FOTOSTAPEL_ARBEITSORDNER");
    internal static string? OllamaExecutable => ReadOverride("PHOTOSCAN_OLLAMA_EXE", "FOTOSTAPEL_OLLAMA_EXE");
    internal static string Settings => Path.Combine(WorkspaceOverride ?? Profile, "einstellungen.json");
    internal static string Workspace => Path.GetFullPath(WorkspaceOverride ?? Path.Combine(Profile, "Arbeitsstand"));

    private static string ResolveProfile()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string current = Path.Combine(root, "PhotoScan");
        string legacy = Path.Combine(root, "FotoStapel");
        // Existing sessions contain absolute paths to scan originals in the old profile.
        return !Directory.Exists(current) && Directory.Exists(legacy) ? legacy : current;
    }

    private static string? ReadOverride(string variable, string legacyVariable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        return !string.IsNullOrWhiteSpace(value) ? value :
            Environment.GetEnvironmentVariable(legacyVariable) is { } legacy && !string.IsNullOrWhiteSpace(legacy) ? legacy : null;
    }
}
