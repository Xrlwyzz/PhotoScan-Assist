using System.Windows;

namespace PhotoScan;

public partial class MainWindow
{
    private Task ImportAsync(string path, bool recursive, ImportMode mode) =>
        ImportPathsAsync([path], [], recursive, mode, null, null);

    private void ExternalImportDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        e.Handled = true;
        e.Effects = _operation is null && !_closing && e.AllowedEffects.HasFlag(DragDropEffects.Copy)
            ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void ExternalImportDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (_operation is not null || _closing || !e.AllowedEffects.HasFlag(DragDropEffects.Copy) ||
            e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] paths) return;

        var unique = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] folders = unique.Where(Directory.Exists).ToArray();
        string[] files = unique.Where(path => Imports.IsSupportedImage(path) && File.Exists(path)).ToArray();
        var target = ActiveBatch;
        string? newName = null;
        if (files.Length > 0 && target is null)
        {
            string directory = Path.GetDirectoryName(files[0]) ?? "";
            string suggested = directory.Length == 0 ? L.Text("Neuer Stapel") : new DirectoryInfo(directory).Name;
            newName = Dialogs.Text(this, "Dateien importieren", "Name des neuen Stapels", suggested, name => name.Length > 0,
                prompt: "Es ist kein Stapel ausgewählt. Sollen die Dateien in einen neuen Stapel importiert werden?",
                accept: "Stapel anlegen und importieren");
            if (newName is null) files = [];
        }
        if (folders.Length == 0 && files.Length == 0)
        {
            if (!paths.Any(Imports.IsSupportedImage)) SetStatus("Keine unterstützten Bilddateien gefunden.");
            return;
        }

        e.Effects = DragDropEffects.Copy;
        await ImportPathsAsync(folders, files, false, ImportMode.Auto, target, newName);
    }

    private async Task ImportPathsAsync(string[] folders, string[] files, bool recursive, ImportMode mode, Batch? target, string? newName)
    {
        await RunOperationAsync("Bildordner wird geprüft …", async token =>
        {
            var (folderBatches, photos) = await Task.Run(() =>
            {
                var batches = folders.SelectMany(folder => Imports.Read(folder, recursive, mode, token)).ToArray();
                var filePhotos = files.GroupBy(file => Path.GetDirectoryName(file), StringComparer.OrdinalIgnoreCase).SelectMany(group =>
                {
                    token.ThrowIfCancellationRequested();
                    return Imports.ReadFiles(group, ImportMode.Auto).Photos;
                }).ToArray();
                return (batches, filePhotos);
            }, token);

            Batch? first = null;
            foreach (var group in folderBatches)
            {
                var stack = AddBatch(group.Name);
                first ??= stack;
                AddPhotos(stack, group.Photos, imported: true);
            }
            if (photos.Length > 0)
            {
                target ??= AddBatch(newName!);
                AddPhotos(target, photos, imported: true);
                first = target;
            }
            if (first is not null) BatchList.SelectedItem = first;
            int count = folderBatches.Sum(group => group.Photos.Count) + photos.Length;
            int pairs = folderBatches.Sum(group => group.Photos.Count(photo => photo.HasBack)) + photos.Count(photo => photo.HasBack);
            SetStatus(count == 0 ? "Keine unterstützten Bilddateien gefunden." :
                $"{count} Fotos importiert · {pairs} mit Rückseite.");
        });
    }
}
