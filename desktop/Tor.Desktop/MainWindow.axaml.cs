using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using TorManager.Desktop.Presentation;

namespace TorManager.Desktop;

public sealed partial class MainWindow : Window
{
    public MainWindow() => AvaloniaXamlLoader.Load(this);

    private async void OpenBuildsFolder(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not ShellViewModel { Library: { } library }) return;
        try
        {
            if (!await Launcher.LaunchDirectoryInfoAsync(new(library.DirectoryPath))) library.ReportFolderOpenFailure();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { library.ReportFolderOpenFailure(); }
    }

    private async void BrowseBuildArchive(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not ShellViewModel { Library: { } library }) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select a verified Tor build archive",
            FileTypeFilter = [new("Tor archives") { Patterns = ["*.zip", "*.tar.gz"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) library.InputPath = path;
    }
}
