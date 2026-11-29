using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStapel;

public partial class MainWindow
{
    private (ScrollViewer View, Point Origin, double Horizontal, double Vertical)? _pan;
    private readonly SemaphoreSlim _previewRenderer = new(1);

    private void PreviewModeClick(object sender, RoutedEventArgs e)
    {
        if (CompareButton.IsChecked == true) _backShown = false;
        LoadPreview();
    }

    private async void LoadPreview()
    {
        int version = ++_previewVersion;
        Photo? photo = ActivePhoto;
        PreviewImage.Source = CompareImage.Source = null;
        bool compare = CompareButton.IsChecked == true && photo?.HasBack == true;
        bool zoom = ZoomButton.IsChecked == true;
        bool back = _backShown && photo?.HasBack == true;
        CompareColumn.Width = compare ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ComparePanel.Visibility = compare ? Visibility.Visible : Visibility.Collapsed;
        FrontSideLabel.Visibility = compare ? Visibility.Visible : Visibility.Collapsed;
        EmptyPreview.Visibility = photo is null ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreviewLabels();
        RefreshOverlay();
        if (photo is null) return;
        string path = back ? photo.Back! : photo.Front;
        string? alternate = compare ? photo.Back : null;
        int angle = back ? 0 : photo.Turn, pixels = zoom ? 0 : 1900;
        ImageCorrections? corrections = back ? null : photo.Corrections;
        await _previewRenderer.WaitAsync();
        try
        {
            if (version != _previewVersion || _closing) return;
            var preview = await Task.Run(() => BitmapTools.Preview(path, pixels, angle, corrections));
            if (version != _previewVersion || _closing) return;
            ShowImage(PreviewScroll, PreviewImage, preview, zoom);
            if (alternate is null) return;
            var reverse = await Task.Run(() => BitmapTools.Preview(alternate, pixels));
            if (version == _previewVersion && !_closing) ShowImage(CompareScroll, CompareImage, reverse, zoom);
        }
        catch (Exception error)
        {
            if (version == _previewVersion && !_closing)
            {
                photo.UpdateIssue(ReviewIssue.Source, !File.Exists(path) || alternate is not null && !File.Exists(alternate));
                SetStatus("Vorschau · " + error.GetBaseException().Message);
            }
        }
        finally { _previewRenderer.Release(); }
    }

    private void UpdatePreviewLabels()
    {
        var photo = ActivePhoto;
        bool back = _backShown && photo?.HasBack == true;
        bool compare = CompareButton.IsChecked == true && photo?.HasBack == true;
        PreviewTitle.Text = photo is null ? L.Text("Vorschau") : compare ? photo.Name :
            $"{L.Text(back ? "Rückseite" : "Vorderseite")} · {photo.Name}";
        SideButton.Content = L.Text(back ? "Vorderseite" : "Rückseite");
    }

    private static void ShowImage(ScrollViewer scroll, Image image, BitmapSource bitmap, bool zoom)
    {
        var dpi = VisualTreeHelper.GetDpi(image);
        image.Width = zoom ? bitmap.PixelWidth / dpi.DpiScaleX : double.NaN;
        image.Height = zoom ? bitmap.PixelHeight / dpi.DpiScaleY : double.NaN;
        image.Stretch = zoom ? Stretch.Fill : Stretch.Uniform;
        image.Cursor = zoom ? Cursors.Hand : Cursors.Arrow;
        scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility = zoom ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        image.Source = bitmap;
        scroll.ScrollToHome();
    }

    private void PanStart(object sender, MouseButtonEventArgs e)
    {
        if (ZoomButton.IsChecked != true || sender is not Image { Source: not null } image) return;
        var view = image == PreviewImage ? PreviewScroll : CompareScroll;
        if (image.CaptureMouse()) _pan = (view, e.GetPosition(view), view.HorizontalOffset, view.VerticalOffset);
        e.Handled = true;
    }

    private void PanMove(object sender, MouseEventArgs e)
    {
        if (_pan is not { } pan || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(pan.View) - pan.Origin;
        pan.View.ScrollToHorizontalOffset(pan.Horizontal - delta.X);
        pan.View.ScrollToVerticalOffset(pan.Vertical - delta.Y);
    }

    private void PanEnd(object sender, MouseButtonEventArgs e)
    {
        if (sender is Image image && image.IsMouseCaptured) image.ReleaseMouseCapture();
        _pan = null;
    }

    private void CropFrontClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || SelectedPhotos.Length != 1 || ActivePhoto is not { } photo) return;
        try
        {
            if (Dialogs.Crop(this, photo.Front, photo) is not { } selected) return;
            var region = selected.Region;
            EditPhotos("Vorderseite zugeschnitten", [photo], () =>
                photo.SetCorrections(photo.Corrections with { Crop = new ImageRegion(region.X, region.Y, region.Width, region.Height) }));
        }
        catch (Exception error) { Warn(error.GetBaseException().Message, "Vorderseite zuschneiden"); }
    }

    private void StraightenFrontClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || SelectedPhotos.Length != 1 || ActivePhoto is not { } photo) return;
        try
        {
            if (Dialogs.Straighten(this, photo) is not double angle) return;
            EditPhotos("Vorderseite gerade gerichtet", [photo], () => photo.SetCorrections(photo.Corrections with { Straighten = angle }));
        }
        catch (Exception error) { Warn(error.GetBaseException().Message, "Vorderseite gerade richten"); }
    }

    private void ResetFrontClick(object sender, RoutedEventArgs e)
    {
        if (_operation is null && SelectedPhotos.Length == 1 && ActivePhoto is { } photo)
            EditPhotos("Bildkorrektur zurückgesetzt", [photo], () => photo.SetCorrections(new ImageCorrections()));
    }
}
