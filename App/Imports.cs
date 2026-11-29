using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PhotoScan;

internal enum ImportMode { Auto, Fronts, Alternating, BackFirst, Suffixes }
internal sealed record ImportedBatch(string Name, IReadOnlyList<Photo> Photos, ImportMode Mode);

internal static class Imports
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string first, string second);

    private static readonly HashSet<string> ImageExtensions =
        new([".jpeg", ".jpg", ".png", ".tif", ".tiff", ".bmp", ".gif"], StringComparer.OrdinalIgnoreCase);

    private static readonly Regex SideSuffix = new(
        @"^(?<base>.+?)[ _.-](?<side>a|b|front|back|vorderseite|rückseite|rueckseite|vorn|hinten)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsSupportedImage(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    public static (IReadOnlyList<Photo> Photos, ImportMode Mode) ReadFiles(IEnumerable<string> paths, ImportMode requested)
    {
        var files = paths.Where(IsSupportedImage).ToArray();
        Array.Sort(files, (first, second) => StrCmpLogicalW(Path.GetFileName(first), Path.GetFileName(second)));
        var named = PairNamed(files);
        ImportMode mode = requested;
        if (mode == ImportMode.Auto)
            mode = named.Any(photo => photo.HasBack) ? ImportMode.Suffixes
                : files.Length % 2 == 0 && LooksAlternating(files) ? ImportMode.Alternating : ImportMode.Fronts;
        IReadOnlyList<Photo> photos = mode switch
        {
            ImportMode.Suffixes => named,
            ImportMode.Alternating => Scanning.Pairs(files),
            ImportMode.BackFirst => Scanning.Pairs(files, true),
            _ => files.Select(file => new Photo(file)).ToArray()
        };
        return (photos, mode);
    }

    public static IReadOnlyList<ImportedBatch> Read(string directory, bool recursive, ImportMode requested,
        CancellationToken cancellation)
    {
        List<ImportedBatch> batches = [];
        var pending = new Queue<string>();
        pending.Enqueue(directory);
        while (pending.TryDequeue(out string? current))
        {
            cancellation.ThrowIfCancellationRequested();
            var (photos, mode) = ReadFiles(Directory.EnumerateFiles(current), requested);
            if (photos.Count > 0) batches.Add(new ImportedBatch(new DirectoryInfo(current).Name, photos, mode));
            if (recursive)
                foreach (string child in Directory.EnumerateDirectories(current).Order(StringComparer.OrdinalIgnoreCase))
                    if (new DirectoryInfo(child).LinkTarget is null) pending.Enqueue(child);
        }
        return batches;
    }

    private static IReadOnlyList<Photo> PairNamed(string[] files)
    {
        var entries = files.Select(path =>
        {
            string name = Path.GetFileNameWithoutExtension(path);
            var match = SideSuffix.Match(name);
            bool back = match.Success && match.Groups["side"].Value.ToLowerInvariant()
                is "b" or "back" or "rückseite" or "rueckseite" or "hinten";
            return (Path: path, Key: match.Success ? match.Groups["base"].Value : name, Back: back,
                ExplicitFront: match.Success && !back);
        });
        var photos = new List<Photo>();
        foreach (var group in entries.GroupBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
        {
            var front = group.Where(entry => !entry.Back).ToArray();
            var back = group.Where(entry => entry.Back).ToArray();
            if (front.Length == 1 && back.Length == 1)
            {
                photos.Add(new Photo(front[0].Path, back[0].Path));
                continue;
            }
            foreach (var member in group)
                photos.Add(new Photo(member.Path, missingBack: member.ExplicitFront || member.Back));
        }
        return photos;
    }

    public static bool LooksAlternating(IReadOnlyList<string> files, bool backFirst = false)
    {
        if (files.Count < 4) return false;
        int count = Math.Min(files.Count / 2, 8);
        int first = backFirst ? 1 : 0;
        int likely = 0;
        for (int pair = 0; pair < count; pair++)
        {
            try
            {
                double front = LightFraction(files[pair * 2 + first]);
                double back = LightFraction(files[pair * 2 + 1 - first]);
                if (back >= 0.77 && back - front >= 0.30) likely++;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
        }
        return likely == count;
    }

    private static double LightFraction(string path)
    {
        using var photo = BitmapTools.Load(path, out _);
        using var tiny = BitmapTools.Resize(photo, new Size(48, 48));
        byte[] bytes = BitmapTools.ReadBgr(tiny);
        int light = 0;
        for (int i = 0; i < bytes.Length; i += 3)
            if (Math.Min(bytes[i], Math.Min(bytes[i + 1], bytes[i + 2])) >= 202) light++;
        return light / (double)(bytes.Length / 3);
    }
}
