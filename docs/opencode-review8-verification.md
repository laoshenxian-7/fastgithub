# 第八轮审查核实与修复（opencode）

核实对象：docs/baogao8.md 的 8 条结论，逐条对源码核实，全部属实，无误报。

## 修复内容（4 条）

1. [P3] 非 443 CONNECT 丢 leftover — 预写条件去掉 port == 443：所有端口的 CONNECT
   都把 leftover 预写给上游（写成功才回 200）。非 443 无换 IP 重连（守卫在
   TryReconnectAfterHandshakeDeath 内），写失败按 HandshakeDeath 记日志收尾。
2. [P3] 本地错误路径误记 FAILED — HandleAsync catch 加 attempts.Value > 0 门槛：
   只记 relay 阶段（已试过连接批）的故障；431/403/400/PAC 写入失败（客户端发
   畸形请求后立刻断开）不再误记，更不会被 ConnectionReset 签名 + 极短耗时误分类
   成 HandshakeDeath。
3. [P3] 逐行显式 Flush — 核实为伪收益，撤销：日志只记失败/慢/换 IP，频率低，
   syscall 代价可忽略；Flush 换来失败风暴时 tail 日志实时可见。测试契约（写完
   立即可读）也依赖它。已加注释固化决策。
4. [P3] AtomicWrite 残留 .tmp — 写入/替换失败时先 File.Delete(tmp) 再上抛，
   不留截断垃圾文件；调用方（ActiveStateFile.Write）照常回退 LegacyPath。

## 未修（4 条，评估后不动）

- GetCandidates 每次重排：11 个 IP 的 LINQ 排序开销可忽略，脏标记缓存引入状态
  复杂度不值。
- _pools 只增不减：LRU 淘汰动池生命周期，浏览器长期运行的池数增长缓慢，
  收益/风险不成比例。
- IsPacServable 同步阻塞：风格改造，无功能收益。
- Dispose/_opGate 竞态：窗口趋近于零且进程正在退出，托管资源由 OS 兜底。

## 验证

- dotnet build FastGitHub.sln -c Release：0 错误
- dotnet test FastGitHub.Tests：74/74 通过（2m1s）