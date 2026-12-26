using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FrameOrder;

internal static class Storage
{
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes;
        public FILETIME Creation, Access, Modified;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);
    [DllImport("kernel32.dll", EntryPoint="GetDiskFreeSpaceExW", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool GetDiskFreeSpaceEx(string dir, out ulong available, out ulong total, out ulong free);
    private static long Ticks(FILETIME value) => ((long)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime;
    public static FileStamp Identify(FileStream stream, bool singleLink = false)
    {
        if (!GetFileInformationByHandle(stream.SafeFileHandle,out var i))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"无法确认文件身份");
        if (singleLink && i.Links != 1) throw new Unsupported("文件存在多个硬链接，建议改用生成副本");
        return new(i.Volume,((ulong)i.IndexHigh << 32) | i.IndexLow,
            ((long)i.SizeHigh << 32) | i.SizeLow,Ticks(i.Modified),Ticks(i.Creation));
    }
    public static void RequireRegular(string file)
    {
        if (!Path.IsPathFullyQualified(file) || !Inputs.IsVideo(file) ||
            file.AsSpan(Path.GetPathRoot(file)!.Length).Contains(':') ||
            (File.GetAttributes(file) & (FileAttributes.ReparsePoint|FileAttributes.Directory|FileAttributes.Device)) != 0)
            throw new Unsupported("仅处理普通 MP4 或 M4V 文件，不跟随文件链接");
    }
    public static FileStamp Stamp(string file, bool singleLink = false)
    {
        using var fd = File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        return Identify(fd,singleLink);
    }
    public static void Match(string path, FileStamp expected, bool singleLink = false)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || Stamp(path,singleLink) != expected)
            throw new InvalidDataException("文件已变化，请重新检查");
    }
    public static void CheckFree(string folder, long bytes)
    {
        if (!GetDiskFreeSpaceEx(Path.EndsInDirectorySeparator(folder) ? folder : folder+Path.DirectorySeparatorChar,
            out var available,out _,out _)) throw new IOException("无法确认目标磁盘的可用空间");
        if (available < (ulong)bytes + 64*1024*1024)
            throw new IOException($"可用空间不足，剩余 {Reports.Size((long)available)}，请至少预留一份原片和 64 MB 空间");
    }
    public static bool SameFile(FileStamp a, FileStamp b) =>
        a.Volume == b.Volume && a.Index == b.Index && a.Created == b.Created;
    public static bool DeleteOwned(string path, FileStamp expected, bool complete)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            var current = Stamp(path,true);
            if (!(complete ? current == expected : SameFile(current,expected))) return false;
            File.Delete(path);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch { return false; }
    }
    public static string CopyName(string original) => Path.Combine(Path.GetDirectoryName(original)!,
        Path.GetFileNameWithoutExtension(original) + ".帧序修复" + Path.GetExtension(original));

    // All paths are siblings. If the filesystem does not support ReplaceFile,
    // never fall back to deleting a source and then moving its replacement.
    public static (Outcome State, string Note) Publish(string original, FileStamp before, string temporary, FileStamp verified, SaveMode mode)
    {
        Match(original,before,mode == SaveMode.Replace);
        Match(temporary,verified,true);
        if (mode == SaveMode.Copy)
        {
            File.Move(temporary,CopyName(original),false);
            return (Outcome.Fixed,"媒体数据一致，已保存修复副本");
        }
        var backup = Path.Combine(Path.GetDirectoryName(original)!, $".frameorder-{Guid.NewGuid():N}.bak");
        try
        {
            File.Replace(temporary,original,backup,false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(backup))
            {
                try
                {
                    Match(backup,before,true);
                    if (!File.Exists(original)) File.Move(backup,original,false);
                }
                catch { /* Keep the rollback file when a safe restore cannot be proved. */ }
                if (File.Exists(backup))
                    return (Outcome.Review,"替换未完成，请核对原路径和备份 " + backup);
            }
            throw new InvalidDataException("不能安全原位替换，请检查权限和文件占用，或改用生成副本。"+Reports.Error(e),e);
        }
        try
        {
            var installed = Stamp(original);
            // Windows may preserve the creation time of the replaced path.
            if (installed.Volume != verified.Volume || installed.Index != verified.Index || installed.Size != verified.Size)
                return (Outcome.Review,"替换后身份待核对，保留备份 " + backup);
            if (!DeleteOwned(backup,before,true)) return (Outcome.Fixed,"已替换，旧文件保留在 " + backup);
            return (Outcome.Fixed,"媒体数据一致，已原位替换");
        }
        catch { return (Outcome.Review,"替换后请核对原路径和备份 " + backup); }
    }
}

public sealed record InputEntry(string Path, string? Warning = null, bool Missing = false);
public static class Inputs
{
    public static bool IsVideo(string file) => file.EndsWith(".mp4",StringComparison.OrdinalIgnoreCase)
        || file.EndsWith(".m4v",StringComparison.OrdinalIgnoreCase);
    public static IEnumerable<InputEntry> Expand(IEnumerable<string> paths, Interrupt stop)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            stop.Check();
            string target = raw;
            Exception? unavailable = null;
            FileAttributes flags;
            try { target = Path.GetFullPath(raw); flags = File.GetAttributes(target); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { unavailable = e; flags = default; }
            if (unavailable != null)
            {
                if (seen.Add(target)) yield return new(target,Reports.Error(unavailable),
                    unavailable is FileNotFoundException or DirectoryNotFoundException && IsVideo(target));
                continue;
            }
            if (!flags.HasFlag(FileAttributes.Directory))
            {
                if (IsVideo(target) && seen.Add(target))
                    yield return new(target,flags.HasFlag(FileAttributes.ReparsePoint) ? "已跳过文件链接" : null);
                continue;
            }
            // The explicitly picked directory can be a mounted library. Never
            // follow a link encountered during recursive discovery.
            var stack = new Stack<string>();
            stack.Push(target);
            while (stack.TryPop(out var folder))
            {
                stop.Check();
                if (!visited.Add(Path.TrimEndingDirectorySeparator(folder))) continue;
                FileSystemInfo[]? contents = null;
                string? problem = null;
                try { contents = new DirectoryInfo(folder).GetFileSystemInfos(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = Reports.Error(e); }
                if (contents == null) { yield return new(folder,problem); continue; }
                Array.Sort(contents,(a,b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name,b.Name));
                foreach (var item in contents)
                {
                    stop.Check();
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (item is DirectoryInfo)
                    {
                        if (item.Name.StartsWith('$') || item.Name.Equals("System Volume Information",StringComparison.OrdinalIgnoreCase)
                            || item.Name.Equals(".fanhao-frame-order",StringComparison.OrdinalIgnoreCase)) continue;
                        stack.Push(item.FullName);
                    }
                    else if (IsVideo(item.Name) && !Path.GetFileNameWithoutExtension(item.Name).EndsWith(".帧序修复",StringComparison.OrdinalIgnoreCase)
                        && seen.Add(item.FullName)) yield return new(item.FullName);
                }
            }
        }
    }
}
