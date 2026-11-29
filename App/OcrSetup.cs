using System.Windows;
using System.Windows.Controls;

namespace PhotoScan;

internal static class OcrSetup
{
    public static async Task<int> RunAsync(string mode)
    {
        await using var service = new OllamaService();
        using var stop = new CancellationTokenSource();
        Window? window = null;
        bool finish = false;
        try
        {
            if (mode == "--check-ollama") return await service.IsAvailableAsync(stop.Token) ? 0 : 1;
            if (await service.IsModelAvailableAsync(stop.Token)) return 0;

            IProgress<string>? progress = null;
            if (mode == "--prepare-ocr")
            {
                var panel = new StackPanel { Margin = new Thickness(18) };
                var description = new TextBlock
                {
                    Text = L.Text("Die Texterkennung lädt das lokale Modell. Du kannst den Download später im Programm fortsetzen."),
                    TextWrapping = TextWrapping.Wrap
                };
                var bar = new ProgressBar { IsIndeterminate = true, Height = 8, Margin = new Thickness(0, 15, 0, 5) };
                var status = new TextBlock { Text = L.Text("Ollama startet …"), TextWrapping = TextWrapping.Wrap };
                var cancel = new Button { Content = L.Text("Abbrechen"), HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 13, 0, 0) };
                cancel.Click += (_, _) => { cancel.IsEnabled = false; stop.Cancel(); };
                panel.Children.Add(description);
                panel.Children.Add(bar);
                panel.Children.Add(status);
                panel.Children.Add(cancel);
                window = new Window
                {
                    Title = L.Text("Texterkennung einrichten"), Content = panel, Width = 465, SizeToContent = SizeToContent.Height,
                    ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen
                };
                window.Closing += (_, e) => { if (!finish) { e.Cancel = true; stop.Cancel(); } };
                window.Show();
                progress = new Progress<string>(message => status.Text = L.Display(message));
            }

            await service.PrepareAsync(progress, stop.Token);
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 2; }
        catch (Exception error) { Debug.WriteLine(error); return 1; }
        finally
        {
            finish = true;
            window?.Close();
        }
    }
}
