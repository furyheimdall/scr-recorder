using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace ScrRecorder;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += HandleDispatcherException;
        if (Array.Exists(e.Args, argument => string.Equals(argument, "--smoke", StringComparison.OrdinalIgnoreCase)))
        {
            AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int exit = await Diagnostics.SmokeRunner.RunAsync(e.Args);
            Shutdown(exit);
            return;
        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private void HandleDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScrRecorder");
        string logPath = Path.Combine(directory, "errors.log");
        string logNotice;
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {e.Exception}{Environment.NewLine}");
            logNotice = $"오류 기록: {logPath}";
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
        {
            logNotice = $"오류 기록을 저장하지 못했습니다: {logError.Message}";
        }
        MessageBox.Show($"예기치 않은 오류가 발생했습니다. 진행 중인 녹화는 중지 후 확인해 주세요.\n\n{e.Exception.Message}\n\n{logNotice}",
            "SCR Recorder · 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
