# FastGitHub

Windows 11 桌面小工具：常驻系统托盘，一键加速访问 GitHub（重点解决国内 DNS 污染、IP 被墙、链路慢的问题）。

## 它是怎么工作的

程序在本机 `127.0.0.1` 上开一个回环代理端口，并把它写进**当前用户**的自动代理脚本（HKCU 注册表 `AutoConfigUrl`，无需管理员权限；手动代理 `ProxyServer` 一个字不动）：

1. **开启加速**：本地端口监听 + 写自动代理 PAC 分流脚本。写之前先把完整还原载荷落盘（`active.json`）——即使进程中途崩了，下次启动也能自动还原。
2. **PAC 分流**：只有 GitHub 相关域名（`github.com`、`*.github.com`、`*.githubusercontent.com`）进本地代理；其余流量走**原手动代理**（开启加速时注册表里的原值，端口探测确认活着才用——公司代理环境下不开加速时其它站点失联），原代理失效或没配则 DIRECT。
3. **本地代理**：对进来的 CONNECT 做 DNS 解析 + 连接 + 双向透传，TLS 握手与内容全程原样通过，不解密、不注入证书。浏览器、git clone/push 等读系统代理的程序全部受益，**不绑定任何浏览器**。主站与子域名分层路由（见下节）。
4. **关闭加速或退出**：还原 `AutoConfigUrl` 为原值，端口关闭。PAC 取不到时浏览器自动回退 DIRECT，不会全挂。

## 加速链路

### 主站 github.com:443

连接顺序经过多轮实战优化，当前为：

```
体检确认可用的池 IP（带 github.com SNI 实测，6 分钟有效）
  → 上次成功的 IP（秒开复用）
  → GitHub 官方 IP 段池候选（按实测质量排序，并发竞速）
  → 系统 DNS（1.5s 超时封顶，坏 DNS 直接落到 DoH）
  → DoH（AliDNS + DNSPod 双端点互为备份）
```

池候选排在系统 DNS **之前**是刻意的：系统 DNS 常给出"能连但跑不动"的假可用 IP（TCP 一通就被信任使用是空闲后冷启动卡 20s+ 的根因）。参照 FastGithub 的机制——永远从实测质量排序的候选里选 IP，DNS 答案只补充候选池。

**握手即死的换 IP 自愈**：CONNECT 443 时先把 TLS ClientHello 预写给上游——写成功才回 200。写失败（窗口型干扰在"TCP 连上"与"转发握手"之间的微秒窗口里重置连接，耗时常 0ms）就在**本连接内**换池候选重连（最多 3 个，写 ClientHello 成功才算接管），客户端无感；全换失败才记日志收尾。竞速连上 ≠ 此刻可用，TCP 通不代表握手活。

### 子域名（api. / raw. / avatars. 等）

子域名走 CDN 动态 IP 段（185.199.108.x 等），GitHub 官方静态 IP 池覆盖不到，机制不同：

```
上次连通的 IP（几分钟内复用，动态 DNS 答案短时间不变）
  → 系统 DNS
  → DoH（AliDNS + DNSPod 双端点）
```

连上即记 lastGood 供下次复用（子域 IP 来自动态解析，没有"体检门槛"这回事，复用价值大）。此前子域名完全裸奔——占历史失败近一半（api 84 / collector 40 / raw 17 / avatars 15 条）。

### 后台链路体检（LinkHealthChecker）

开启加速后**立刻并发实测各活跃池头部的候选 IP**（启动预热，不等首轮；每池头部 3 个，其余候选由周期轮转补齐），之后每 30 秒一轮：主站池每轮探 3 个（有活跃连接时降频为 2，不再完全跳过）；子域名池没有静态候选集（IP 靠每次连接 DoH 动态解析），每轮只复验上次连通的那一个地址。探测带**该域名自己的 SNI**——裸 IP 探测会假阳性（实测某些 IP 只在 SNI 不是 github.com 时通），只测握手会被 Pages CDN 假阳性骗过（握手能过但回 404），所以走 TCP 连通 → TLS 握手（校验证书）→ HTTP GET 要 2xx/3xx 三关。池按域名分——主站与子域名 IP 段不同，混池会把主站数据错派给子域名。

**池候选并发竞速**：主站连池候选时同时发起 TCP、谁快用谁（参照 FastGithub 的测速机制）——坏窗口里 1-2 秒出答案，串行试十几个候选会把首屏拖到十几秒。

这个机制解决的核心问题：系统 DNS 常给出"能连但跑不动"的假可用 IP（TCP/TLS/首字节全正常，但 540KB 页面传十几秒，浏览器体感就是打不开）。体检确认可用的 IP 才会被优先使用。

## 访问日志

程序在 exe 同级目录按天滚动写 `access-YYYYMMDD.log`（UTF-8 无 BOM）。记录范围只有三类：**失败**（主站与子域名全记，不只是主站）、**慢成功**（单次 ≥5 秒）、**换 IP 重连成功**。正常秒开的访问不记，日志保持精简。隧道建立后客户端中途断开（关标签页/中止下载）属客户端侧事件，不记日志——只有上游侧的失败才落盘。

- **轮转与清理**：跨天自动开新文件；单文件超 2MB 转写 `access-YYYYMMDD-HHmm.log`（同分钟再次轮转时文件名追加 `-1/-2` 序号，历史文件不删不清空）；启动时删掉 7 天前的 `access-*.log`。
- **行格式**：`时间 域名 结果(OK/FAILED) 耗时ms [ip=..] attempts=N cat=分类 [reason=..]`。
- **`attempts`**：这一条连接试过的连接批次数，含中途换 IP 重连的次数。数字大说明当时在反复换 IP 试，值得复盘。
- **`cat` 分类**：`FastOk`（秒开，不落盘）、`Slow`（慢成功）、`ConnectFailed`（全候选不通 / 504）、`HandshakeDeath`（TCP 通但握手后即死）、`UpstreamDead`（隧道建立后上游断开）、`Reconnected`（握手即死后本连接内换 IP 成功）。`reason` 只在上游异常时带，是原始异常信息。

失败与换 IP 的取证信息都在这里，方便事后复盘哪段网络在抖、哪个 IP 快。

## 使用方法

1. 双击 `FastGitHub.exe` 运行。
2. 在任务栏托盘找到图标，右键选择「开启加速」。
3. 打开 GitHub 网页、`git clone` 等操作自动走加速通道。
4. 打开主窗口（右键托盘「设置」）：「打开 GitHub」按钮、端口修改。
5. 退出前右键托盘选「退出」（会还原所有设置）。

## 发布版本（两版并存）

| 目录 | 大小 | 适用场景 |
|---|---|---|
| `publish/FastGitHub.exe` | ~68 MB | **self-contained 单文件（压缩）**：.NET 运行时 + WPF 原生 DLL 全嵌 exe。拷到任何 Win11 x64 双击就跑，**无需安装任何东西**。适合分发给没装 .NET 的机器。启动时解压多花几秒。 |
| `publish-fdd/FastGitHub.exe` | ~253 KB | **框架依赖版**：不嵌运行时，体积缩约 270 倍。但目标机器**必须已装 .NET 8 桌面运行时**，否则报 "You must install .NET"。适合内网统一装了 .NET 的机器。 |

> self-contained 未压缩时约 154 MB，其中 99.8% 是 .NET 运行时本身，程序代码只有几百 KB。开 `EnableCompressionInSingleFile` 后压到约 68 MB（启动时解压，多花几秒）。压缩只在 self-contained 发布时支持（框架依赖版不启用，否则报 NETSDK1176）。

## 关键约束

- 默认端口 `18080`，被占用时自动改用下一个可用端口（最多尝试 20 个）。端口可在主窗口底部修改。
- 程序只监听 `127.0.0.1`，不会监听任何对外地址。
- 网络封锁是分钟级变化的：同一 IP 一小时内可能从 1.2 秒变成全超时。体检 TTL 设 6 分钟，跟得上变化速度。
- DoH 双端点（AliDNS + DNSPod）：单端点故障进入 5 分钟冷却时另一端点顶上，冷却不再等于解析全断。
- 探测必须带 `github.com` SNI：裸 IP 探测会假阳性（某些 IP 只在 SNI 不是 github.com 时通）。只测握手会被 Pages CDN 假阳性骗过（握手能过但返回 404）。

## 开发

```bash
# 编译 + 测试
/d/workPrograms/dotnet/dotnet.exe build FastGitHub.sln -c Release --nologo
/d/workPrograms/dotnet/dotnet.exe test tests/FastGitHub.Tests/FastGitHub.Tests.csproj -c Release --nologo

# 打包 self-contained 单文件（日常用）
rm -rf src/FastGitHub/bin src/FastGitHub/obj
/d/workPrograms/dotnet/dotnet.exe publish src/FastGitHub/FastGitHub.csproj -c Release -r win-x64 -o publish -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true --nologo

# 打包框架依赖版（目标机器已有 .NET 时用）
rm -rf src/FastGitHub/bin src/FastGitHub/obj publish-fdd
/d/workPrograms/dotnet/dotnet.exe publish src/FastGitHub/FastGitHub.csproj -c Release -r win-x64 -o publish-fdd -p:PublishSingleFile=true --self-contained false --nologo
```

> Git Bash 里 `/p:` 会被转成路径，必须用 `-p:`。
