# opencode 第二次审查报告逐条核实（对比清单）

- 日期：2026-12-09
- 审查对象：修复 13 条后的最新代码（commit 75850c8 之后）
- 报告来源：opencode，报告原文 `C:\Users\86157\Desktop\baogao2.md`
- 核实方式：逐条对照实际源码（`nl -ba` 核对行号）

## 结论

15 条发现：**14 条属实，1 条部分属实**（#4 机制描述有误——`PumpAsync` 的写其实已接 `pumpCts.Token`（519 行），写是可取消的；且读有 60s 空闲超时，handler 最多被占 60s 级而非永久挂死。真实残留仅是"写无独立超时"，降级为顺手修）。行号全部准确。**P1（#1）是我方 75850c8 修复的直接副作用**：池候选提前是对的，但 TCP-only 就 MarkGood 把关不严。同意报告 "patch is incorrect"。

## P1（1 条）

| # | 文件:行 | 报告说法 | 实际核实 | 结论 |
|---|---|---|---|---|
| 1 | LocalProxy.cs:253-256, 298-301 | 池候选只验证 TCP 就 MarkGood，Pages CDN IP（185.199.108/109.153）会被钉死为 `_lastGood` | 池候选只走 `ConnectUpstreamAsync`（纯 TCP），TCP 连通即 `MarkGood`。185.199.108/109.153 确实在候选池（GitHubIpPool.cs:19-20），健康检查注释自认是"握手能过但 404"的 CDN 地址。阻断时段 web 段全断、CDN 可连时钉死，`GetCandidates` 把 `_lastGood` 排第一不自愈 | ✅ 属实，P1 |

## P2（5 条）

| # | 文件:行 | 报告说法 | 实际核实 | 结论 |
|---|---|---|---|---|
| 2 | LocalProxy.cs:545-554 | ConnectUpstreamAsync 失败不释放 TcpClient | 547 行 `var tcp = NewTcpClient();` 无 `using`，catch 只 `continue`，失败 socket 等 GC 终结器 | ✅ 属实 |
| 3 | LocalProxy.cs:253-256, 531-548 | 主站串行试 14 个候选，最坏 14s+；verified/preferred 的 IP 在池候选里重复再试 | foreach 串行、每 IP 1s 超时；verified/preferred 的 IP 确实会与池候选重复尝试 | ✅ 属实 |
| 4 | LocalProxy.cs:342-347, 519 | Pump 写不受取消约束，WhenAll 永久挂住 | **部分不属实**：519 行 `sink.WriteAsync(..., ct)` 的 ct 即 `pumpCts.Token`（343-344 传入），写**是**可取消的；读有 60s 空闲超时，WhenAny 最迟 60s 内返回。残留仅"写无独立超时" | ⚠️ 部分属实（降级为顺手修） |
| 5 | DohResolver.cs:126-147 | NXDOMAIN 与端点故障不分，一次抖动冷却唯一端点 5 分钟 | `Answer` 缺失（合法无记录）与传输异常同路径 → `MarkFailed` 5min；内置仅 AliDNS，冷却期跳过 → 504 | ✅ 属实 |
| 6 | LinkHealthChecker.cs:126-135 | 有活跃隧道时体检永久让路，质量分 5 分钟全过期 | `_isBusy()` 直接 return 且 `_round` 不递增（131 行在 busy 检查后）；keep-alive 隧道常驻时 tick 全跳过，5 分钟后 `GetVerifiedCandidates()` 恒空 | ✅ 属实，与 #1 叠加放大 |

## P3（9 条）

| # | 文件:行 | 报告说法 | 实际核实 | 结论 |
|---|---|---|---|---|
| 7 | GitHubIpPool.cs:46-54 | GetCandidates 无条件把 `_lastGood` 排第一，无视质量分 | 46-49 行无条件 `list.Add(_lastGood)`，`ScoreOf` 排序对它不生效；`ReportQuality(false)` 只清 `_quality` 不清 `_lastGood` | ✅ 属实 |
| 8 | LocalProxy.cs:316-330, 589 | 头 Latin1 解码 + ASCII 重编码，非 ASCII 字节变 `?` | HeadReader 用 Latin1（414 行），WriteRawAsync 用 ASCII（589 行）；仅非 CONNECT 路径受影响 | ✅ 属实 |
| 9 | LocalProxy.cs:345-347 | 任一方向结束即取消另一方向，半关闭被截断 | WhenAny 后立即 Cancel，无单向 EOF 续传 | ✅ 属实 |
| 10 | LocalProxy.cs:169-177 | CONNECT 不校验目标，本机进程可当通用 TCP 中转 | CONNECT 分支只 `TryParseHostPort`，无 GitHub 域名白名单（仅监听 127.0.0.1 限制爆炸半径） | ✅ 属实 |
| 11 | AccelerationService.cs:163-181, 206-214 | 崩溃护栏不释放代理监听/定时器 | `RestoreSystemState` 只还原注册表 + 置 `IsAccelerating=false`；`Dispose` 因此跳过 `StopAccelerating`，`_proxy` 永不释放 | ✅ 属实 |
| 12 | AccelerationService.cs:64-67, 96-99 | Exchange 静默丢弃请求，启动自动开启期间的"关闭"被吞 | 丢弃无排队无反馈；启动自动开启运行时用户点关闭，App 见 `IsAccelerating=false` 又调 Start，被丢弃 | ✅ 属实 |
| 13 | DohResolver.cs:83-101 | 同域名并发解析无请求合并 | 缓存检查与查询之间无 in-flight 合并，6-10 条并发 CONNECT 各发一次查询 | ✅ 属实 |
| 14 | DohResolver.cs:52-54 | 顶部残留半截注释 | `<summary>` 只有一句"GitHub 官方经典 IPv4 段…不可达，"未闭合，紧贴 `_clientFactory` 字段 | ✅ 属实 |
| 15 | LocalProxy.cs:570-576 | PAC 非 GitHub 一律 DIRECT，绕过用户原有手动代理 | 非 GitHub 返回 `DIRECT`；`ProxyConfigurator.Enable` 写 `Enable=0`——公司代理环境开加速后其它站点失联，与 README 承诺相悖 | ✅ 属实 |

## 修复方案（优先级）

- **#1（P1）**：候选池移除 185.199.108/109.153（Pages CDN 非 web 段）；MarkGood 仅限已通过体检的 IP（`_quality` 里有新鲜记录）
- **#6**：isBusy 阈值改为活跃连接 ≥2 才让路；`_round++` 移到 busy 检查之前（让路期间轮换继续）
- **#2**：`using var tcp`
- **#3**：池候选尝试数封顶（如前 6 个）
- **#5**：QueryAsync 检查应答 Status，Status==3（NXDOMAIN）按合法无记录返回空、不冷却端点
- **#4**：PumpAsync 写方向加独立空闲超时
- **#7**：GetCandidates 仅在 `_quality` 新鲜时才把 `_lastGood` 排第一
- **#8**：WriteRawAsync 改 Latin1 编码
- **#9**：单向 EOF 后不立即取消，等另一方向自然结束（有空闲超时兜底）
- **#10**：CONNECT 目标加 GitHub 域名白名单
- **#11**：RestoreSystemState + Dispose 都释放 `_proxy`
- **#12**：SemaphoreSlim 串行化替代 Exchange 丢弃
- **#13**：按 host 单飞合并并发 DoH 查询
- **#14**：删残留注释
- **#15**：PAC 非 GitHub 兜底返回原 ProxyServer（若非空）
