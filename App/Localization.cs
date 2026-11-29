using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Markup;

namespace PhotoScan;

internal static class L
{
    internal static readonly string[] Languages = ["system", "de", "en", "fr", "es", "ru"];

    private static readonly Dictionary<string, string[]> Strings = Load();
    private static readonly (string Key, Regex Pattern, int[] Positions)[] Templates = Strings.Keys.Where(key => key.Contains("{0}", StringComparison.Ordinal))
        .OrderByDescending(key => key.Length)
        .Select(key =>
        {
            var parts = Regex.Split(key, @"(\{\d+\})");
            var positions = parts.Where((_, index) => index % 2 == 1).Select(part => int.Parse(part[1..^1], CultureInfo.InvariantCulture)).ToArray();
            string pattern = string.Concat(parts.Select((part, index) => index % 2 == 0 ? Regex.Escape(part) : "(.*?)"));
            return (key, new Regex("\\A" + pattern + "\\z", RegexOptions.Singleline | RegexOptions.CultureInvariant), positions);
        }).ToArray();

    private static int _language;
    internal static event EventHandler? Changed;

    internal static void Select(string? code)
    {
        if (string.IsNullOrEmpty(code) || code == "system") code = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        int index = Array.IndexOf(Languages, code);
        int next = index >= 1 ? index : 2;
        if (_language == next) return;
        _language = next;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static string Text(string source)
    {
        if (_language is 0 or 1) return source;
        if (Strings.TryGetValue(source, out var words)) return Translate(words);
        return source;
    }

    public static string Format(string source, params object[] values) => string.Format(CultureInfo.CurrentCulture, Text(source), values);
    public static string Combine(params string[] parts) => string.Join('\u001f', parts.Where(part => part.Length != 0));

    // Scanner and recognition work can finish after a language change. Keep their messages
    // in the workspace language-neutral by translating the original text at display time.
    public static string Display(string source)
    {
        if (source.Contains('\u001f')) return string.Join(" · ", source.Split('\u001f').Select(Display));
        if (_language is 0 or 1 || source.Length == 0) return source;
        if (Strings.TryGetValue(source, out var words)) return Translate(words);
        foreach (var (key, pattern, positions) in Templates)
        {
            var match = pattern.Match(source);
            if (!match.Success) continue;
            var values = new object[positions.Max() + 1];
            for (int i = 0; i < positions.Length; i++) values[positions[i]] = match.Groups[i + 1].Value;
            switch (key)
            {
                case "Rückgängig · {0}":
                case "Wiederholt · {0}":
                case "{0} zu „{1}“ hinzugefügt.":
                case "Prüfen · {0}":
                case "TWAIN-Gerätesuche fehlgeschlagen · {0}":
                case "Scanner-Einstellungen konnten nicht gespeichert werden · {0}":
                case "Arbeitsstand konnte nicht gesichert werden · {0}":
                case "Vorschau · {0}":
                    values[0] = Display((string)values[0]);
                    break;
                case "Fehler · {0} · {1}":
                    values[1] = Display((string)values[1]);
                    break;
                case "Zurückgestellt · {0} · {1}":
                    values[1] = Text((string)values[1]);
                    break;
            }
            return Format(key, values);
        }
        return source;
    }

    private static string Translate(string[] words)
    {
        string translation = words[_language - 1];
        return string.IsNullOrWhiteSpace(translation) ? words[1] : translation;
    }

    private static Dictionary<string, string[]> Load()
    {
        using var stream = typeof(L).Assembly.GetManifestResourceStream("PhotoScan.Translations.txt")
            ?? throw new InvalidOperationException("Missing translations.");
        using var reader = new StreamReader(stream);
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
            var words = line.Split('|');
            if (words.Length != 5 || string.IsNullOrWhiteSpace(words[0]) || string.IsNullOrWhiteSpace(words[1]))
                throw new InvalidDataException("Missing translation key or English fallback: " + words[0]);
            result.Add(words[0], words);
        }
        return result;
    }
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        return new Binding(nameof(Translation.Value)) { Source = new Translation(text), Mode = BindingMode.OneWay }
            .ProvideValue(serviceProvider);
    }

    private sealed class Translation : Notify
    {
        private readonly string _text;
        public string Value => L.Text(_text);

        public Translation(string text)
        {
            _text = text;
            L.Changed += (_, _) => Raise(nameof(Value));
        }
    }
}
