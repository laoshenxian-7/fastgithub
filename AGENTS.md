# AGENTS.md

Windows 11 系统托盘小工具（WPF + WinForms，net8.0-windows）：本机 127.0.0.1 回环代理 + 写 HKCU 自动代理 PAC，把 GitHub 流量分流到本地代理加速。

`README.md` 是行为的权威文档。改了行为就同步改 README（提交历史里的 `docs:` 提交就是干这个的）。

## Git 工作流

- 改动在独立分支/worktree 上做，验证（单测+冒烟）通过后**只提交，不推送**——推送远程必须用户明确要求。
- 用户说"同步到主项目"= 把工作分支合并到本地 main，**不是推远程**。两件事分开：合并到 main 由用户这句话触发，推送永远等用户单独开口。
- 已发生的误推不 force push 回退（内容正确、只是提前），但要记录失误防止再犯。

## 命令

`dotnet` 不在 PATH 上，在 `D:\workPrograms\dotnet\dotnet.exe`（README 写的是 Git Bash 路径 `/d/workPrograms/...`，Windows 下用后者）。

```powershell
& D:\workPrograms\dotnet\dotnet.exe build FastGitHub.sln -c Release --nologo

& D:\workPrograms\dotnet\dotnet.exe test tests\FastGitHub.Tests\FastGitHub.Tests.csproj -c Release --nologo
```

- 单测**离线安全**：注册表走 `ISystemProxyStore` 的 FakeStore，DoH 走 fake `HttpMessageHandler`，只碰 127.0.0.1。可直接跑。
- 慢的根源很集中，别以为是整个套件都慢：56 个测试里 54 个中位约 1ms，只有两个**普通 HTTP 转发**测试（`Plain_http_request_is_forwarded_to_original_host`、`Plain_http_request_forwards_body_read_in_same_segment`）各烧掉整整一个 `LocalProxy` 默认 `_idleTimeout`=60s（`LocalProxy.cs:61`），所以全套约 2 分钟。别去"优化"这个时长——那 60s 是生产默认值，动它等于改行为。
- 发布前先清 `src/FastGitHub/bin`、`obj`（README 一直这么做，否则单文件里嵌的是旧 dll）：
  ```powershell
  Remove-Item -Recurse -Force src\FastGitHub\bin, src\FastGitHub\obj
  & D:\workPrograms\dotnet\dotnet.exe publish src\FastGitHub\FastGitHub.csproj -c Release -r win-x64 -o publish -p:PublishSingleFile=true --nologo
  ```
  框架依赖版（~240 KB）加 `--self-contained false` 并把 `-o` 改成 `publish-fdd`，打包前连 `publish-fdd` 一起清。
- Git Bash 里 `-p:` 会写成 `/p:` 然后被当成路径，必须用 `-p:`。
- `publish/`、`publish-fdd/`、`bin/`、`obj/` 都在 .gitignore 里，是产物不是源码，别提交。

## Harness：唯一的真集成测试，会改你这台机器的系统代理

`tests/FastGitHub.Harness` 是控制台程序，`dotnet test` 不会跑它。它**真的**写 HKCU `AutoConfigUrl` 并访问真实 GitHub。

```powershell
& D:\workPrograms\dotnet\dotnet.exe run --project tests\FastGitHub.Harness -- [all|proxy|reg|doh|serve|proxytest]
```

不传参 = `all`：开加速 → 写注册表 → 4 个 GitHub 域端到端请求 → 关闭还原 → 模拟崩溃恢复（`RecoverIfStale`）。

- `reg`：只开/还原注册表，最快最安全。`doh`：只验证真实 DoH 解析。`proxy` / `serve` / `proxytest`：起真监听端口（18080 / 19090），需要外网。
- 进程中途崩了不会自动善后，兜底是下次启动时的 `RecoverIfStale`。跑之前想清楚这台机器上有没有别的程序依赖当前系统代理设置。

## 结构

```
src/FastGitHub/
  App.xaml.cs            入口：单实例 Mutex、托盘、启动时恢复残留 + 自动开启
  Shell/                 UI 与编排（TrayIcon / MainWindow / AccelerationService）
  Engine/                核心：LocalProxy（回环代理+PAC）、DohResolver、GitHubIpPool、
                         LinkHealthChecker、ProxyConfigurator（注册表 + active.json）
  Config/                AppSettings / SettingsStore
tests/
  FastGitHub.Tests/      xunit 离线单测
  FastGitHub.Harness/    真集成测试（见上）
```

被测对象是 `Engine` 的 DohResolver / GitHubIpPool / LocalProxy / ProxyConfigurator，加上 `Shell/AccelerationService` 和 `Config/SettingsStore`。`LinkHealthChecker` 做真网络探测、无直接单测。开关流水线（git 进程、系统代理刷新）都在后台线程跑，`AccelerationService` 里有 2s `_opGate` 超时兜底。

## 必须守住的约束

- 探测必须带 `github.com` SNI：裸 IP 探测会假阳性；只测 TLS 握手会被 CDN 骗过（握手通但 404）。TCP → 带 SNI 的 TLS 握手 → HTTP GET 2xx/3xx，三关全过才算可用，质量分 6 分钟过期。
- 只监听 `127.0.0.1`。默认端口 18080，被占用就顺延，最多试 20 个。
- 只改 HKCU 的 `AutoConfigUrl`，`ProxyServer` 一个字都不能动（PAC 分流要把原手动代理接回非 GitHub 流量）。
- 动注册表之前必须先把完整还原载荷写进 exe 同目录 `active.json`（旧版本在 `%AppData%\FastGitHub\` 的自动兼容读取）——这是崩溃兜底第 1 层，剩下两层（未处理异常时还原、启动时 `RecoverIfStale`）都依赖它。
- DoH 端点 AliDNS + DNSPod 双端点互为备份（Cloudflare 在国内不通，已删）。端点失败有 5 分钟冷却，冷却期内仍做半开探测。
- 访问日志（exe 同级目录）按天滚动写 `access-YYYYMMDD.log`，UTF-8 无 BOM：跨天换新文件，单文件超 2MB 转写 `access-YYYYMMDD-HHmm.log`（历史不清空），启动时删 7 天前的 `access-*.log`。只记失败（**全域名**：主站 + 子域名）、慢成功（≥5s）、换 IP 重连成功；正常秒开不记。行格式 `时间 域名 结果(OK/FAILED) 耗时ms [ip=..] attempts=批次+重连数 cat=分类 [reason=..]`，`cat` 落盘枚举名：FastOk/Slow/ConnectFailed/HandshakeDeath/UpstreamDead/Reconnected。

## 流程与文档

`docs/baogao*.md` 是历次审查报告，`docs/opencode-review*-verification.md` 是逐条核实报告。改完引擎逻辑后按同样的方式归档核实结论。

**`docs/` 是 GBK(GB18030) 编码**，UTF-8 工具读会乱码。PowerShell：

```powershell
[System.IO.File]::ReadAllText("$PWD\docs\baogao5.md", [System.Text.Encoding]::GetEncoding('GB18030'))
```

回归是这个仓库的高频翻车点：第五轮审查发现的两条 P2 都是前几轮修复自己引入的（其中一条是忙时探测轮换覆盖不全）。改一处先想它影响哪些既有路径，改完去对照相关测试。

## 代码质量审查

忽略 publish\、publish-fdd\、bin\、obj\、docs\。