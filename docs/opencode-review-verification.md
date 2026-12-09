# opencode 审查报告逐条核实（对比清单）

- 日期：2026-12-09
- 审查对象：`src/FastGitHub/`（Engine / Shell / Config / App.xaml.cs）
- 报告来源：opencode，报告原文 `C:\Users\86157\Desktop\baogao.md`
- 核实方式：逐条对照实际源码（`nl -ba` 核对行号），未修改任何代码

## 结论

13 条发现全部属实，报告引用的行号基本准确（唯一小出入：`AccelerationService.cs` 实际在 `Shell/` 下，报告未写路径）。未发现报告漏掉或夸大/缩小的条目。整体正确性判断：同意报告 "patch is incorrect"，但更精确的表述是「存在可复现的正确性缺陷，未达无 bug 标准，但不阻断发布」（3 条 P2 缺陷都不在 GitHub 主链路 CONNECT/HTTPS 上）。

## P2（3 条，全属实）

| # | 文件:行 | 报告说法 | 实际核实 | 结论 |
|---|---|---|---|---|
| 1 | LocalProxy.cs:143-146, 337-361, 193 | 非 CONNECT 请求头后的已读字节被丢弃，body 被截断 | `ReadRequestHeadAsync`(146) 只取 requestLine/headers；`HeadReader` 块状读，`ReadLineAsync`(415) 把 `_consumed` 推到 `found+1`，但 `_buffer[_consumed.._length]` 剩余字节（POST body / CONNECT 后的 ClientHello）在 `RelayAsync`(193) 无任何转发或交给 `PumpAsync`(327)；`using var _head`(144) 直接还回 ArrayPool。头和 body 同块必丢数据 | ✅ 属实 |
| 2 | LinkHealthChecker.cs:138-147 | TLS 握手超时未生效，慢握手误判不可用 | (139-140) 用不带 CancellationToken 的 `AuthenticateAsClientAsync` 重载，`cts.CancelAfter(_tlsTimeout)`(138) 对握手无效；握手挂住时 `_running` 恒 true（71 置位，95 才清），每 30s tick 全被 67-70 跳过，体检循环停摆；3s 后令牌照样取消，`ssl.WriteAsync(...,cts.Token)`(144) 抛异常被 177 catch 吞掉 → `ReportQuality(false)` | ✅ 属实 |
| 3 | LocalProxy.cs:572-574（调用点 249） | 系统 DNS 无超时，坏网络下每连接干等 | `Dns.GetHostAddressesAsync(host, ct)`(574) 只挂全局 ct，未套 `CancelAfter`；注释标"快路径"但坏网下最慢 | ✅ 属实 |

## P3（10 条，全属实）

| # | 文件:行 | 报告说法 | 实际核实 | 结论 |
|---|---|---|---|---|
| 4 | DohResolver.cs:137-141, 144, 277-291 | 全端点失败冷却 5 分钟，冷却期异常详情为空 | `_failureCooldown`=5min(70)；BuiltIn 仅 AliDNS(42)；`allTargetsFailed`→`MarkFailed`(137-141)；冷却期 `IsFailed`(104-107) 直接 continue，`failures` 空，144 抛 `DohResolveException` 详情空串；LocalProxy(270) 又吞掉 | ✅ 属实 |
| 5 | DohResolver.cs:227-233 | DoH 查询不收取消令牌 | `SendAsync(request)`(227)、`ReadAsStringAsync()`(233) 均未传 ct，取消只在 112 端点间检查一次 | ✅ 属实 |
| 6 | LocalProxy.cs:413 | `_buffer[found-1]` 首字节 LF 越界 | `_buffer[found-1]`，`found==0` 访问 `_buffer[-1]` 抛 `IndexOutOfRangeException`，被 196 catch-all 吞掉 → 断连无 400 | ✅ 属实 |
| 7 | LinkHealthChecker.cs:147-152 | 体检只读一次解析状态行，拆包误判 | (147) 单次 `ReadAsync`，(148) `read<12` 判失败；(155-156) 半行不以 `HTTP/` 开头也判失败 | ✅ 属实 |
| 8 | MainWindow.xaml.cs:92-98（互斥 AccelerationService.cs:64-67,96-99） | 开关失败界面显示相反状态 | (92-98) 失败分支硬编码 `IsChecked=false`/「开启加速」/「未加速」，不区分开/关失败；`Shell/AccelerationService.cs`(64-67,96-99) `Interlocked.Exchange` 静默丢弃第二次操作 | ✅ 属实 |
| 9 | ProxyConfigurator.cs:83-87 | 残留自家 PAC 被当作用户原值 | `_original ??= _store.Read()`(83) 无归属判断；active.json 丢失而注册表仍自家 PAC 时，备份存自家 PAC，`Restore()`(95) 归属判断认为"还是我们的" | ✅ 属实 |
| 10 | ProxyConfigurator.cs:126-135, AppSettings.cs:38-43 | `active.json`/`settings.json` 非原子写入 | (134) `File.WriteAllText` 直接覆盖，中途被杀留截断 JSON，`TryRead()`/`Load()` 静默回退默认值 | ✅ 属实 |
| 11 | TrayIcon.cs:96-99, MainWindow.xaml.cs:27-32 | 主窗口重建泄漏 HICON | (98) `Icon.FromHandle(bitmap.GetHicon())` 不拥有 HICON，`Dispose()` 不 `DestroyIcon`；MainWindow 每次构造(27-32)都新建 | ✅ 属实 |
| 12 | ConnectivityProbe.cs:41-43, 106-108 | `ConnectivityProbe` 死代码且吞取消异常 | src 全库无任何调用方（仅 `tests/.../ConnectivityProbeTests.cs` 引用）；`DirectConnector`/`AcceleratedConnector` `catch(Exception)`(62-64,106-108) 吞 `OperationCanceledException`；README:35 仍写「连通性检测」 | ✅ 属实 |
| 13 | DohHttpClient.cs:22 | DoH 连接池寿命=超时，每次重建握手 | `PooledConnectionLifetime = Timeout`(22)，`Timeout`=3s(11)，每 2 分钟查询池必然过期 | ✅ 属实 |

## 修复建议（按报告原文）

1. #1：头读完后把剩余字节先写进上游，或让 `PumpAsync` 从这段缓冲起手。
2. #2：改用 `AuthenticateAsClientAsync(SslClientAuthenticationOptions, ct)` 重载，TCP/TLS/HTTP 三段独立超时令牌。
3. #3：给系统 DNS 1–2s 独立超时，超时直接落到 DoH。
4. #4：冷却期内不重试但保留错误详情。
5. #5：把 `ct` 透传到 `QueryAsync`。
6. #6：`found > 0` 时才回看 `\r`。
7. #7：循环读到出现 `\r\n` 或超时再解析状态码。
8. #8：操作期间禁用开关，失败分支同样走 `SyncFromService()`。
9. #9：Enable 时识别 `127.0.0.1` + `/proxy.pac` 形态并按空值处理。
10. #10：写临时文件后 `File.Replace`/`File.Move`。
11. #11：`CreateIcon` 内 `DestroyIcon` 后 `new Icon(handle, size)` 拷贝，或缓存成静态只建一次。
12. #12：接回界面或删掉（推荐删掉：无 UI 调用方，README 入口是假功能）。
13. #13：`PooledConnectionLifetime` 设分钟级（2–5 分钟），`ConnectTimeout` 已单独兜建连。
