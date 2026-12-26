using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Shell;

namespace FrameOrder.Desktop;

public partial class MainWindow
{
    private void Begin(bool discovering, int count)
    {
        stop = new();
        loading = discovering;
        done = 0; total = count;
        activeName = lastStage = message = null;
        reading = null;
        elapsed.Restart();
        Progress.Value = 0;
        RefreshState();
        Tick();
        timer.Start();
    }
    private void End()
    {
        timer.Stop();
        elapsed.Stop();
        TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
        stop?.Dispose();
        stop = null;
        reading = null;
        if (HasFilter) view.Refresh();
        RefreshState();
        if (closeAfter) Close();
    }
    private void Report(Step step) => reading = new(step);
    private void Tick()
    {
        if (stop == null) return;
        if (dirty)
        {
            if (HasFilter) view.Refresh();
            RefreshState();
        }
        var step = reading?.Step ?? new Step(loading ? "读取文件列表" : "准备中");
        string stage = stop.Token.IsCancellationRequested ? "正在安全停止" :
            stop.Paused ? "已暂停 · " + step.Stage : step.Stage;
        string stats = "";
        if (lastStage != step.Stage)
        {
            lastStage = step.Stage;
            stageStart = elapsed.ElapsedMilliseconds;
            stageBegin = step.Done;
        }
        if (step.Total > 0) stats = $" · {step.Fraction:P0}";
        if (step.Unit == "字节")
        {
            var ms = elapsed.ElapsedMilliseconds-stageStart;
            if (ms >= 800 && step.Done > stageBegin)
            {
                var rate = 1000d * (step.Done-stageBegin) / ms;
                stats += $" · {rate/1048576:F1} MiB/s";
            }
        }
        else if (step.Unit == "帧" && step.Done > 0) stats += $" · {step.Done:N0} 帧";
        StatusText.Text = loading ? $"{stage} · {rows.Count:N0} 项" : $"{stage}{stats}    {activeName}";
        StatusText.ToolTip = StatusText.Text;
        Tally.Text = total > 0 ? $"{Math.Min(done+1,total):N0} / {total:N0}" : "";
        Progress.IsIndeterminate = !stop.Paused && (loading || (total == 1 && step.Total == 0));
        bool replacing = Destination == SaveMode.Replace;
        double weighted = step.Stage switch {
            var s when s.Contains("重建帧序") => step.Fraction * (replacing ? .32 : .48),
            var s when s.Contains("校验媒体") => replacing ? .32 + step.Fraction * .3 : .48 + step.Fraction * .45,
            var s when s.Contains("独立复读") => .62 + step.Fraction * .31,
            var s when s.Contains("复检副本") => .93 + step.Fraction * .06,
            var s when s.Contains("原位替换") || s.Contains("保存修复副本") => .99,
            _ => step.Fraction
        };
        double fraction = total > 0 ? Math.Clamp((done+weighted)/total,0,1) : 0;
        Progress.Value = Math.Max(Progress.Value,fraction);
        TaskbarItemInfo.ProgressValue = Progress.Value;
        TaskbarItemInfo.ProgressState = stop.Paused ? TaskbarItemProgressState.Paused :
            Progress.IsIndeterminate ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
    }
    private void Stop()
    {
        stop?.Cancel();
        RefreshState();
        Tick();
    }
    private void StopWork(object sender, RoutedEventArgs e) => Stop();
    private bool ConfirmRepair(VideoRow[] batch, SaveMode save, bool auto)
    {
        string scope = auto ? $"检查列表中的 {batch.Length:N0} 个文件，再自动修复本次检出的可修复项。" +
            (HasFilter ? "\n检查范围包括当前筛选隐藏的文件。" : "") :
            $"修复所选的 {batch.Length:N0} 个文件，原片合计 {Reports.Size(batch.Sum(r=>r.Result.Stamp?.Size??0))}。";
        string text = save == SaveMode.Replace ?
            "媒体数据校验与帧序复检通过后，修复文件将替换原路径的文件，旧文件永久删除，不留备份。" :
            "在原片旁保存「原名.帧序修复」副本，保留原片。同名文件不会被覆盖。";
        return Ask(scope+"\n\n"+text+"\n\n无法安全修复的文件将跳过。是否继续？",
            save == SaveMode.Replace ? "确认原位替换" : "确认生成副本");
    }
    private async void StartOrPause(object sender, RoutedEventArgs e)
    {
        if (stop != null)
        {
            if (stop.Paused) { stop.Resume(); elapsed.Start(); }
            else { stop.Pause(); elapsed.Stop(); }
            RefreshState();
            Tick();
            return;
        }
        var pending = rows.Where(r=>r.Result.State == Outcome.Pending).ToArray();
        var targets = pending.Length == 0 ? rows.Where(r=>r.Result.InCheckQueue).ToArray() : pending;
        if (targets.Length == 0 || Auto && !ConfirmRepair(targets,Destination,true)) return;
        ShowAll();
        await Run(targets,Method,Auto);
    }
    private async void RepairSelected(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var targets = Chosen();
        if (targets.Length == 0 || !ConfirmRepair(targets,Destination,false)) return;
        ShowAll();
        await Run(targets,null,true);
    }
    private async void FullSelected(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var targets = Files.SelectedItems.Cast<VideoRow>().ToArray();
        if (targets.Length == 0) return;
        ShowAll();
        await Run(targets,ScanMode.Full,false);
    }
    private async Task Run(VideoRow[] batch, ScanMode? method, bool repair)
    {
        if (Busy) return;
        var save = Destination;
        Begin(false,batch.Length);
        var control = stop!;
        int checkedCount = 0, fixedCount = 0, skipped = 0, errors = 0, review = 0;
        VideoRow? current = null;
        try
        {
            if (method != null)
            {
                // Persist the exact outstanding scan set when doing a recheck.
                foreach (var row in batch) row.Update(new(row.Result.File,Mode:method.Value));
                Snapshot();
            }
            foreach (bool fixing in method == null ? new[]{true} : repair ? new[]{false,true} : new[]{false})
            {
                var targets = fixing ? batch.Where(r=>r.Result.CanRepair).ToArray() : batch;
                if (targets.Length == 0) continue;
                total = targets.Length;
                done = 0;
                Progress.Value = 0;
                foreach (var row in targets)
                {
                    control.Token.ThrowIfCancellationRequested();
                    if (control.Paused) await Task.Run(control.Check);
                    current = row;
                    row.Running(fixing ? "修复中" : "检查中");
                    activeName = row.Name;
                    reading = null;
                    lastStage = null;
                    if (batch.Length < 100 || done == 0) Tick();
                    var job = row.Result;
                    Result result;
                    if (!fixing)
                    {
                        result = await Task.Run(()=>engine.CheckAsync(job.File,method!.Value,control,Report));
                        checkedCount++;
                    }
                    else
                    {
                        bool restored = row.FromDisk;
                        result = await Task.Run(async () => {
                            // Never trust a persisted "ready" flag to authorize an
                            // overwrite. Recheck both identity and the actual PTS.
                            if (restored)
                            {
                                var fresh = await engine.CheckAsync(job.File,job.Mode,control,Report);
                                if (fresh.State == Outcome.Missing) return fresh;
                                if (fresh.Stamp != job.Stamp) return fresh with {State=Outcome.Failed,Note="上次任务后文件已变化，请重新检查"};
                                if (!fresh.CanRepair) return fresh;
                                job = fresh;
                            }
                            return await engine.RepairAsync(job,save,control,Report);
                        });
                    }
                    if (result.State == Outcome.Fixed) fixedCount++;
                    if (result.State == Outcome.Review) review++;
                    if (result.State is Outcome.Skipped or Outcome.Missing) skipped++;
                    if (result.State is Outcome.Retry or Outcome.Failed) errors++;
                    row.Update(result);
                    current = null;
                    last.Record(result);
                    done++;
                    dirty = true;
                }
            }
            var summary = new List<string>();
            if (method != null) summary.Add($"检查 {checkedCount:N0} 项");
            if (repair) summary.Add($"修复 {fixedCount:N0} 项");
            if (skipped != 0) summary.Add($"跳过 {skipped:N0} 项");
            if (review != 0) summary.Add($"需复核 {review:N0} 项");
            if (errors != 0) summary.Add($"失败 {errors:N0} 项");
            string duration = elapsed.Elapsed.TotalHours >= 1 ? elapsed.Elapsed.ToString(@"hh\:mm\:ss") : elapsed.Elapsed.ToString(@"mm\:ss");
            message = "已完成 · " + string.Join("，",summary) + " · 用时 " + duration;
            if (method != null && method != ScanMode.Full && !repair) message += " · 抽检可能漏掉局部异常";
        }
        catch (OperationCanceledException)
        {
            message = $"已停止 · 本次检查 {checkedCount:N0} 项，修复 {fixedCount:N0} 项。已完成的结果已保留。";
        }
        catch (Exception ex) { message = "任务中断 · " + Reports.Error(ex); }
        finally
        {
            current?.Running(null);
            Snapshot();
            End();
        }
    }
}
