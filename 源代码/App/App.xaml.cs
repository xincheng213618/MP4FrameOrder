using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FrameOrder.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUiError;
        string ffprobe = Path.Combine(AppContext.BaseDirectory,"组件","ffprobe.exe");
        if (!File.Exists(ffprobe))
        {
            MessageBox.Show("未找到 组件\\ffprobe.exe。请将 MP4帧序检查.exe 与组件文件夹一起使用。",
                "缺少解码组件",MessageBoxButton.OK,MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        var window = new MainWindow(new Engine(ffprobe),e.Args.Where(p=>!p.StartsWith("--")).ToArray());
        MainWindow = window;
        window.Show();
    }
    private static void OnUiError(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Never continue a mutating operation after an unexpected UI error.
        MessageBox.Show(e.Exception.GetBaseException().Message,"MP4 帧序检查",MessageBoxButton.OK,MessageBoxImage.Error);
        e.Handled = true;
        Current.Shutdown(1);
    }
}

public partial class DropArt : UserControl
{
    public DropArt() => InitializeComponent();
}
