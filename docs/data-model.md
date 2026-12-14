# 数据库与 CSV 字段

[项目首页](../README.md) · [开发指南](architecture.md) · [存储实现](../src/Store.cs)

## 表与时间

数据库位于 `%LOCALAPPDATA%\FlowScope\activity-v2.sqlite`。读取正在采集的数据时请用支持 WAL 的只读客户端。若要复制数据库，请先退出程序，备份整个目录。分享前检查其中的路径、进程名和网络地址。

- `periods` 每个已提交周期一行。主键 `id` 连接 `samples.period_id`。起止时间 `begin_ms`、`end_ms` 为 Unix 毫秒。正常周期约一分钟，停止时可能更短。
- `lost`、`buffers`、`bad` 分别记录周期新增的事件丢失、缓冲区丢失、解析异常次数。请从周期表求和，避免重复计数。
- `capacity` 为周期毫秒数 × 10,000 × 逻辑处理器数。它与 `samples.cpu` 均用 100 纳秒为单位。没有有效 CPU 差值的进程可能呈现零值。
- `details` 为 1 表示该周期启用了仍在保留期内的明细记录。仅汇总模式或清理后为 0。该标志不能保证每个文件都能解析出路径。
- `samples` 的联合主键是 `(period_id, kind, instance, target)`。删除一个周期会级联删除样本。历史范围以 `start < end_ms <= end` 选取。定位单个时刻采用 `begin_ms <= point < end_ms`，不会跨过采集空档。

| kind | 行的含义 | target | 查询用途 |
| --- | --- | --- | --- |
| 0 | 进程实例汇总 | 空字符串 | 全机总量、各进程排行、CPU 与帧时间 |
| 1 | 文件明细 | 路径、未解析标记或其他文件 | 分解物理磁盘读写 |
| 2 | 对端明细 | 协议和 IP、端口，或汇总标记 | 分解网络收发 |

**不要把三种行一起求和。** 明细重复表示进程汇总里的相同字节数。明细按每个周期的全机字节量选前 128 项，文件与对端各自排序，其余按进程合并。进程汇总保留 30 天，明细保留 7 天，清理随采集写入触发。

## 列和单位

| SQLite 字段 | CSV 列 | 含义 |
| --- | --- | --- |
| begin_ms、end_ms | StartUTC、EndUTC | UTC 周期边界，CSV 为 ISO 8601 时间 |
| instance、pid、name | Instance、PID、Process | 进程实例、系统 PID、进程名。PID 为 -1 代表未归属 |
| rd、wr | DiskReadBytes、DiskWriteBytes | 物理磁盘读取、写入字节数 |
| rx、tx | ReceiveBytes、SendBytes | TCP 与 UDP 收发字节数 |
| cpu | CpuSeconds、CpuPercent | 秒数为 cpu ÷ 10⁷，百分比为 100 × cpu ÷ capacity |
| ops、io | DiskTimedOps、DiskAvgMs | 有效计时次数、延迟微秒总和。平均毫秒为 io ÷ ops ÷ 1,000 |
| imax、itime | DiskMaxMs、DiskMaxUTC | 最长 I/O 微秒值及其 UTC FILETIME 时间戳，导出时转为毫秒与 ISO 时间 |
| frames、frametime | FrameIntervals、PresentFPS、FrameAvgMs | 有效间隔数和间隔微秒总和。提交频率为 10⁶ × frames ÷ frametime |
| fmax、ftime、slow | FrameMaxMs、FrameMaxUTC、FramesOver33ms | 最大间隔微秒值、对应的 UTC FILETIME、超过 33,333 微秒的间隔数 |
| target | FilePath 或 Peer | 仅对应的明细 CSV 包含。IPv6 地址以方括号区分地址和端口 |
| lost、buffers、bad | PeriodLostEvents、PeriodLostBuffers、PeriodParseErrors | 每周期重复在各行的健康计数，按周期去重后再统计 |

逐帧快照单独导出 `PresentUTC,Instance,PID,Process,Stream,FrameMs`。Stream 是采集器生成的交换链编号，仅在本次采集内有意义。逐帧记录不写入 SQLite。导出文本使用带 BOM 的 UTF-8，数值使用小数点。没有有效样本时平均延迟或 FPS 为空。

## 只读查询示例

**按进程实例统计最近一小时的磁盘读写和加权平均延迟。** 以下查询以数据库最后一个周期为准，便于检查离线副本。

```sql
SELECT s.name, s.pid, s.instance,
       ROUND(SUM(s.rd) / 1048576.0, 2) AS read_mib,
       ROUND(SUM(s.wr) / 1048576.0, 2) AS write_mib,
       ROUND(SUM(s.io) / NULLIF(SUM(s.ops), 0) / 1000.0, 3) AS avg_ms
FROM samples AS s JOIN periods AS p ON p.id = s.period_id
WHERE s.kind = 0
  AND p.end_ms > (SELECT MAX(end_ms) - 3600000 FROM periods)
GROUP BY s.instance, s.pid, s.name
ORDER BY SUM(s.rd + s.wr) DESC
LIMIT 20
```

**查找最长提交间隔所在周期内写入最多的文件。** 先选出有帧数据且保留了明细的周期。如果该周期没有文件写入，结果可能为空。

```sql
WITH peak AS (
    SELECT s.period_id, s.name AS app, s.fmax
    FROM samples AS s JOIN periods AS p ON p.id = s.period_id
    WHERE s.kind = 0 AND s.frames > 0 AND p.details = 1
    ORDER BY s.fmax DESC, p.end_ms DESC
    LIMIT 1
)
SELECT peak.app, peak.fmax / 1000.0 AS max_frame_ms,
       f.name AS writer, f.target, f.wr AS write_bytes
FROM peak JOIN samples AS f ON f.period_id = peak.period_id
WHERE f.kind = 1 AND f.wr > 0
ORDER BY f.wr DESC
LIMIT 10
```

**如何解释结果。** 周期由事件到达采集器的时间划分，峰值时间戳取自事件本身。遇到 ETW 缓冲延迟时应复查相邻周期。跨周期求平均时分别累加分子、分母。用历史 CPU 百分比时，分母应包含整个查询范围的所有周期，即使目标进程只在部分周期内有记录。
