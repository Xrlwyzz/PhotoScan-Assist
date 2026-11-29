using System.Text.Json;

namespace PhotoScan;

internal sealed record BatchState(string Name, PhotoState[] Photos);
internal sealed record PhotoLocation(int Batch, int Photo);
internal sealed record ExportResultState(string Folder, string Summary, string[] Details, PhotoLocation[] Failures, bool Visible,
    string? NameTemplate = null);
internal sealed record SessionState(BatchState[] Batches, string[] CommittedCaptures, int SelectedBatch, int SelectedPhoto,
    int BatchNumber, ExportResultState? Export = null);

internal sealed class SessionStore : IDisposable
{
    private readonly string _root, _captures, _journal, _backup;
    private readonly FileStream _lock;

    public SessionStore()
    {
        _root = ProfilePaths.Workspace;
        _captures = Path.Combine(_root, "Scans");
        Directory.CreateDirectory(_captures);
        _journal = Path.Combine(_root, "arbeitsstand.json");
        _backup = Path.Combine(_root, "arbeitsstand.bak");
        _lock = new FileStream(Path.Combine(_root, "arbeitsstand.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public SessionState? Read()
    {
        SessionState? ReadFile(string path) => JsonSerializer.Deserialize<SessionState>(File.ReadAllText(path));
        if (!File.Exists(_journal)) return File.Exists(_backup) ? ReadFile(_backup) : null;
        try { return ReadFile(_journal); }
        catch (Exception error) when (File.Exists(_backup) && (error is JsonException or IOException))
        {
            return ReadFile(_backup);
        }
    }

    public void Write(SessionState state)
    {
        string draft = Path.Combine(_root, $"arbeitsstand-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(_journal)) File.Replace(draft, _journal, _backup);
            else File.Move(draft, _journal);
        }
        finally { File.Delete(draft); }
    }

    public string CreateCapture() => Directory.CreateDirectory(Path.Combine(_captures, $"scan-{Guid.NewGuid():N}")).FullName;

    public static bool IsCapturedPhoto(string path)
    {
        string? capture = Path.GetDirectoryName(Path.GetFullPath(path));
        if (capture is null || !string.Equals(Path.GetDirectoryName(capture), Path.Combine(ProfilePaths.Workspace, "Scans"),
            StringComparison.OrdinalIgnoreCase)) return false;
        string name = Path.GetFileName(capture);
        return name.StartsWith("scan-", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name[5..], "N", out _);
    }

    public IEnumerable<(string Id, string[] Pages)> UnfinishedCaptures(IReadOnlySet<string> committed)
    {
        foreach (var path in CaptureDirectories())
        {
            string id = Path.GetFileName(path);
            if (committed.Contains(id)) continue;
            string[] pages = Directory.GetFiles(path, "Scan-*.png").Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (pages.Length > 0) yield return (id, pages);
        }
    }

    public void Discard()
    {
        string[] captureDirectories = CaptureDirectories().ToArray();
        Write(new SessionState([], captureDirectories.Select(Path.GetFileName).OfType<string>().ToArray(), -1, -1, 0));
        File.Delete(_backup);
        foreach (var path in captureDirectories)
        {
            try { Directory.Delete(path, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Debug.WriteLine(error); }
        }
    }

    private IEnumerable<string> CaptureDirectories() => Directory.EnumerateDirectories(_captures, "scan-*")
        .Where(path => string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), _captures, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(Path.GetFileName(path)[5..], "N", out _) &&
            !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));

    public void Dispose() => _lock.Dispose();
}
