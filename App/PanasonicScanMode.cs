namespace FotoStapel;

internal static class PanasonicScanMode
{
    public static ScanMode? Read(ScannerChoice scanner, DateTime scanStartedUtc)
    {
        if (!scanner.Label.Contains("Panasonic", StringComparison.OrdinalIgnoreCase) ||
            (!scanner.Label.Contains("S1058Y", StringComparison.OrdinalIgnoreCase) &&
             !scanner.Label.Contains("S1028Y", StringComparison.OrdinalIgnoreCase))) return null;

        // This driver stores its temporary settings alongside the TWAIN data source.
        // Only use a snapshot written during this scan. A saved profile can describe an earlier run.
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "twain_32", "Panass32", "PANA_S1058.INI");
        try
        {
            DateTime written = File.GetLastWriteTimeUtc(path);
            if (written < scanStartedUtc) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var text = new StreamReader(file);
            var mode = ReadConfiguration(text);
            return File.GetLastWriteTimeUtc(path) == written ? mode : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ScanMode? ReadConfiguration(TextReader text)
    {
        string section = "", scanner = "", saveTemporary = "", side = "";
        while (text.ReadLine() is string line)
        {
            line = line.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].ToUpperInvariant();
                continue;
            }
            int equals = line.IndexOf('=');
            if (equals < 0) continue;
            string key = line[..equals].Trim().ToUpperInvariant();
            string value = line[(equals + 1)..].Trim().ToUpperInvariant();
            switch (section, key)
            {
                case ("INIFILE", "SCANNER"): scanner = value; break;
                case ("LISTINF", "TEMPORARY SAVE ENABLE"): saveTemporary = value; break;
                case ("SETTING 0", "SIDE"): side = value; break;
            }
        }

        if (scanner is not ("KV-S1058Y" or "KV-S1028Y") || saveTemporary != "1") return null;
        return side switch { "DUPLEX" => ScanMode.Duplex, "SIMPLEX" => ScanMode.Simplex, _ => null };
    }
}
