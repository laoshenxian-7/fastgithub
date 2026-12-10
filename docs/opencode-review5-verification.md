# opencode 第五轮审查核实报告

- **被审报告**：`docs/baogao5.md`（2 P2 + 2 P3，共 4 条）
- **核实基线**：`95cb55f`（第四轮 18 条修复后），构建 0 警告、51 测试全绿
- **核实方式**：Developer agent 逐条对照源码 + git diff 对照第四轮前后 + 60 tick 轮换仿真（只读，未改代码）

## 汇总

**4 条全部属实**，级别评估全部合理。与前四轮的关系：**全部与前几轮修复相关**——1 条第四轮回归、1 条第三轮残留、1 条第四轮新特性内部缺陷、1 条第四轮加固副作用。

| # | 发现 | 属实 | 级别 | 与前轮关系 |
|---|---|---|---|---|
| P2-1 | `GetProbeTargets` 忙时漏探 1/3 候选 | ✅ | P2 合理 | **第四轮 stride 解耦修复引入的回归** |
| P2-2 | 竞速落选者 socket 泄漏竞态（检查-then-await 窗口） | ✅ | P2 成立偏上限 | 第三轮修复残留 |
| P3-1 | 半开探测 OrderByDescending 挑"冷却最深"与注释相反；空端点列表 First() 抛异常 | ✅ | P3 恰当（生产影响≈0） | 第四轮半开探测新特性内部缺陷 |
| P3-2 | Dispose 在 `_proxy==null`/超时路径跳过 `_resolver`/`_opGate` 释放 | ✅ | P3 恰当（纯托管资源，进程退出回收） | 第四轮 Dispose 加固副作用 |

## 关键细节

### P2-1 忙时漏探（回归，最重要）
- 忙时实参 `count=BusyPerCycle=2`、`stride=_perCycle=3`、N=12：`start=(round*3)%12` 取 0,3,6,9，窗口 [start,start+1] 覆盖 {0,1}/{3,4}/{6,7}/{9,10}——**位置 2/5/8/11 永久黑窗**
- 第四轮修复前：忙时 take=1/step=1 全覆盖；修复后只覆盖 8/12
- 60 tick 仿真量化：至少 1 个 IP 一次不被探（`192.30.255.113`），最坏 4 个 IP 饿死；8 个"快 IP"被重复探 13-15 次/60 tick；**60/60 tick 池内始终有过期项**——第四轮"高峰整池不过期"目标在持续忙时下未达成
- 现有测试只覆盖 count==stride==3，未覆盖 count≠stride
- 主控代码质量审查时只验了 TTL 数学（一轮 2min<6min），**漏验轮换覆盖数学**——这是审查失职，本报告补上

### P2-2 落选者泄漏竞态
- `raceCts.Cancel()` 只中断仍在 ConnectAsync 中的任务；已连上但任务状态机 continuation 未跑（或取消后握手仍在途）的落选者错过 `IsCompleted` 检查，活 TcpClient 随任务成垃圾，等 finalizer 回收
- 网络通畅、多候选 RTT 接近时几乎每次竞速都可能命中
- 修复方向：`await Task.WhenAll(remaining)` 后逐任务取 Client 释放（Canceled 任务 catch OCE）

### P3-1 半开探测选端方向
- `OrderByDescending(CoolDownRemaining).First()` 取的是剩余冷却**最长**的端点，与两处注释"冷却最浅"相反
- 生产仅 AliDNS 单端点，深浅无差异，行为正确；空端点列表（测试路径）会抛 InvalidOperationException

### P3-2 Dispose 条件跳过
- `_resolver.Dispose()`/`_opGate.Dispose()` 只在 `_proxy!=null` 且 2s 拿到锁的分支内执行
- `_proxy==null` 路径（开过→停过→退出）本可安全释放，被超时兜底写法一并跳过；纯托管资源、唯一调用点是 App.OnExit、进程随即退出——无实际后果

## 结论

- 报告 "patch is incorrect" 成立：两条 P2 均真实可复现，其中 P2-1 是第四轮自己引入的回归
- 修复优先级：P2-1（回归+自愈受损）> P2-2（泄漏竞态）> P3-1（方向+空表崩溃）> P3-2（可忽略级）
- 报告未列入的确认项（证书校验/PAC 还原/日志字段/异步线程安全）与抽查源码一致