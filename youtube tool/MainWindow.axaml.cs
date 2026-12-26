using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using youtube_tool.ViewModels;

namespace youtube_tool
{
    public partial class MainWindow : Window
    {
        private bool _isClosing;

        public MainWindow()
        {
            InitializeComponent();
            DataContext = new MainWindowViewModel();
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            _isClosing = true;
            if (DataContext is MainWindowViewModel vm)
            {
                vm.Cancel();
                vm.Dispose();
            }

            base.OnClosing(e);
        }

        private async void SelectFolder_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel != null)
                {
                    var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        Title = "다운로드 저장 폴더 선택",
                        AllowMultiple = false
                    });

                    if (_isClosing)
                        return;

                    if (folders.Count > 0 && DataContext is MainWindowViewModel vm)
                    {
                        string? localPath = folders[0].TryGetLocalPath();
                        if (string.IsNullOrEmpty(localPath))
                        {
                            localPath = Uri.UnescapeDataString(folders[0].Path.LocalPath);
                        }
                        vm.SaveFolderPath = localPath;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[youtube tool] SelectFolder_Click error: {ex.Message}");
                if (!_isClosing && DataContext is MainWindowViewModel vm)
                {
                    vm.StatusMessage = $"❌ 폴더 선택 실패: {ex.Message}";
                }
            }
        }
    }
}
