# FlowScope 2

Windows x64 进程资源监控工具。它用 ETW 跟踪物理磁盘读写、TCP/UDP 收发和图形应用的画面提交间隔，并通过进程快照计算 CPU 占用。可以在同一时间段内查看慢帧、磁盘延迟、文件路径和网络对端。

**隐私提示**　默认模式会把文件路径、远程 IP 和端口写入本地 SQLite。只需要进程汇总时，使用 `--private` 启动。程序不上传监控数据。分享 CSV 前请检查进程名、路径和地址。

## 从源码开始

需要 64 位 Windows、.NET Framework 4.8、系统自带的 `winsqlite3.dll` 和 Windows PowerShell。无需 NuGet 包或 Visual Studio。下载或克隆本仓库后，在仓库根目录执行以下命令。

```powershell
powershell.exe -NoProfile -File .\src\Build.ps1 -Tests
.\Tests.exe
.\FlowScope2.exe --private
```

构建和离线测试不需要管理员权限。启动采集时会弹出 Windows 提权请求，取消后可以浏览历史记录。若 Windows 阻止执行下载的脚本，请先审阅 [Build.ps1](src/Build.ps1)，再按本机的 PowerShell 策略运行。

| 启动方式 | 用途 |
| --- | --- |
| `.\FlowScope2.exe` | 采集进程、路径、对端、CPU、磁盘延迟和帧时间 |
| `.\FlowScope2.exe --private` 或 `OnlySummary.cmd` | 跳过路径和网络对端，不删除已有记录 |
| `.\FlowScope2.exe --history` 或 `ViewHistory.cmd` | 不启动采集，查看已保存的历史 |
| `.\FlowScope2.exe --tray` | 开始采集后隐藏窗口，可与 `--private` 一起使用 |

实时面板约每 2 秒更新，每分钟写入一次。最小化后继续采集，退出时保存最后一个周期。数据库位于 `%LOCALAPPDATA%\FlowScope\activity-v2.sqlite`。进程汇总保留 30 天，路径和对端明细保留 7 天。

## 从慢帧查到同一分钟的磁盘活动

1. 在「游戏帧时间」中查找目标进程。双击进程打开逐帧快照，查看 P99、最长间隔和慢帧发生时间。
2. 切换到历史范围，双击「峰值时间」定位相应采集周期。清除进程筛选后，切换到「磁盘延迟」和「文件路径」查看同一时期的其他进程。
3. 在需要的页面分别导出 CSV。时间重合只能作为排查线索，无法单独证明哪次读写引起了卡顿。

帧时间使用 DXGI / D3D9 相邻 Present 提交起点计算。实际显示帧率可能不同。逐帧快照在内存中保存最近 120 秒，全机最多 60,000 条。下图使用模拟数据，橙色表示超过 33.333 毫秒的帧间隔。

![模拟数据中的逐帧间隔曲线与慢帧列表](docs/frame-inspector.png)

## 文档与测试

- [使用指南](docs/usage.md) 说明页面、筛选、数据保留和故障排查。
- [开发指南](docs/architecture.md) 介绍事件解析、线程分工、统计边界和修改后的验证步骤。
- [数据库与 CSV 字段](docs/data-model.md) 提供单位换算、汇总公式和可直接运行的只读 SQL 示例。
- [离线测试](src/Tests.cs) 覆盖合成事件、生命周期、隐私模式、时间定位、清理与导出。
- [本机集成测试](src/LiveTest.cs) 需要管理员权限并临时采集全机事件。运行前请先退出正在采集的 FlowScope 2。

仓库只保留可构建源码、启动脚本、文档和模拟示例图。构建生成的程序、数据库、日志和个人监控报告均不纳入版本控制。

## 开源许可

FlowScope 的源码和随附文档采用 [MIT 许可证](LICENSE)。你可以使用、修改、分发和商用，也可以将它集成到闭源项目中。分发本软件的副本或实质性部分时，请保留版权声明和许可声明。软件按现状提供，不附带任何担保。
