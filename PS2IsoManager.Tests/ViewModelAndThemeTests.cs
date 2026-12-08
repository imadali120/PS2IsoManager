using System.IO;
using System.Windows;
using PS2IsoManager.Services;
using PS2IsoManager.ViewModels;
using Xunit;

namespace PS2IsoManager.Tests;

public sealed class ViewModelAndThemeTests : IDisposable
{
    private readonly string _tempRoot;

    public ViewModelAndThemeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "PS2IsoManagerVmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
            throw new AggregateException("STA UI test failed.", captured);
    }

    [Fact]
    public void MainWindow_AndAllThemes_LoadSingleFolder_AndPreferArtlCovers()
    {
        string folder = Path.Combine(_tempRoot, "opl");
        string dvdDir = Path.Combine(folder, "DVD");
        string artDir = Path.Combine(folder, "ART");
        string artlDir = Path.Combine(folder, "ARTL");
        Directory.CreateDirectory(dvdDir);
        Directory.CreateDirectory(artDir);
        Directory.CreateDirectory(artlDir);

        File.WriteAllBytes(Path.Combine(dvdDir, "SCUS_974.81.God of War II.iso"), new byte[16_384]);

        byte[] dummyJpg = new byte[2048];
        dummyJpg[0] = 0xFF;
        dummyJpg[1] = 0xD8;
        File.WriteAllBytes(Path.Combine(artDir, "SCUS_974.81_COV.jpg"), dummyJpg);
        string expectedArtl = Path.Combine(artlDir, "SCUS_974.81_COV.jpg");
        File.WriteAllBytes(expectedArtl, dummyJpg);

        RunOnStaThread(() =>
        {
            if (Application.Current == null)
            {
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }

            var originalTheme = ThemeManager.LoadSavedTheme();
            foreach (AppTheme theme in Enum.GetValues<AppTheme>())
            {
                ThemeManager.ApplyTheme(theme);
            }
            ThemeManager.ApplyTheme(originalTheme);

            var window = new MainWindow();
            var vm = Assert.IsType<MainViewModel>(window.DataContext);

            vm.UsbPath = folder;
            vm.LoadGames();

            Assert.True(vm.HasUsbPath);
            Assert.Single(vm.Games);
            Assert.Equal("God of War II", vm.Games[0].DisplayName);
            Assert.Equal(expectedArtl, vm.Games[0].CoverPath);
            Assert.True(vm.AddGameCommand.CanExecute(null));
            Assert.True(vm.DownloadAllPs2LauncherArtCommand.CanExecute(null));
            Assert.True(vm.DownloadAllArtCommand.CanExecute(null));
            Assert.False(vm.DownloadPs2LauncherArtCommand.CanExecute(null));

            vm.SelectedGame = vm.Games[0];
            Assert.True(vm.HasSelectedGame);
            Assert.True(vm.DownloadPs2LauncherArtCommand.CanExecute(null));
            Assert.True(vm.DownloadArtCommand.CanExecute(null));
            Assert.True(vm.RenameGameCommand.CanExecute(null));
            Assert.True(vm.DeleteGameCommand.CanExecute(null));

            var detailView = new Views.GameDetailView();
            Assert.Equal(220.0, detailView.CoverArtFrame.Width);
            Assert.Equal(220.0, detailView.CoverArtFrame.Height);
        });
    }
}
