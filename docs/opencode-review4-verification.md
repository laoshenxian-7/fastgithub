# opencode 第四轮审查核实报告

- **被审报告**：`C:\Users\86157\Desktop\baogao4.md`（1 P1 + 8 P2 + 10 P3，共 19 条）
- **核实基线**：`fccf21c`（审查3修复）+ `3836656`（上游socket连上即死日志标记），构建 0 警告、36 测试全绿
- **核实方式**：Developer agent 逐条对照实际源码（只读，未改代码），行号以实际代码为准

## 汇总

- 19 条中 **17 条属实**，2 条部分属实（P2#5 影响面夸大、P3#7 实际不可达）
- 级别偏差：P2#5 建议降 P3、P2#8 建议降 P3、P3#7 建议忽略
- 与前三次的关系：**审查3修复引入 3 条**、**已知残留 4 条**、**全新问题 10 条**

## 与前三次审查的关系分类

### A. 审查3修复引入的新残留（3 条，应优先处理）

| # | 发现 | 关系 |
|---|---|---|
| P2#2 | 退出 2s 拿不到锁仍 Dispose `_opGate`/`_resolver`，后台流水线 finally 的 `Release()` 必然抛 ODE（被 UnobservedTaskException 吞），`RaiseStateChanged` 被跳过 | 审查3 P1 修复"2s 超时兜底"的直接残留——为避免死锁引入的权衡没做闭环 |
| P3#4 | preferred 分支与 verified 候选重复，坏窗口每次连接多等 1s | 审查3"GetPreferredIp 新鲜度"修复本意是避免过期 `_lastGood`，未意识到新鲜 `_lastGood` 已含在 verified 里 |
| P2#1 | 竞速清理对已取消的 `Task.Run` await 抛 OCE，赢家 socket 泄漏 + 假 FAILED | 审查3 只修了"落选 socket 释放"，没覆盖"整个竞速被外部取消"的 OCE 路径（触发条件报告描述有偏差：实为停止加速时正处竞速阶段，非线程池排队） |

### B. 已知残留 / 部分已修（4 条）

| # | 发现 | 关系 |
|---|---|---|
| P2#4 | 忙时体检降频（活跃≥2 每 30s 探 1 个 IP）与 5min 质量 TTL 失配，高峰整池过期退化为并发竞速爆发 | 审查2 降频让路修复的残留——降频后一轮 6min 仍超 5min TTL |
| P2#5 | 唯一 DoH 端点一次传输失败冷却 5min（3s 超时/5xx/JSON 抖动即冷却） | 审查2 #5 只修了 NXDOMAIN/NODATA 不冷却，单次传输抖动冷却未改；影响面小于报告描述（缓存内域名仍可解析），建议降 P3 |
| P3#6 | PAC 生成路径 1s 阻断式端口探测（BeginConnect+WaitOne） | 审查3 P3-8 已加 10s 缓存挡住重复探测，但单次 1s 阻塞仍在 |
| P3#7 | 冷却期全端点被跳过异常详情空串 | 审查2 #4 已加 LastFailureDetail 回填，正常路径闭环，极端不可达，建议忽略 |

### C. 全新问题（10 条）

| # | 级别 | 发现 |
|---|---|---|
| P1 | P1 | PAC 兜底把 `ProxyServer` 当单一 `host:port`：`http=host:port;https=host:port` 多协议写法被 `LastIndexOf(':')` 切出非法主机，探测必失败回落 DIRECT——企业按协议配代理（Internet 选项"高级"常见形态）时开启加速后所有非 GitHub 站点失联。**发布阻断级** |
| P2#3 | P2 | `RecoverIfStale` 不挂 `_opGate`，与启动自动开启/用户点开启交错写坏注册表（新旧端口相同时 Restore 用旧备份覆盖新 PAC；active.json 可能被清而注册表留 PAC） |
| P2#6 | P2 | PAC 兜底只看 `ProxyServer` 不看 `ProxyEnable`：原本用 PAC（ProxyEnable=0+AutoConfigUrl）的用户加速期间非 GitHub 流量一律 DIRECT 失联；代理已禁用但端口碰巧有监听则被套代理 |
| P2#7 | P2 | `StopAcceleratingCore` 非异常安全：`Restore()` 抛错则端口/体检线程/状态全不收尾，再次点关闭仍失败 |
| P3#1 | P3 | 每连接独占 32KB 池缓冲直到隧道结束（HeadReader 在 using 作用域存活），长连接（git clone/SSE）占数小时 |
| P3#2 | P3 | 请求行前空行/前导 CRLF 被当断连（RFC 9112 允许，判为 null 静默关闭） |
| P3#3 | P3 | 431 判定在缓冲压缩前：`_length >= _buffer.Length` 即置 headTooLarge，头总量未超也被拒（头恰 32KB 跨块到达误报） |
| P3#5 | P3 | `ShowMainWindow` 每次调用给同一窗口追加 Closed 处理器，lambda 累积 |
| P3#8 | P3 | `LocalProxy._ipPool` 每次 Start 重建，质量分与 `_lastGood` 不跨会话（建议像 DohResolver 共享实例；设计取舍非缺陷） |
| P3#9 | P3 | `OnStartup` 后台 `RecoverIfStale()` 没包 try，注册表异常 fault 整个后台任务，auto-start 被静默跳过（与 P2#3 同源） |

## 结论

- opencode 报告总体质量高，19 条无虚构；2 条部分属实均为影响面/可达性夸大
- **P1（多协议 ProxyServer 切分）是真正发布阻断**：企业按协议配代理环境下直接断非 GitHub 流量
- **P2#2、P3#4 是审查3修复引入的残留**，说明"死锁修复"和"新鲜度修复"都有未闭环的边角
- opencode 判 "patch is incorrect" 成立：构建与测试通过但这些问题不在测试覆盖内
- 安全结论（证书校验、白名单、日志脱敏）核实无误