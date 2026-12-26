using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FrameOrder.Desktop;

public partial class MainWindow
{
    private static T? Ancestor<T>(object source) where T : DependencyObject
    {
        for (var d = source as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }
    private void ContextSelect(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<ListBoxItem>(e.OriginalSource) is { IsSelected:false } item)
        { Files.SelectedItems.Clear(); item.IsSelected = true; }
    }
    private void MenuOpen(object sender, RoutedEventArgs e)
    {
        CheckChosen.IsEnabled = RemoveChosen.IsEnabled = !Busy && Files.SelectedItems.Count > 0;
    }
    private void ShowRow(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource) != null) return;
        if (Ancestor<ListBoxItem>(e.OriginalSource)?.DataContext is VideoRow row) ShowDetails(row);
    }
    private void RowInfo(object sender,RoutedEventArgs e)
    {
        if (sender is FrameworkElement {DataContext:VideoRow r}) ShowDetails(r);
    }
    private void DetailSelected(object sender,RoutedEventArgs e)
    {
        if (Files.SelectedItem is VideoRow r) ShowDetails(r);
    }
    private void FileKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) { e.Handled = true; RemoveSelected(sender,e); }
        if (e.Key == Key.Enter) { e.Handled = true; DetailSelected(sender,e); }
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        { e.Handled = true; CopySelected(sender,e); }
    }
    private void KeyCommand(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1) { e.Handled = true; ShowHelp(sender,e); return; }
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        if (e.Key == Key.O && !Busy)
        {
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) PickFolder(sender,e);
            else PickFiles(sender,e);
        }
        if (e.Key == Key.S) { e.Handled=true; ExportReport(sender,e); }
        if (e.Key == Key.F) { e.Handled=true; Search.Focus(); Search.SelectAll(); }
    }
    private void RevealSelected(object sender,RoutedEventArgs e)
    {
        if (Files.SelectedItem is VideoRow r) Reveal(r.Result.Output ?? r.Result.File);
    }
    private void Reveal(string path)
    {
        try
        {
            if (!File.Exists(path)) { Tell("文件不存在或磁盘暂不可用。"); return; }
            var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"))
                { UseShellExecute = false, Arguments = "/select,\""+path+"\"" };
            Process.Start(info)?.Dispose();
        }
        catch (Exception ex) { Tell(Reports.Error(ex)); }
    }
    private void CopySelected(object sender, RoutedEventArgs e)
    {
        var text = string.Join(Environment.NewLine,Files.SelectedItems.Cast<VideoRow>().Select(r=>r.Result.File));
        if (text.Length > 0) CopyText(text);
    }
    private void CopyText(string text)
    {
        try { Clipboard.SetText(text); } catch { Tell("暂时无法使用剪贴板，请稍后重试。"); }
    }

    private void Sheet(string title, string heading, List<(string Key,string Value)> details, string? path = null)
    {
        var dialog = new Window {
            Owner = this, Title=title, Background=Brushes.White, Style=(Style)FindResource("BaseWindow"),
            WindowStartupLocation=WindowStartupLocation.CenterOwner, Width=630,
            MaxHeight=Math.Min(730,SystemParameters.WorkArea.Height-48),
            MaxWidth=SystemParameters.WorkArea.Width-32, SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize, ShowInTaskbar=false
        };
        var body = new DockPanel { Margin=new Thickness(24,21,24,18) };
        var head = new TextBlock { Text=heading,FontSize=18,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,17) };
        var actions = new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,19,0,0) };
        if (path != null)
        {
            var copy = new Button { Content="复制路径", Margin=new Thickness(0,0,9,0) };
            copy.Click += (_,_)=> CopyText(path);
            var folder = new Button { Content="定位文件",Margin=new Thickness(0,0,9,0) };
            folder.Click += (_,_)=>Reveal(path);
            actions.Children.Add(copy);
            actions.Children.Add(folder);
        }
        var close = new Button { Content="关闭",IsCancel=true,IsDefault=true,Style=(Style)FindResource("Primary") };
        close.Click += (_,_)=>dialog.Close();
        actions.Children.Add(close);
        DockPanel.SetDock(head,Dock.Top);
        DockPanel.SetDock(actions,Dock.Bottom);
        body.Children.Add(head);
        body.Children.Add(actions);
        var panel = new StackPanel();
        foreach (var (key,value) in details)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition{ Width=new GridLength(100) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var label = new TextBlock { Text=key,Foreground=(Brush)FindResource("Dim"),FontSize=13,Margin=new Thickness(0,2,0,0) };
            var text = new TextBox { IsReadOnly=true,Text=value,BorderThickness=new Thickness(0),TextWrapping=TextWrapping.Wrap,
                Background=Brushes.Transparent,Foreground=(Brush)FindResource("Ink"),Padding=new Thickness(0) };
            Grid.SetColumn(text,1);
            grid.Children.Add(label); grid.Children.Add(text);
            panel.Children.Add(new Border { Padding=new Thickness(0,9,7,9), BorderThickness=new Thickness(0,1,0,0),BorderBrush=(Brush)FindResource("Line"),Child=grid });
        }
        body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=panel });
        dialog.Content = body;
        dialog.ShowDialog();
    }
    private void ShowDetails(VideoRow row)
    {
        var r = row.Result;
        var details = new List<(string,string)> { ("源文件", r.File),("结果",row.Status),("说明",r.Note) };
        if (r.State != Outcome.Pending) details.Add(("检查方式",r.Mode.Caption()));
        if (r.Stamp != null) details.Add(("视频规格",row.Resolution+"  ·  "+row.Format));
        if (r.Stats is {} s)
        {
            details.Add(("检查帧数",$"{s.Frames:N0} 帧，其中 B 帧 {s.BFrames:N0} 帧"));
            if (r.Mode != ScanMode.Full) details.Add(("抽检起点", s.Starts+" 秒"));
            details.Add(("原始 PTS",$"回退 {s.Backwards:N0} 次，最大 {s.MaxMs:0.###} ms，相同 {s.Equal:N0} 次，缺失 {s.Missing:N0} 帧"));
            if (s.Backwards > 0) details.Add(("首次回退",s.First));
        }
        if (r.Verification is {} v)
        {
            details.Add(("修复文件",r.Output ?? ""));
            details.Add(("索引重建",$"共 {v.Pictures:N0} 帧，已重排 {v.Reordered:N0} 帧"));
            details.Add(("修复后复检",$"{(r.Mode == ScanMode.Full ? "全片" : "抽检")} {v.Check.Frames:N0} 帧，回退 {v.Check.Backwards:N0} 次"));
            details.Add(("复制区 SHA-256",v.Hash));
        }
        Sheet("文件详情",row.Name,details,r.Output ?? r.File);
    }
    private void ShowHelp(object sender, RoutedEventArgs e) => Sheet("使用说明","MP4 帧序检查  ·  使用说明",[
        ("添加视频","拖入文件或文件夹。递归读取 MP4 / M4V，忽略子目录链接和本工具生成的副本。"),
        ("三段抽检","默认检查开头、50% 和 90% 附近的原始 PTS。回退次数只代表抽检范围，不等同于播放时的丢帧数。"),
        ("快速筛查","跳过已有显示偏移表等不符合重建条件的文件，适合先筛查大量视频。"),
        ("全片检查","逐帧解码首条非封面视频轨。右键可单独对所选文件做全片检查。"),
        ("修复","仅尝试重建缺少显示偏移表的单视频轨、非分片 AVC / HEVC 文件，不重新编码。勾选检查后自动修复可连续处理。"),
        ("校验","关闭写入后重新打开副本，检查媒体数据 SHA-256、索引和文件长度，再按检查范围复检。原位替换前还会独立复读原片。任何校验失败时保留原片。"),
        ("保存方式","默认在原片旁生成副本。原位替换将清理旧文件。独立工具不会更新其他媒体库的索引。"),
        ("暂停与恢复","最小化可继续运行。停止后保留已完成项。重新打开时点击上次任务，再继续检查或修复。记录仅保存在本机。"),
        ("重试与移除","「移除已修复和缺失」从整个列表移除修复成功和源文件缺失的记录，更新上次任务，保留视频。其余失败项可按盘重试。找回原片后可重新添加。"),
        ("操作","双击查看详情。Ctrl+O 添加视频，Ctrl+Shift+O 添加目录，Ctrl+F 搜索，Ctrl+S 导出全部报告，Delete 只移除列表项。")
    ]);
}
