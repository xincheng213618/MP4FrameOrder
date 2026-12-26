using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace FrameOrder.Desktop;

public partial class MainWindow : Window
{
    private readonly Engine engine;
    private readonly ObservableCollection<VideoRow> rows = [];
    private readonly ICollectionView view;
    private readonly HashSet<string> known = new(StringComparer.OrdinalIgnoreCase);
    private readonly LastSession last = new();
    private readonly DispatcherTimer timer;
    private Interrupt? stop;
    private bool ready, closeAfter, loading, dirty;
    private string? message, activeName;
    private int done, total;
    private long stageStart, stageBegin;
    private string? lastStage;
    private sealed record Update(Step Step);
    private volatile Update? reading;
    private readonly Stopwatch elapsed = new();
    private bool Busy => stop != null;
    private ScanMode Method => (ScanMode)Mode.SelectedIndex;
    private SaveMode Destination => (SaveMode)Save.SelectedIndex;
    private bool Auto => Automatic.IsChecked == true;
    private bool HasFilter => AllTab.IsChecked != true || Search.Text.Trim().Length != 0;
    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    private VideoRow[] VisibleReady() => view.Cast<VideoRow>().Where(row=>row.CanChoose).ToArray();
    private VideoRow[] Chosen() => VisibleReady().Where(row=>row.Chosen).ToArray();
    private bool SelectedTab(VideoRow r) => AllTab.IsChecked==true || (FixTab.IsChecked==true && r.Result.CanRepair)
        || (ReviewTab.IsChecked==true && r.Result.HasIssue) || (FixedTab.IsChecked==true && r.Result.State==Outcome.Fixed)
        || (SkipTab.IsChecked==true && r.Result.State is Outcome.Skipped or Outcome.Missing);
    private bool Matches(VideoRow r) => SelectedTab(r) && r.Result.File.Contains(Search.Text.Trim(),StringComparison.OrdinalIgnoreCase);

    public MainWindow(Engine engine, string[] args)
    {
        this.engine = engine;
        InitializeComponent();
        // Keep the outer edge and bottom action bar inside the working area,
        // including on laptops set to 150% or 200% text scaling.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width,Math.Max(360,area.Width-24));
        Height = Math.Min(Height,Math.Max(300,area.Height-24));
        MinWidth = Math.Min(MinWidth,Math.Max(360,area.Width-24));
        MinHeight = Math.Min(MinHeight,Math.Max(300,area.Height-24));
        SizeChanged += (_,e) => {
            double scale = Math.Min(1,Math.Min(e.NewSize.Width / 960, e.NewSize.Height / 580));
            if (scale > 0 && Math.Abs(ContentGrid.LayoutTransform.Value.M11-scale) > .001)
                ContentGrid.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale,scale);
        };
        view = CollectionViewSource.GetDefaultView(rows);
        view.Filter = item => Matches((VideoRow)item);
        Files.ItemsSource = view;
        TaskbarItemInfo = new TaskbarItemInfo();
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(175), DispatcherPriority.Background, (_,_)=>Tick(),Dispatcher);
        timer.Stop();
        StateChanged += (_,_) => {
            bool max = WindowState == WindowState.Maximized;
            Shell.BorderThickness = max ? new Thickness(8) : new Thickness(1);
            Shell.BorderBrush = max ? Background : outerLine;
            MaxButton.Content = max ? "\uE923" : "\uE922";
        };
        ready = true;
        RefreshState();
        if (args.Length > 0) Loaded += async (_,_) => await AddPaths(args);
    }

    private static readonly Brush outerLine = new SolidColorBrush(Color.FromRgb(129,145,173));
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        int enable = 2, round = 2, borderColor = 0xAD9181;
        DwmSetWindowAttribute(handle,2,ref enable,4);
        if (OperatingSystem.IsWindowsVersionAtLeast(10,0,22000))
        {
            DwmSetWindowAttribute(handle,33,ref round,4);
            DwmSetWindowAttribute(handle,34,ref borderColor,4);
        }
    }
    private void AlignHeaders(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroller || Headings == null) return;
        double right = scroller.ComputedVerticalScrollBarVisibility == Visibility.Visible ?
            SystemParameters.VerticalScrollBarWidth : 0;
        Headings.Margin = new Thickness(0,0,right,0);
    }

    private void Minimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Maximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (Busy)
        {
            e.Cancel = true;
            if (!closeAfter && Ask("当前任务还在执行。停止并退出吗？\n\n已完成的结果会保留，未完成的文件可从上次任务继续。","停止任务并退出"))
            { closeAfter = true; Stop(); }
            return;
        }
        last.Dispose();
        timer.Stop();
    }
    private bool Ask(string text, string caption) => MessageBox.Show(this,text,caption,
        MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No) == MessageBoxResult.Yes;
    private void Tell(string text, string caption = "MP4 帧序检查") => MessageBox.Show(this,text,caption,
        MessageBoxButton.OK,MessageBoxImage.Information);

    private void RefreshState()
    {
        if (!ready) return;
        dirty = false;
        bool empty = rows.Count == 0;
        int fix = 0, review = 0, saved = 0, removable = 0, skip = 0, pending = 0, available = 0, retry = 0;
        foreach (var r in rows)
        {
            if (r.Result.CanRepair) fix++;
            if (r.Result.HasIssue) review++;
            if (r.Result.State == Outcome.Fixed) saved++;
            if (r.Result.CanBulkRemove) removable++;
            if (r.Result.State is Outcome.Skipped or Outcome.Missing) skip++;
            if (r.Result.InCheckQueue) available++;
            if (r.Result.State == Outcome.Retry) retry++;
            if (r.Result.State == Outcome.Pending) pending++;
        }
        AllTab.Tag = rows.Count.ToString("N0");
        FixTab.Tag = fix.ToString("N0"); ReviewTab.Tag = review.ToString("N0");
        FixedTab.Tag = saved.ToString("N0"); SkipTab.Tag = skip.ToString("N0");
        Empty.Visibility = Visible(empty);
        Table.Visibility = Visible(!empty);
        NoMatch.Visibility = Visible(!empty && view.IsEmpty);
        AddFiles.IsEnabled = AddFolder.IsEnabled = Save.IsEnabled = Mode.IsEnabled = Automatic.IsEnabled = !Busy;
        Clear.IsEnabled = !Busy && !empty;
        RemoveFixedOrMissing.Visibility = Visible(!Busy && removable > 0);
        RemoveFixedOrMissing.Content = $"移除已修复和缺失 ({removable:N0})";
        RemoveFixedOrMissing.ToolTip = $"从整个列表移除已修复 {saved:N0} 项、源文件缺失 {removable-saved:N0} 项。保留所有视频。";
        RetryMenu.Visibility = Visible(!Busy && retry != 0);
        Export.IsEnabled = !empty;
        Restore.IsEnabled = !Busy && empty && LastSession.Exists;
        Restore.ToolTip = !LastSession.Exists ? "还没有保存的任务" : empty ? "恢复上次文件列表和检查结果" : "清空当前列表后可载入上次任务";
        bool cancelled = stop?.Token.IsCancellationRequested == true;
        bool paused = stop?.Paused == true;
        Start.IsEnabled = !cancelled && (Busy || available > 0);
        RunLabel.Text = cancelled ? "停止中" : Busy ? paused ? "继续" : "暂停" :
            Auto ? "检查并修复" : (pending == 0 && !empty ? "重新检查" : "开始检查");
        RunGlyph.Text = Busy && !paused ? "\uE769" : "\uE768";
        Start.ToolTip = Busy ? "暂停或继续当前任务" :
            pending == 0 && !empty ? $"重新检查 {available:N0} 项，排除已修复、无法重建和源文件缺失的记录" :
            "按当前方式检查列表中所有待检查文件";
        Progress.Visibility = StopButton.Visibility = Visible(Busy);
        StopButton.IsEnabled = !cancelled;
        Mode.ToolTip = MethodDescription();
        Safety.Text = Destination == SaveMode.Copy ?
            "保留原片，校验通过后在同一文件夹保存「原名.帧序修复」副本。" :
            "校验通过后替换原片，旧文件将永久删除。无法安全修复时跳过。";
        Safety.Foreground = Destination == SaveMode.Replace ? Brushes.SaddleBrown : (Brush)FindResource("Dim");
        if (!Busy)
        {
            StatusText.Text = message ?? MethodDescription();
            StatusText.ToolTip = StatusText.Text;
            Tally.Text = empty ? "" : HasFilter ? $"显示 {Files.Items.Count:N0} / {rows.Count:N0} 项" :
                pending > 0 ? $"待检查 {pending:N0} 项" : $"已处理 {rows.Count:N0} 项";
            if (last.Error != null)
            {
                StatusText.Text = "未保存任务记录 · " + last.Error;
                StatusText.ToolTip = StatusText.Text;
            }
        }
        RefreshSelection();
    }
    private string MethodDescription() => Method switch
    {
        ScanMode.Quick => "快速筛查 · 只抽检可能缺少显示偏移表的 AVC / HEVC 视频。",
        ScanMode.Full => "全片检查 · 逐帧解码，修复后也会全片复检。长视频耗时较长。",
        _ => "三段抽检 · 检查开头、50% 和 90% 附近，可能漏掉局部异常。"
    };
    private void RefreshSelection()
    {
        var available = VisibleReady();
        int n = available.Count(r=>r.Chosen);
        SelectAll.IsEnabled = available.Length > 0 && !Busy;
        SelectAll.IsChecked = n == 0 ? false : n == available.Length ? true : null;
        RepairLabel.Text = $"修复已选 ({n:N0})";
        Repair.IsEnabled = !Busy && n != 0;
        Repair.ToolTip = "仅修复当前筛选中勾选的文件";
    }
    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Watermark.Visibility = Visible(Search.Text.Length==0);
        SearchClear.Visibility = Visible(Search.Text.Length!=0);
        view.Refresh();
        RefreshState();
    }
    private void ShowAll()
    {
        Search.Clear();
        AllTab.IsChecked = true;
        view.Refresh();
    }
    private void ResetSearch(object sender, RoutedEventArgs e) => Search.Clear();
    private void ModeChanged(object sender, SelectionChangedEventArgs e) { message = null; RefreshState(); }
    private void OptionsChanged(object sender, RoutedEventArgs e) { message = null; RefreshState(); }
    private void CheckAll(object sender, RoutedEventArgs e)
    {
        foreach (var row in VisibleReady()) row.Chosen = SelectAll.IsChecked == true;
        RefreshSelection();
    }
    private void UpdateChecks(object sender, RoutedEventArgs e) => RefreshSelection();

    private void OnDrag(object sender, DragEventArgs e)
    {
        bool ok = !Busy && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropHover.Visibility = Visible(ok);
        e.Handled = true;
    }
    private void DragGone(object sender, DragEventArgs e) => DropHover.Visibility = Visibility.Collapsed;
    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropHover.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (!Busy && e.Data.GetData(DataFormats.FileDrop) is string[] paths) await AddPaths(paths);
    }
    private void ClickEmpty(object sender, MouseButtonEventArgs e) { if (!Busy) PickFiles(sender,e); }
    private async void PickFiles(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var dialog = new OpenFileDialog { Title="添加视频",Multiselect=true,Filter="MP4、M4V 视频|*.mp4;*.m4v" };
        if (dialog.ShowDialog(this) == true) await AddPaths(dialog.FileNames);
    }
    private async void PickFolder(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var dialog = new OpenFolderDialog { Title="添加文件夹（包括子文件夹）",Multiselect=true };
        if (dialog.ShowDialog(this) == true) await AddPaths(dialog.FolderNames);
    }
    private async Task AddPaths(string[] paths)
    {
        if (Busy) return;
        ShowAll();
        Begin(true,0);
        var control = stop!;
        int oldCount = rows.Count;
        bool restored = false;
        var unavailable = rows.Where(r=>r.Result.State == Outcome.Missing ||
            r.Result is { State:Outcome.Skipped, Stamp:null })
            .ToDictionary(r=>r.Result.File,StringComparer.OrdinalIgnoreCase);
        try
        {
            await Task.Run(() => {
                foreach (var batch in Inputs.Expand(paths,control).Chunk(200))
                {
                    Dispatcher.Invoke(() => {
                        foreach (var item in batch)
                        {
                            if (!known.Add(item.Path))
                            {
                                if (item.Warning == null && unavailable.Remove(item.Path,out var old))
                                {
                                    old.Update(new(item.Path));
                                    restored = true;
                                }
                                continue;
                            }
                            rows.Add(new VideoRow(item.Warning == null ? new(item.Path) :
                                new(item.Path,item.Missing ? Outcome.Missing : Outcome.Skipped,item.Warning)));
                        }
                        dirty = true;
                    });
                }
            });
            if (restored) message = "已重新加入恢复的文件，等待检查。";
            else if (rows.Count == oldCount) message = "没有新增视频，已忽略重复项及非 MP4 / M4V 文件。";
        }
        catch (OperationCanceledException) { message = "已停止添加，已发现的文件仍在列表中。"; }
        catch (Exception ex) { message = Reports.Error(ex); }
        finally
        {
            if (rows.Count > oldCount || restored) Snapshot();
            End();
        }
    }
    private void Snapshot() => last.Snapshot(rows.Select(r=>r.Result));
    private async void LoadLast(object sender, RoutedEventArgs e)
    {
        if (Busy || rows.Count > 0 || !LastSession.Exists) return;
        Begin(true,0);
        try
        {
            var items = await Task.Run(LastSession.Read);
            if (stop!.Token.IsCancellationRequested) return;
            foreach (var r in items)
                if (known.Add(r.File)) rows.Add(new VideoRow(r){FromDisk=true});
            ShowAll();
            message = $"已载入上次的 {rows.Count:N0} 项记录。修复前会重新核对源文件。";
        }
        catch (Exception ex) { message = Reports.Error(ex); }
        finally { End(); }
    }
    private void ClearList(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        rows.Clear(); known.Clear(); message = null;
        last.Dispose();
        ShowAll();
        RefreshState();
    }
    private void RemoveSelected(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        foreach (var row in Files.SelectedItems.Cast<VideoRow>().ToArray())
        { known.Remove(row.Result.File); rows.Remove(row); }
        Snapshot();
        message = null;
        RefreshState();
    }
    private void DismissFixedOrMissing(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var keep = rows.Where(r=>!r.Result.CanBulkRemove).ToArray();
        int removed = rows.Count - keep.Length;
        if (removed == 0) return;
        int saved = rows.Count(r=>r.Result.State == Outcome.Fixed);
        rows.Clear();
        known.Clear();
        foreach (var row in keep) { known.Add(row.Result.File); rows.Add(row); }
        Snapshot();
        message = $"已移除 {removed:N0} 项 · 已修复 {saved:N0} · 源文件缺失 {removed-saved:N0} · 视频均保留";
        ShowAll();
        RefreshState();
    }
    private void ChooseDrive(object sender,RoutedEventArgs e)
    {
        if (Busy) return;
        var failed = rows.Where(r=>r.Result.State==Outcome.Retry).ToArray();
        var groups = failed.GroupBy(r=>Path.GetPathRoot(r.Result.File) ?? "",StringComparer.OrdinalIgnoreCase)
            .OrderBy(g=>g.Key).ToArray();
        var menu = new ContextMenu { PlacementTarget=RetryMenu, Placement=PlacementMode.Top };
        void Option(string disk,VideoRow[] batch)
        {
            var item = new MenuItem { Header=$"{disk}   ·   {batch.Length:N0} 个修复失败项" };
            item.Click += async (_,_) => {
                if (Busy || !ConfirmRepair(batch,Destination,false)) return;
                ShowAll();
                await Run(batch,null,true);
            };
            menu.Items.Add(item);
        }
        if (groups.Length > 1) { Option("全部磁盘",failed); menu.Items.Add(new Separator()); }
        foreach (var g in groups) Option(g.Key,g.ToArray());
        menu.IsOpen = menu.Items.Count > 0;
    }
    private async void ExportReport(object sender, RoutedEventArgs e)
    {
        if (rows.Count == 0) return;
        var dialog = new SaveFileDialog { Title="导出全部检查结果", Filter="CSV 报告|*.csv",FileName=$"MP4帧序检查-{DateTime.Now:yyyyMMdd-HHmmss}.csv" };
        if (dialog.ShowDialog(this) != true) return;
        if (!dialog.FileName.EndsWith(".csv",StringComparison.OrdinalIgnoreCase))
        { Tell("请使用 .csv 扩展名保存报告。"); return; }
        try
        {
            var report = rows.Select(r=>r.Result).ToArray();
            await Task.Run(() => {
                using var stream = new FileStream(dialog.FileName,FileMode.Create,FileAccess.Write,FileShare.None);
                Reports.WriteCsv(stream,report);
            });
            message = "报告已保存 · " + dialog.FileName;
            RefreshState();
        }
        catch (Exception ex) { Tell(Reports.Error(ex),"导出失败"); }
    }
}
