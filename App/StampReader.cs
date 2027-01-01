using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace PhotoScan;

internal sealed class StampReader(OllamaService ollama)
{
    private sealed record Candidate(int Angle, Rectangle Region, double Score);
    private sealed record Payload(BitmapSource Original, byte[] Image, StampRegion Region);

    public async Task<StampResult> ReadAsync(string path, int pivot, IProgress<string>? progress, CancellationToken cancellation)
    {
        using var back = BitmapTools.Load(path, out _);
        var regular = KnownCandidates(back);
        StampResult? fallback = null;
        foreach (var candidate in regular)
        {
            cancellation.ThrowIfCancellationRequested();
            var image = MakePayload(back, candidate, pointMatrix: true);
            var (result, _) = await ReadPayloadAsync(image, pivot, progress, cancellation).ConfigureAwait(false);
            if (result.Date is not null || result.Conflicting) return result;
            fallback ??= result;
        }

        StampResult? bandPreview = null;
        foreach (var candidate in FindBands(back).Take(8))
        {
            cancellation.ThrowIfCancellationRequested();
            var image = MakePayload(back, candidate, pointMatrix: true);
            var (result, _) = await ReadPayloadAsync(image, pivot, progress, cancellation).ConfigureAwait(false);
            if (result.Date is not null || result.Conflicting) return result;
            var natural = MakePayload(back, candidate, pointMatrix: false);
            var (naturalResult, confidence) = await ReadPayloadAsync(natural, pivot, progress, cancellation,
                allowYearOnly: true, includeConfidence: true).ConfigureAwait(false);
            if (naturalResult.Date is not null)
            {
                if (confidence is null) return naturalResult;
                var opposite = MakePayload(back, Opposite(back.Size, candidate), pointMatrix: false);
                var (oppositeResult, oppositeConfidence) = await ReadPayloadAsync(opposite, pivot, progress, cancellation,
                    allowYearOnly: true, includeConfidence: true).ConfigureAwait(false);
                return oppositeResult.Date == naturalResult.Date && oppositeConfidence > confidence ? oppositeResult : naturalResult;
            }
            if (naturalResult.Conflicting) return naturalResult;
            fallback ??= naturalResult;
            if (natural.Original.PixelWidth >= 1.5 * natural.Original.PixelHeight) bandPreview ??= naturalResult;
        }

        return bandPreview ?? fallback ?? new StampResult(null, "", null);
    }

    public async Task<StampResult> ReadSelectionAsync(string path, int angle, RectangleF normalized, int pivot,
        IProgress<string>? progress, CancellationToken cancellation)
    {
        using var original = BitmapTools.Load(path, out _);
        using var view = (Bitmap)original.Clone();
        BitmapTools.Rotate(view, angle);
        var region = Rectangle.Round(new RectangleF(normalized.X * view.Width, normalized.Y * view.Height,
            normalized.Width * view.Width, normalized.Height * view.Height));
        region.Intersect(new Rectangle(Point.Empty, view.Size));
        if (region.Width < 6 || region.Height < 6) throw new ArgumentException("Bitte einen größeren Ausschnitt markieren.");
        var candidate = new Candidate(angle, region, 1);
        var dot = MakePayload(original, candidate, pointMatrix: true);
        var (result, _) = await ReadPayloadAsync(dot, pivot, progress, cancellation).ConfigureAwait(false);
        if (result.Date is not null || result.Conflicting) return result;
        var (natural, _) = await ReadPayloadAsync(MakePayload(original, candidate, pointMatrix: false),
            pivot, progress, cancellation, allowYearOnly: true).ConfigureAwait(false);
        return natural;
    }

    private async Task<(StampResult Result, double? Confidence)> ReadPayloadAsync(Payload image, int pivot,
        IProgress<string>? progress, CancellationToken cancellation, bool allowYearOnly = false, bool includeConfidence = false)
    {
        var transcription = await ollama.TranscribeAsync(image.Image, progress, cancellation, includeConfidence).ConfigureAwait(false);
        var dates = StampDates.Extract(transcription.Text, pivot, allowYearOnly);
        if (dates.Count == 1)
            return (new StampResult(dates[0].Date, dates[0].Printed, image.Original, Region: image.Region), transcription.MeanLogProbability);
        bool ambiguous = dates.Count > 1;
        return (new StampResult(null, ambiguous ? string.Join(" / ", dates.Select(date => date.Printed)) : "",
            image.Original, ambiguous, image.Region), null);
    }

    private static Candidate Opposite(Size original, Candidate candidate)
    {
        var size = candidate.Angle % 180 == 0 ? original : new Size(original.Height, original.Width);
        var region = candidate.Region;
        return candidate with { Angle = (candidate.Angle + 180) % 360,
            Region = new Rectangle(size.Width - region.Right, size.Height - region.Bottom, region.Width, region.Height) };
    }

    private static IEnumerable<Candidate> KnownCandidates(Bitmap original)
    {
        var candidates = new List<Candidate>();
        foreach (int angle in new[] { 0, 180 })
        {
            using var local = (Bitmap)original.Clone();
            BitmapTools.Rotate(local, angle);
            var region = new Rectangle(0, (int)(local.Height * 0.125), (int)(local.Width * 0.44), (int)(local.Height * 0.14));
            using var down = BitmapTools.Resize(local, new Size(330, 70), region);
            double score = Gray(down).Sum(value => Math.Max(0, 225 - value));
            if (score > 35) candidates.Add(new Candidate(angle, region, score));
        }
        return candidates.OrderByDescending(candidate => candidate.Score);
    }

    private static IEnumerable<Candidate> FindBands(Bitmap original)
    {
        var candidates = new List<Candidate>();
        foreach (int angle in new[] { 0, 180, 90, 270 })
        {
            using var local = (Bitmap)original.Clone();
            BitmapTools.Rotate(local, angle);
            double scale = Math.Min(1d, 920d / Math.Max(local.Width, local.Height));
            using var small = BitmapTools.Resize(local, new Size(Math.Max(1, (int)(local.Width * scale)),
                Math.Max(1, (int)(local.Height * scale))));
            byte[] gray = Gray(small);
            int w = small.Width, h = small.Height;
            var points = new List<int>[h];
            for (int y = 10; y < h - 10; y++)
            {
                var line = new List<int>();
                for (int x = 8; x < w - 8; x++)
                {
                    int p = y * w + x;
                    int localWhite = Math.Max(gray[p - 6 * w], gray[p + 6 * w]);
                    if (gray[p] <= 224 && localWhite - gray[p] >= 13) line.Add(x);
                }
                points[y] = line;
            }

            var rows = Enumerable.Range(10, Math.Max(0, h - 20)).Where(y => points[y].Count >= 3).ToArray();
            for (int index = 0; index < rows.Length;)
            {
                int first = index++;
                while (index < rows.Length && rows[index] - rows[index - 1] <= 8) index++;
                int top = rows[first], bottom = rows[index - 1] + 1;
                if (bottom - top < 5 || bottom - top > h * 0.18) continue;
                var xPoints = rows[first..index].SelectMany(y => points[y]).Order().ToArray();
                int left = xPoints[xPoints.Length / 50], right = xPoints[xPoints.Length - 1 - xPoints.Length / 50] + 1;
                if (right - left < 17) continue;
                double score = Math.Sqrt(xPoints.Length) * Math.Min(3.5, (right - left) / (double)(bottom - top));
                var region = Rectangle.FromLTRB(
                    Math.Max(0, (int)((left - 10) / scale)), Math.Max(0, (int)((top - 7) / scale)),
                    Math.Min(local.Width, (int)((right + 10) / scale)), Math.Min(local.Height, (int)((bottom + 7) / scale)));
                candidates.Add(new Candidate(angle, region, score));
            }
        }
        return candidates.OrderByDescending(candidate => candidate.Score);
    }

    private static Payload MakePayload(Bitmap original, Candidate candidate, bool pointMatrix)
    {
        using var oriented = (Bitmap)original.Clone();
        BitmapTools.Rotate(oriented, candidate.Angle);
        using var crop = BitmapTools.Resize(oriented, candidate.Region.Size, candidate.Region);
        double previewScale = Math.Min(1d, 760d / Math.Max(crop.Width, crop.Height));
        using var preview = BitmapTools.Resize(crop, new Size(Math.Max(1, (int)(crop.Width * previewScale)),
            Math.Max(1, (int)(crop.Height * previewScale))));
        BitmapSource originalPreview = BitmapTools.Render(preview);
        if (pointMatrix)
        {
            byte[] gray = Gray(crop);
            for (int i = 0; i < gray.Length; i++)
                gray[i] = (byte)(255 - Math.Clamp((gray[i] - 127) * 255 / 119, 0, 255));
            double factor = Math.Max(oriented.Width, oriented.Height) / 3500d;
            int x = Math.Clamp((int)Math.Round(5 * factor), 1, 11);
            int y = Math.Clamp((int)Math.Round(10 * factor), 2, 22);
            gray = Filter(gray, crop.Width, crop.Height, x, horizontal: true, maximum: true);
            gray = Filter(gray, crop.Width, crop.Height, y, horizontal: false, maximum: true);
            gray = Filter(gray, crop.Width, crop.Height, x, horizontal: true, maximum: false);
            gray = Filter(gray, crop.Width, crop.Height, y, horizontal: false, maximum: false);
            WriteInk(crop, gray);
        }
        int width = Math.Clamp(crop.Width, 320, 1200);
        int height = Math.Clamp((int)Math.Round(crop.Height * width / (double)crop.Width * (pointMatrix ? 0.69 : 1)), 80, 700);
        using var resized = BitmapTools.Resize(crop, new Size(width, height));
        using var stream = new MemoryStream();
        resized.Save(stream, ImageFormat.Png);
        var region = candidate.Region;
        return new Payload(originalPreview, stream.ToArray(), new StampRegion(candidate.Angle,
            new ImageRegion(region.X / (double)oriented.Width, region.Y / (double)oriented.Height,
                region.Width / (double)oriented.Width, region.Height / (double)oriented.Height)));
    }

    private static byte[] Gray(Bitmap bitmap)
    {
        var color = BitmapTools.ReadBgr(bitmap);
        var result = new byte[color.Length / 3];
        for (int i = 0; i < result.Length; i++)
            result[i] = Math.Max(color[3 * i], Math.Max(color[3 * i + 1], color[3 * i + 2]));
        return result;
    }

    private static byte[] Filter(byte[] image, int width, int height, int radius, bool horizontal, bool maximum)
    {
        var result = new byte[image.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int a = horizontal ? x : y;
                int bound = horizontal ? width : height;
                int start = Math.Max(0, a - radius), end = Math.Min(bound - 1, a + radius);
                int step = horizontal ? 1 : width;
                int baseIndex = horizontal ? y * width : x;
                byte value = image[baseIndex + step * start];
                for (int i = start + 1; i <= end; i++)
                {
                    byte other = image[baseIndex + step * i];
                    value = maximum ? Math.Max(value, other) : Math.Min(value, other);
                }
                result[y * width + x] = value;
            }
        }
        return result;
    }

    private static void WriteInk(Bitmap crop, byte[] ink)
    {
        var view = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[crop.Width * 3];
            for (int y = 0; y < crop.Height; y++)
            {
                for (int x = 0; x < crop.Width; x++)
                    row[3 * x] = row[3 * x + 1] = row[3 * x + 2] = (byte)(255 - ink[y * crop.Width + x]);
                Marshal.Copy(row, 0, IntPtr.Add(view.Scan0, y * view.Stride), row.Length);
            }
        }
        finally { crop.UnlockBits(view); }
    }
}

internal static class StampDates
{
    private static readonly Regex PrintedDate = new(
        @"(?<![\d.])(?:(?<iso>1[89]\d{2}|20\d{2})\s*(?<isep>[-/.])\s*(?<im>\d{1,2})(?:\s*\k<isep>\s*(?<id>\d{1,2}))?|(?:(?<d>\d{1,2})\s*(?<sep>[./-])\s*)?(?<m>\d{1,2})\s*(?(sep)\k<sep>|[./-])\s*(?<y>\d{4}|\d{2}))(?![\d.])",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<(PhotoDate Date, string Printed)> Extract(string text, int pivot, bool allowYearOnly)
    {
        var found = new Dictionary<PhotoDate, string>();
        foreach (Match match in PrintedDate.Matches(text))
        {
            bool iso = match.Groups["iso"].Success;
            int year = Number(match, iso ? "iso" : "y");
            int month = Number(match, iso ? "im" : "m");
            int day = Number(match, iso ? "id" : "d");
            if (year < 100) year += year <= pivot ? 2000 : 1900;
            if (year is < 1800 || year > DateTime.Today.Year + 1 || month is < 1 or > 12 ||
                day > DateTime.DaysInMonth(year, month)) continue;
            var date = new PhotoDate(year, month, day == 0 ? null : day);
            found.TryAdd(date, Regex.Replace(match.Value, @"\s+", ""));
        }

        string trimmed = text.Trim();
        if (allowYearOnly && found.Count == 0 && trimmed.Length == 4 &&
            int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int isolatedYear) &&
            isolatedYear >= 1800 && isolatedYear <= DateTime.Today.Year + 1)
            found.Add(new PhotoDate(isolatedYear, null, null), trimmed);

        return found.Select(item => (item.Key, item.Value)).ToArray();
    }

    private static int Number(Match match, string group) =>
        int.TryParse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;
}
