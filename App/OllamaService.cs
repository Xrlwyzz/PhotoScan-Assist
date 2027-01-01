using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace PhotoScan;

internal readonly record struct Transcription(string Text, double? MeanLogProbability);

internal sealed class OllamaService : IAsyncDisposable
{
    public const string Model = "glm-ocr:q8_0";
    private readonly HttpClient _client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:11434/"), Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly SemaphoreSlim _request = new(1);
    private Process? _server;
    private bool _ready, _initiallyLoaded, _usedModel;

    public async Task<Transcription> TranscribeAsync(byte[] image, IProgress<string>? progress, CancellationToken cancellation,
        bool includeConfidence = false)
    {
        await _request.WaitAsync(cancellation);
        try
        {
            await PrepareAsync(progress, cancellation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var request = new
            {
                model = Model,
                messages = new[] { new { role = "user", content = "Text Recognition:", images = new[] { Convert.ToBase64String(image) } } },
                stream = false,
                logprobs = includeConfidence,
                keep_alive = -1,
                options = new { temperature = 0, num_ctx = 4096, num_predict = 100 }
            };
            _usedModel = true;
            using var response = await _client.PostAsJsonAsync("api/chat", request, deadline.Token);
            await EnsureSuccessAsync(response, deadline.Token);
            using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token),
                cancellationToken: deadline.Token);
            var payload = result.RootElement;
            string text = payload.GetProperty("message").GetProperty("content").GetString() ?? "";
            return new Transcription(text, includeConfidence ? MeanLogProbability(payload) : null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            _ready = false;
            throw new TimeoutException("Ollama hat bei der Texterkennung nicht rechtzeitig geantwortet.");
        }
        catch (HttpRequestException)
        {
            _ready = false;
            throw;
        }
        finally { _request.Release(); }
    }

    private static double? MeanLogProbability(JsonElement payload)
    {
        if (!payload.TryGetProperty("logprobs", out var tokens) || tokens.ValueKind != JsonValueKind.Array) return null;
        double sum = 0;
        int count = 0;
        foreach (var token in tokens.EnumerateArray())
        {
            if (string.IsNullOrWhiteSpace(token.GetProperty("token").GetString())) continue;
            sum += token.GetProperty("logprob").GetDouble();
            count++;
        }
        return count > 0 && double.IsFinite(sum) ? sum / count : null;
    }

    internal async Task<bool> IsAvailableAsync(CancellationToken cancellation) =>
        LocateExecutable() is not null || await PingAsync(cancellation);

    internal async Task<bool> IsModelAvailableAsync(CancellationToken cancellation) =>
        await PingAsync(cancellation) && await ContainsModelAsync("api/tags", cancellation);

    internal async Task PrepareAsync(IProgress<string>? progress, CancellationToken cancellation)
    {
        if (_ready) return;
        if (!await PingAsync(cancellation))
        {
            string? executable = LocateExecutable();
            if (executable is null) throw new InvalidOperationException("Ollama ist nicht erreichbar. Starte Ollama oder installiere die Windows-Version.");
            var start = new ProcessStartInfo(executable, "serve")
            {
                CreateNoWindow = true, UseShellExecute = false
            };
            start.Environment["OLLAMA_HOST"] = "127.0.0.1:11434";
            start.Environment["OLLAMA_NO_CLOUD"] = "1";
            if (_server is { HasExited: true }) { _server.Dispose(); _server = null; }
            _server ??= Process.Start(start);
            progress?.Report("Ollama startet …");
            for (int i = 0; i < 20; i++)
            {
                if (await PingAsync(cancellation)) break;
                if (i == 19) throw new IOException("Der lokale Ollama-Dienst konnte nicht gestartet werden.");
                await Task.Delay(500, cancellation);
            }
            if (_server is { HasExited: true }) { _server.Dispose(); _server = null; }
        }

        if (!_usedModel) _initiallyLoaded = await ContainsModelAsync("api/ps", cancellation);
        if (!await ContainsModelAsync("api/tags", cancellation))
        {
            progress?.Report("GLM-OCR lädt erstmals herunter …");
            using var download = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            download.CancelAfter(TimeSpan.FromMinutes(30));
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/pull")
            {
                Content = JsonContent.Create(new { model = Model, stream = true })
            };
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, download.Token);
            await EnsureSuccessAsync(response, download.Token);
            using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(download.Token));
            string? line;
            while ((line = await stream.ReadLineAsync(download.Token)) is not null)
            {
                using var status = JsonDocument.Parse(line);
                var element = status.RootElement;
                if (element.TryGetProperty("error", out var error)) throw new IOException(error.GetString());
                if (element.TryGetProperty("total", out var total) && total.GetInt64() > 0 &&
                    element.TryGetProperty("completed", out var completed))
                    progress?.Report($"GLM-OCR lädt · {completed.GetInt64() / (double)total.GetInt64():P0} des aktuellen Teils");
            }
            if (!await ContainsModelAsync("api/tags", cancellation))
                throw new IOException("Der Download von GLM-OCR ist unvollständig.");
        }
        _ready = true;
    }

    private async Task<bool> ContainsModelAsync(string endpoint, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await _client.GetAsync(endpoint, deadline.Token);
        await EnsureSuccessAsync(response, deadline.Token);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
        return document.RootElement.GetProperty("models").EnumerateArray().Any(element =>
            element.TryGetProperty("name", out var name) && string.Equals(name.GetString(), Model, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> PingAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1200));
        try
        {
            using var response = await _client.GetAsync("api/version", deadline.Token);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.IsSuccessStatusCode) return;
        string content = await response.Content.ReadAsStringAsync(cancellation);
        throw new HttpRequestException($"Ollama ({(int)response.StatusCode}): {content}");
    }

    private static string? LocateExecutable()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string standard = Path.Combine(local, "Programs", "Ollama", "ollama.exe");
        if (File.Exists(standard)) return standard;
        string? configured = ProfilePaths.OllamaExecutable;
        if (File.Exists(configured)) return configured;
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string path = Path.Combine(folder.Trim('"'), "ollama.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_usedModel && !_initiallyLoaded && _server is null)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var response = await _client.PostAsJsonAsync("api/generate", new { model = Model, keep_alive = 0 }, deadline.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException) { }
        }
        if (_server is not null)
        {
            try { if (!_server.HasExited) _server.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            _server.Dispose();
        }
        _client.Dispose();
        _request.Dispose();
    }
}
