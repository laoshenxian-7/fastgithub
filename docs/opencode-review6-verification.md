# 第六轮审查核实与修复（opencode）

核实对象：docs/baogao6.md 的 5 条结论，逐条对源码核实，全部属实，无误报无夸大。

## 修复内容（commit 见下）

1. [P2] 接受循环静默死亡 — LocalProxy.AcceptLoopAsync 增加 catch-all（!ct 取消时）：
   记 ConnectFailed 日志、退避 1s、continue 重试本轮 accept。监听 socket 不再
   静默绑死；停止路径（ct 取消 / ObjectDisposed）语义不变。
2. [P3] 预热注释与行为不符 — WarmUpAsync 实际只探每池头部 perCycle=3 个；
   注释（LinkHealthChecker + LocalProxy 两处）改为"先跑一轮体检头部候选，
   周期轮转补齐全池"。行为不变。
3. [P3] 异常日志 attempts 硬编码 1 — RelayAsync 加 AttemptCounter 持有者参数
   （异步方法不能用 out），内部计数（5 个批次 + 重连 IP 数）传出到 HandleAsync
   catch 的失败日志。CONNECT/普通 HTTP 两个调用点同步。
4. [P3] HandshakeDeath 依赖 zh-CN 系统文案 — UpstreamAbortSignature 中文 Contains
   改为 IsUpstreamReset()：沿 InnerException 链找 SocketException，
   SocketErrorCode ∈ {ConnectionReset(10054), ConnectionAborted(10053)}。
   枚举判定跨 locale，语义等价（我们自己拆隧道的异常同样命中，仍靠 2s 窗口区分）。
5. [P3] 子域握手死后白探主站静态段 — TryReconnectAfterHandshakeDeath 加
   isMainSite 守卫：子域名跳过本连接内重连（池借主站静态段、verified 恒空、
   回退候选注定白耗 3x1s）；子域 lastGood 死了由下次连接重新 DoH 解析自愈。

## 验证

- dotnet build FastGitHub.sln -c Release：0 错误
- dotnet test FastGitHub.Tests：74/74 通过（2m6s）
- 运行实例功能正常（代理监听、pump 路径工作；上游网络窗口仍阻断属环境问题）