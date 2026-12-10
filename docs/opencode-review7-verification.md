# 第七轮审查核实与修复（opencode）

核实对象：docs/baogao7.md 的 5 条 P3 结论，逐条对源码核实，全部属实，无误报。

## 修复内容

1. [P3] 重连成功的 IP 不记 good — RecordGood 提取为辅助方法（含主站 IsVerifiedFresh
   门槛语义），重连接管后对新 IP 补记。门槛语义不变：体检 verified 列表里的 IP
   （有新鲜质量记录）会被记录；无质量记录的池 IP 仍不钉 lastGood（保持原设计保守语义）。
2. [P3] 重连抛异常时旧 upstream 泄漏 — 重连调用包内层 try/catch：逃逸异常先
   upstream.Dispose() 再上抛，socket 不再等 GC finalizer。
3. [P3] 同分钟两次 2MB 轮转截断 — RollLocked 文件名冲突时追加 -1/-2 序号；
   access-*.log 清理 glob 仍覆盖带序号文件。
4. [P3] OnExit 无 try/finally — Acceleration.Dispose() 包 try，托盘/mutex 清理
   移入 finally：Dispose 内部还原注册表抛异常时托盘图标不再残留到重启。
5. [P3] 竞速未排除刚失败的 preferred — 竞速名单过滤掉 preferred（lastGood 排最前，
   刚连不通，留着只虚高 attempts）；空名单安全（ConnectUpstreamRaceAsync 空表返回 null）。

## 非缺陷观察点（本轮不动）

- DohResolver 缓存满 512 整表清空 → LRU 淘汰（平滑度优化，非缺陷）
- HandleAsync catch 记纯客户端中止为 FAILED（日志噪声）
- WriteRawAsync 写响应不带 ct（行为正确）

## 验证

- dotnet build FastGitHub.sln -c Release：0 错误（仅 Harness 预先存在的 SYSLIB0014 过时警告）
- dotnet test FastGitHub.Tests：74/74 通过（2m1s）