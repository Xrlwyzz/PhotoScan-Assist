using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace PhotoScan;

internal sealed class ExportFileNameTemplate
{
    public const string DefaultText = "{DATE}_{N}";
    public const string LegacyUndatedText = "undatiert";
    private const int MaxStemLength = 240;
    private static readonly Regex Markers = new(@"\{\{|\}\}|\{([^{}]*)\}|[{}]", RegexOptions.CultureInvariant);
    private static readonly Regex InvalidCharacters = new(@"[<>:""/\\|?*\p{Cc}]+", RegexOptions.CultureInvariant);
    private static readonly Regex DeviceName = new(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *(\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, Func<ExportPhoto, string>> Values = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DATE"] = photo => photo.Date?.ToString() ?? UndatedText,
        ["YYYY"] = photo => Number(photo.Date?.Year, "0000"),
        ["YY"] = photo => Number(photo.Date?.Year % 100, "00"),
        ["MM"] = photo => Number(photo.Date?.Month, "00"),
        ["M"] = photo => Number(photo.Date?.Month),
        ["DD"] = photo => Number(photo.Date?.Day, "00"),
        ["D"] = photo => Number(photo.Date?.Day),
        ["YYYY-MM-DD"] = photo => photo.Date?.ToString() ?? "",
        ["YYYY-MM"] = photo => JoinDate("-", Number(photo.Date?.Year, "0000"), Number(photo.Date?.Month, "00")),
        ["DD.MM.YYYY"] = photo => JoinDate(".", Number(photo.Date?.Day, "00"), Number(photo.Date?.Month, "00"), Number(photo.Date?.Year, "0000")),
        ["DD.MM.YY"] = photo => JoinDate(".", Number(photo.Date?.Day, "00"), Number(photo.Date?.Month, "00"), Number(photo.Date?.Year % 100, "00")),
        ["MM.YYYY"] = photo => JoinDate(".", Number(photo.Date?.Month, "00"), Number(photo.Date?.Year, "0000")),
        ["MM.YY"] = photo => JoinDate(".", Number(photo.Date?.Month, "00"), Number(photo.Date?.Year % 100, "00")),
        ["ORIGINAL"] = photo => photo.OriginalFileName,
        ["BATCH"] = photo => photo.BatchName,
        ["TITLE"] = photo => photo.Title,
        ["DESCRIPTION"] = photo => photo.Description,
        ["KEYWORDS"] = photo => photo.Keywords,
        ["STAMP"] = photo => photo.Backprint
    };

    private sealed record Part(string Text, Func<ExportPhoto, string>? Value = null, int Width = 0);
    private readonly Part[] _parts;

    private ExportFileNameTemplate(string text, Part[] parts, bool usesBatch, bool usesUndatedFallback)
    {
        Text = text;
        _parts = parts;
        UsesBatch = usesBatch;
        UsesUndatedFallback = usesUndatedFallback;
        HasNumber = parts.Any(part => part.Width > 0);
    }

    internal static ExportFileNameTemplate Default { get; } = new(DefaultText,
        [new("", Values["DATE"]), new("_"), new("", Width: 4)], usesBatch: false, usesUndatedFallback: true);

    public string Text { get; }
    public static string UndatedText => L.Text(LegacyUndatedText);
    public bool UsesBatch { get; }
    public bool UsesUndatedFallback { get; }
    public bool HasNumber { get; }
    public bool IsDefault => Text.Equals(DefaultText, StringComparison.OrdinalIgnoreCase);

    public static bool TryParse(string? source, [NotNullWhen(true)] out ExportFileNameTemplate? template, out string error)
    {
        template = null;
        error = "";
        string text = source?.Trim() ?? "";
        if (text.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || text.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            text = text[..text.LastIndexOf('.')].TrimEnd();
        if (text.Length == 0)
        {
            error = L.Text("Gib eine Dateinamenvorlage ein.");
            return false;
        }
        var parts = new List<Part>();
        bool usesBatch = false;
        bool usesUndatedFallback = false;
        int position = 0;
        foreach (Match match in Markers.Matches(text))
        {
            if (match.Index > position) parts.Add(new Part(text[position..match.Index]));
            position = match.Index + match.Length;
            if (match.Value is "{{" or "}}")
            {
                parts.Add(new Part(match.Value[..1]));
                continue;
            }
            if (!match.Groups[1].Success)
            {
                error = L.Text("Schweifklammern müssen paarweise um eine Variable stehen.");
                return false;
            }
            string variable = match.Groups[1].Value;
            if (Values.TryGetValue(variable, out var value))
            {
                usesBatch |= variable.Equals("BATCH", StringComparison.OrdinalIgnoreCase);
                usesUndatedFallback |= variable.Equals("DATE", StringComparison.OrdinalIgnoreCase);
                parts.Add(new Part("", value));
            }
            else if (variable.Equals("N", StringComparison.OrdinalIgnoreCase)) parts.Add(new Part("", Width: 4));
            else if (variable.StartsWith("N:", StringComparison.OrdinalIgnoreCase) && variable.Length is >= 3 and <= 10 &&
                variable.AsSpan(2).IndexOfAnyExcept('0') < 0) parts.Add(new Part("", Width: variable.Length - 2));
            else
            {
                error = L.Format("Unbekannte Variable · {0}", match.Value);
                return false;
            }
        }
        if (position < text.Length) parts.Add(new Part(text[position..]));
        template = new ExportFileNameTemplate(text, parts.ToArray(), usesBatch, usesUndatedFallback);
        return true;
    }

    public string FileName(ExportPhoto photo, long number)
    {
        string stem = string.Concat(_parts.Select(part => part.Width > 0
            ? number.ToString("D" + part.Width, CultureInfo.InvariantCulture)
            : part.Value is { } value ? value(photo) : part.Text));
        stem = InvalidCharacters.Replace(stem, "_").Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(stem)) stem = L.Text("Foto");
        if (DeviceName.IsMatch(stem)) stem = "_" + stem;
        return stem.Length > MaxStemLength && HasNumber
            ? WithSuffix(stem + ".jpg", number)
            : Shorten(stem, MaxStemLength) + ".jpg";
    }

    public string Reserve(ExportPhoto photo, ISet<string> names, ref long number)
    {
        string name = FileName(photo, number);
        if (HasNumber)
        {
            while (!names.Add(name)) name = FileName(photo, checked(++number));
            number = checked(number + 1);
            return name;
        }
        long suffix = 1;
        string candidate = name;
        while (!names.Add(candidate)) candidate = WithSuffix(name, suffix++);
        return candidate;
    }

    public static string WithSuffix(string fileName, long number)
    {
        string suffix = "_" + number.ToString("D4", CultureInfo.InvariantCulture);
        return Shorten(Path.GetFileNameWithoutExtension(fileName), MaxStemLength - suffix.Length) + suffix + ".jpg";
    }

    private static string Shorten(string stem, int limit)
    {
        if (stem.Length <= limit) return stem;
        int end = char.IsHighSurrogate(stem[limit - 1]) ? limit - 1 : limit;
        return stem[..end].TrimEnd('.', ' ');
    }

    private static string Number(int? number, string? format = null) => number?.ToString(format, CultureInfo.InvariantCulture) ?? "";
    private static string JoinDate(string separator, params string[] parts) => string.Join(separator, parts.Where(part => part.Length != 0));
}
