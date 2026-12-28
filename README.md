# IceDesk

**Windows 磁盘空间监控与 Codex 任务悬浮窗** · Windows 10 / 11 x64 · .NET Framework 4.8 · 中文界面

[下载 Windows 便携版](https://github.com/ZLongLab/IceDesk/releases/latest) · [使用说明](使用说明.md) · [反馈问题](https://github.com/ZLongLab/IceDesk/issues)

当磁盘突然少了几个 GB，IceDesk 能帮你查出从哪次扫描开始、哪些目录占用变多了。使用 Codex 时，还可以单独打开一个小窗，查看正在运行、等待确认和已完成的任务。

## 快速开始

下载发行页里的 `IceDesk-*-win-x64.zip`，完整解压到当前用户可写的目录。两个组件可以独立运行，默认都不会添加登录启动项。

| 打开 | 用途 |
| --- | --- |
| `IceDesk.exe` | 打开磁盘面板，关闭窗口后继续在托盘采样 |
| `Codex.cmd` | 打开任务悬浮窗，等同于运行 `IceDesk.exe /codex` |
| `IceDesk.exe /disk /tray` | 仅在托盘运行磁盘监控，适合设为登录启动项 |

### 磁盘空间变化

![磁盘空间面板展示今日增长、目录大小排序和逐级查看明细](docs/Disk0.png)

- 扫描可用的 C、D 固定磁盘，支持今日、本周、较上次和历史趋势。首次扫描建立基线，第二次采样后才有变化可比较。
- 点击「明细」逐层查找增长来源。按盘显示实际可用空间，目录变化按文件逻辑大小估算，两者可能不同。
- 「空间检查」列出安装包、压缩包、大型缓存和重复文件。只有通过复核的重复文件才提供回收站操作，执行前需要确认。重要目录可以加入保护名单。

### Codex 任务悬浮窗

![Codex 任务悬浮窗展示待确认请求、计时和任务列表](docs/CodexWaiting.png)

从本机 Codex 会话记录识别任务状态。可以展开任务列表、切换紧凑模式、隐藏标题，或点击会话回到 Codex。完成提醒和长时间无进展提醒受 Windows 通知设置影响。任务识别和跳转依赖本机 Codex 版本与日志格式。

两张截图均由项目内的预览工具使用模拟数据生成。

## 数据与隐私

便携版默认将快照、设置与运行日志保存到程序旁的 `data` 文件夹。快照包含目录和候选文件路径，请勿公开上传。悬浮窗从本机 `%USERPROFILE%\.codex` 读取会话日志与索引。磁盘组件可以在未安装 Codex 的电脑上使用。

## 从源码构建

在 Windows x64 上安装 .NET Framework 4.8，使用 PowerShell 7 在仓库根目录运行以下命令。

~~~powershell
.\build.ps1
.\test.ps1
.\build\Preview.exe
~~~

`build.ps1` 编译并运行内置测试，生成 `dist` 发行文件。`test.ps1` 运行独立回归测试，覆盖会话状态、快照升级、异常重试与通知回调。预览工具使用模拟盘符与会话，默认输出到 `build\preview`。

直接从源码仓库的 `dist` 运行时，数据默认写入 `%LOCALAPPDATA%\IceDesk\dev-data`。制作便携版时请使用 [打包脚本](package.ps1)，只收录发行文件。
