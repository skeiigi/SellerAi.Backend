using System.Diagnostics;

sealed class OllamaService(ILogger<OllamaService> log) : IHostedService
{
    private Process? owned;

    public async Task StartAsync(CancellationToken cancellation)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };
        try
        {
            using var response = await client.GetAsync("http://127.0.0.1:11434/api/version", cancellation);
            return;
        }
        catch (HttpRequestException) { }
        catch (TaskCanceledException) when (!cancellation.IsCancellationRequested) { return; }

        var executable = File.Exists("/opt/homebrew/bin/ollama") ? "/opt/homebrew/bin/ollama" : "ollama";
        var start = new ProcessStartInfo(executable, "serve") { UseShellExecute = false };
        start.Environment["OLLAMA_HOST"] = "127.0.0.1:11434";
        start.Environment["OLLAMA_NO_CLOUD"] = "1";
        try
        {
            owned = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            log.LogWarning(error, "Не удалось запустить Ollama. Доступен встроенный советник.");
        }
    }

    public Task StopAsync(CancellationToken cancellation)
    {
        if (owned is not null)
        {
            try { if (!owned.HasExited) owned.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            finally { owned.Dispose(); }
        }
        return Task.CompletedTask;
    }
}
