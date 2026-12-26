# MP4FrameOrder 开发说明

[返回项目首页](../README.md) · [便携版](https://github.com/xincheng213618/MP4FrameOrder/releases/latest) · [MIT 许可证](../LICENSE)

工程使用 C#、WPF 和 .NET 10，目标平台为 Windows x64。可以直接打开 `FrameOrder.slnx`。以下命令均在本文件所在的 `源代码` 目录中使用 PowerShell 7 执行。

## 依赖与构建

- 编译需要 .NET 10 SDK 或可构建 `net10.0-windows` 的更新 SDK。
- 运行和回归测试需要 Windows x64 版 `ffprobe.exe`。最简单的方式是把便携版的整个 `组件` 文件夹放在仓库根目录，即 `源代码` 的同级目录。
- 仅回归测试需要在 `PATH` 中提供带 `libx264` 和 `libx265` 编码器的 `ffmpeg.exe`。可从 [FFmpeg 下载页](https://ffmpeg.org/download.html)选择 Windows 构建。

```powershell
dotnet build .\FrameOrder.slnx -c Release
ffmpeg -hide_banner -encoders | Select-String 'libx264|libx265'
dotnet run --project .\Tests\FrameOrder.Tests.csproj -c Release -- '..\组件\ffprobe.exe'
```

测试入口是控制台程序。它在系统临时目录生成合成视频，覆盖正常 B 帧、缺失 `ctts`、局部回退、短片头、索引或媒体损坏、同名副本保护、原位替换、暂停与取消、CSV 导出等场景。默认清理样片，调试时可以在命令末尾添加 `--keep`，第一行输出为样片目录。

## 生成独立程序

关闭仓库根目录中正在运行的应用，然后执行以下命令。

```powershell
.\Build.ps1
..\MP4帧序检查.exe
```

脚本将自包含的单文件应用发布到 `artifacts\publish`，再复制到仓库根目录并覆盖该处已有的同名程序。`-Runtime` 可指定 .NET 10 运行时的补丁版本。直接运行开发输出目录中的程序时，需在可执行文件旁放置相同的 `组件` 目录。应用只调用该目录下的 `ffprobe.exe`，不会在系统 `PATH` 中查找它。

## 单独构建 ffprobe

发布版使用未修改的 [FFmpeg 8.1.4 源码](https://github.com/xincheng213618/MP4FrameOrder/releases/download/v1.0.0/ffmpeg-8.1.4.tar.xz)。[构建工作流](../.github/workflows/ffprobe.yml)先核对源码 SHA-256，再通过 MinGW-w64 交叉编译 Windows x64 程序。该构建仅启用本地文件协议和 MOV / MP4 解封装，不包含 `ffmpeg.exe`。

在自己的 GitHub 仓库启用 Actions 后，选择 **Build Windows ffprobe → Run workflow**。下载并解压 `ffprobe-win-x64` 构建产物，把 `ffprobe.exe` 放入 `..\组件`。更换组件后请重新运行回归测试。对外分发时请保留对应的许可、构建参数和源码。

## 代码导航

| 入口 | 职责 |
| --- | --- |
| [App/MainWindow.xaml](App/MainWindow.xaml)、[App/Queue.cs](App/Queue.cs) | WPF 窗口、筛选、串行队列、暂停与恢复。载入上次任务后，修复前会重新检查文件。 |
| [Core/Probe.cs](Core/Probe.cs) | 读取解码后的帧 PTS，分段独立计数，去除起点相同的抽检段。 |
| [Core/Engine.cs](Core/Engine.cs) | 区分检查结果，协调临时写入、独立校验、复检与保存。 |
| [Core/Mp4Index.cs](Core/Mp4Index.cs)、[PictureOrder.cs](Core/PictureOrder.cs)、[Rebuild.cs](Core/Rebuild.cs) | 解析 MP4 索引与图像顺序，重建显示偏移表并调整编辑表。遇到帧头冲突、未证实的变速边界或损坏的数据会停止重建。 |
| [Core/MediaCopy.cs](Core/MediaCopy.cs)、[Storage.cs](Core/Storage.cs) | 校验复制区、索引及文件身份。副本禁止覆盖，原位替换前还要独立重读原片。 |
| [Tests/Program.cs](Tests/Program.cs)、[Regression.cs](Tests/Regression.cs) | 生成临时样片，验证音画数据、显示时间、异常处理和文件保护。 |
