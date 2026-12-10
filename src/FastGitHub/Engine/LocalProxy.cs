using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FastGitHub.Engine;

/// <summary>
/// 只监听 127.0.0.1 的本地代理：PAC 分流保证进来的只有 GitHub 域名，
/// CONNECT 一律用 DoH 取真实地址（失败再试经典 IP 兜底），然后与该地址建立 TCP 双向透传，
/// TLS 握手与密钥全程原样通过，程序不解密、不注入证书。
/// </summary>
public sealed class LocalProxy : IDisposable
{
    private const int MaxHeadBytes = 32 * 1024;

    /// <summary>
    /// 缓冲池（每桶最多留 8 个数组，超出归还的缓冲直接还给 GC）。
    /// 不用 ArrayPool.Shared（默认每桶囤 50 个）：峰值 20 连接时 PumpAsync×2×64KB +
    /// HeadReader×32KB 会把几 MB 常驻内存钉在池里；托盘工具流量是分钟级的，
    /// 缓冲重新分配的 GC 压力远小于省下的常驻内存。缓冲大小不变，连接逻辑不变。
    /// </summary>
    private static readonly ArrayPool<byte> BufferPool =
        ArrayPool<byte>.Create(maxArraysPerBucket: 8, maxArrayLength: 64 * 1024);

    /// <summary>
    /// OriginalProxyServer 记为"用户原本走 PAC 脚本"的前缀标记（值形如 "pac=http://clash/pac"）。
    /// 与 AccelerationService 约定：AutoConfigUrl 有值就记这个形态，供兜底分支识别。
    /// </summary>
    public const string PacFallbackPrefix = "pac=";

    private readonly IDnsLookup _dns;
    private readonly GitHubIpPool _ipPool = new();
    private readonly int _preferredPort;
    private readonly int _maxPortAttempts;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _idleTimeout;

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private System.Threading.Timer? _trimTimer;

    /// <summary>当前活跃隧道数（Interlocked 维护）。</summary>
    private long _activeConnections;

    /// <summary>最近一次收到连接的时间（UTC ticks）。</summary>
    private long _lastActivityTicks;

    private readonly bool _useIpPoolFallback;

    /// <summary>访问日志写入器：失败/慢访问全域名记录，按天轮转。</summary>
    private readonly AccessLogger _accessLogger = new();

    /// <summary>后台链路体检器（仅池兜底启用时创建）：空闲时实测池内 IP，写回质量分。</summary>
    private LinkHealthChecker? _healthChecker;

    public LocalProxy(
        IDnsLookup dns,
        int preferredPort = 18080,
        int maxPortAttempts = 20,
        TimeSpan? connectTimeout = null,
        TimeSpan? idleTimeout = null,
        bool useIpPoolFallback = true)
    {
        _dns = dns ?? throw new ArgumentNullException(nameof(dns));
        _preferredPort = preferredPort;
        _maxPortAttempts = maxPortAttempts;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(1);
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(60);
        _useIpPoolFallback = useIpPoolFallback;
    }

    /// <summary>实际监听端口（preferredPort 被占用时依次 +1）。</summary>
    public int Port { get; private set; }

    public bool IsRunning => _listener is not null;

    /// <summary>
    /// 用户开启加速前系统代理的原值（ProxyServer）。PAC 的非 GitHub 兜底分支用它：
    /// 原本手动配了代理就还回原代理，为空才 DIRECT——否则开加速后其它站点失联。
    /// </summary>
    public string OriginalProxyServer { get; set; } = string.Empty;

    /// <summary>在 127.0.0.1 上开始监听并处理连接。</summary>
    public void Start()
    {
        // 幂等守卫：重复 Start 会再起一个监听并覆盖 _listener/_acceptCts，
        // 旧监听/旧 accept 循环/旧体检定时器无人释放。已在跑就直接返回。
        if (_listener is not null || _acceptCts is not null)
        {
            return;
        }

        Exception? last = null;
        for (int attempt = 0; attempt < _maxPortAttempts; attempt++)
        {
            int port = _preferredPort + attempt;
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                _listener = listener;
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                break;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        if (_listener is null)
        {
            throw new InvalidOperationException(
                $"在 {_preferredPort}~{_preferredPort + _maxPortAttempts - 1} 之间没有可用端口", last);
        }

        _acceptCts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(_acceptCts.Token));

        // 后台链路体检：空闲时实测池内 IP 的可用性（带 github.com SNI），
        // 结果写回 IP 池，让主站连接优先用此刻真正可用的 IP。
        if (_useIpPoolFallback)
        {
            _healthChecker = new LinkHealthChecker(
                _ipPool,
                // 活跃连接 ≥2 才算忙：单条 keep-alive 隧道常驻时若也算忙，
                // 体检 tick 会永久让路，质量分 5 分钟内全部过期、自愈失效。
                isBusy: () => Volatile.Read(ref _activeConnections) >= 2);
            _healthChecker.Start();

            // 启动即预热：不等首轮 45s，先跑一轮体检（每池头部 3 个 IP）——
            // 池头部候选一开加速就有质量数据，其余候选由周期体检轮转补齐。
            _ = Task.Run(() => _healthChecker.WarmUpAsync());
        }

        // 空闲 60s 后把用过的内存还给系统，避免托盘程序长期占着工作集。
        _trimTimer = new System.Threading.Timer(MaybeTrim, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public void Stop()
    {
        Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct);
                Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // 可恢复的瞬时异常（accept 队列溢出等）：记日志、退避 1s 后重试本轮 accept。
                // 不重试的话循环会静默死亡（异常被 UnobservedTaskException 吞掉），
                // 监听 socket 仍绑着——客户端能连上但永不 accept，托盘却显示"已加速"。
                _accessLogger.Log("listener", AccessOutcome.Failed, 0, null, 0, AccessCategory.ConnectFailed, "accept: " + ex.Message);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return; // 退避期间被停止。
                }
                continue; // 重试本轮 accept。
            }

            _ = Task.Run(() => HandleAsync(client, ct));
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        // 整次访问的计时器：catch 里靠它区分"上游握手后即死"（耗时极短）
        // 与"长连接传输中途被拆"（耗时以秒计），两者异常消息一模一样。
        Stopwatch sw = Stopwatch.StartNew();
        string? firstLine = null; // catch 里解析异常主机名用。
        var attempts = new AttemptCounter(); // RelayAsync 失败时试过的连接批次数（catch 日志用）。
        try
        {
            using var owned = client;
            client.NoDelay = true;
            byte[] leftover;
            string? requestLine;
            List<string> headers;
            bool headTooLarge;
            // HeadReader 租的是 32KB 池缓冲。头读完就把剩余字节拷成小数组并立刻归还缓冲，
            // 不让它随隧道存活到结束——keep-alive 长连接会占着 32KB 好数小时。
            using (var head = new HeadReader(client.GetStream(), _idleTimeout, ct))
            {
                (requestLine, headers, headTooLarge) = await head.ReadRequestHeadAsync();
                firstLine = requestLine;
                if (requestLine is null)
                {
                    if (headTooLarge)
                    {
                        await WriteRawAsync(owned.GetStream(), "HTTP/1.1 431 Request Header Fields Too Large\r\n\r\n");
                    }

                    return;
                }

                leftover = head.LeftoverBytes.ToArray();
            }

            string[] parts = requestLine.Split(' ');
            if (parts.Length < 3)
            {
                await WriteRawAsync(owned.GetStream(), "HTTP/1.1 400 Bad Request\r\n\r\n");
                return;
            }

            if (string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseHostPort(parts[1], out string host, out int port))
                {
                    await WriteRawAsync(owned.GetStream(), "HTTP/1.1 400 Bad Request\r\n\r\n");
                    return;
                }

                // CONNECT 只服务 GitHub 相关域名：本程序是 GitHub 加速器，不是通用
                // TCP 中转。PAC 已把非 GitHub 流量引走，但本机进程可以不经 PAC 直接
                // 发 CONNECT，这里补一道白名单，挡住把它当任意 TCP 跳板用。
                if (!IsGitHubHost(host))
                {
                    await WriteRawAsync(owned.GetStream(), "HTTP/1.1 403 Forbidden\r\n\r\n");
                    return;
                }

                await RelayAsync(owned.GetStream(), host, port, null, null, leftover, ct, attempts);
            }
            else
            {
                Uri? uri = Uri.TryCreate(parts[1], UriKind.Absolute, out Uri? absolute) ? absolute : null;
                // 浏览器取 PAC 时发的是普通路径形式（GET /proxy.pac），两种形式都要认。
                string path = uri?.AbsolutePath ?? parts[1];
                if (path.Equals("/proxy.pac", StringComparison.OrdinalIgnoreCase))
                {
                    await WritePacAsync(owned.GetStream());
                    return;
                }

                if (uri is null || uri.Host.Length == 0)
                {
                    await WriteRawAsync(owned.GetStream(), "HTTP/1.1 400 Bad Request\r\n\r\n");
                    return;
                }

                // 普通 HTTP（绝对地址形式）与 CONNECT 一样只服务 GitHub 域名：本程序是
                // GitHub 加速器，不是开放转发代理。PAC 已把非 GitHub 流量引走，但本机进程
                // 可以不经 PAC 直接发绝对地址请求把它当任意 HTTP 跳板，这里补同一道白名单。
                if (!IsGitHubHost(uri.Host))
                {
                    await WriteRawAsync(owned.GetStream(), "HTTP/1.1 403 Forbidden\r\n\r\n");
                    return;
                }

                int plainPort = uri.Port < 0 ? (uri.Scheme == "https" ? 443 : 80) : uri.Port;
                string originLine = $"{parts[0]} {uri.PathAndQuery} {parts[2]}";
                await RelayAsync(owned.GetStream(), uri.Host, plainPort, headers, originLine, leftover, ct, attempts);
            }
        }
        catch (Exception ex)
        {
            // 只记 relay 阶段的故障（attempts > 0 = 已试过连接批，故障发生在隧道打通
            // 前后）。本地响应写入（431/403/400/PAC）失败通常是客户端发畸形请求后立刻
            // 断开，属正常噪声不记——否则 ConnectionReset 签名 + 极短耗时会被误分类成
            // HandshakeDeath，污染上游失败统计。relay 外的异常（头读取中断等）同样静默。
            string? host = attempts.Value > 0 ? TryExtractHost(firstLine) : null;
            if (host is not null)
            {
                // relay 中途抛错的分类：上游连接被重置/中止 + 耗时极短 = 握手刚过就死；
                // 其余记上游断开，原始异常消息进 reason 备查。
                AccessCategory cat = IsUpstreamReset(ex) && sw.Elapsed.TotalMilliseconds < HandshakeDeathWindowMs
                    ? AccessCategory.HandshakeDeath
                    : AccessCategory.UpstreamDead;
                _accessLogger.Log(host, AccessOutcome.Failed, sw.Elapsed.TotalMilliseconds, null, attempts.Value, cat, ex.Message);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    /// <summary>
    /// 上游连接被重置（10054）/本机中止（10053）：GFW 见 TLS 目标即杀的签名。
    /// 读写两个方向的故障都带这类异常，异常本身分不出发生在哪个阶段。
    /// 按 SocketErrorCode 枚举判定而非系统错误文案——后者依赖 zh-CN locale，
    /// 英文/其他 locale 系统上 Contains 永不命中，HandshakeDeath 分类会静默失真。
    /// </summary>
    private static bool IsUpstreamReset(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se &&
                (se.SocketErrorCode == SocketError.ConnectionReset ||
                 se.SocketErrorCode == SocketError.ConnectionAborted))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>连接建立后 2s 内就被拆掉才算"握手后即死"；更慢的失败是长连接中途抖动。</summary>
    private const double HandshakeDeathWindowMs = 2000;

    /// <summary>
    /// 客户端侧事件标记（关标签页/中止下载导致客户端流读写失败）：与上游故障区分开，
    /// 由 RelayAsync 收尾时吞掉不记日志——客户端已走，无可报告的上游事件。
    /// </summary>
    private sealed class ClientDisconnectedException : Exception
    {
    }

    /// <summary>
    /// 每请求的尝试计数持有者：异步方法不能用 out 参数，用可变对象把
    /// RelayAsync 内部试过的连接批次/重连 IP 数传出到 HandleAsync 的失败日志。
    /// </summary>
    private sealed class AttemptCounter
    {
        public int Value;
    }

    /// <summary>
    /// 把连通的 IP 记入本域名池供下次复用。主站带体检新鲜度门槛——只通 TCP 不算数，
    /// Pages CDN 之类握手能过但 404 的地址若被钉成 lastGood 会阻断自愈；子域名无
    /// 体检门槛（IP 来自动态解析，TCP 连通即记，复用价值大）。重连接管的新 IP 也走这里。
    /// </summary>
    private void RecordGood(string host, string ip, bool isMainSite)
    {
        if (isMainSite && !_ipPool.IsVerifiedFresh(host, ip))
        {
            // 主站但无新鲜体检记录：交给候选池排序处理，不钉 lastGood。
            return;
        }

        _ipPool.MarkGood(host, ip);
    }

    /// <summary>
    /// 解析目标地址并打通隧道。headers 为 null 表示 CONNECT（只需回 200），
    /// 否则是普通 HTTP 请求（需要把绝对地址改成原址形式再转发）。
    /// PAC 分流进来的都是 GitHub 域名，所以一律 DoH 取真实地址，不做"直连探测"
    ///（污染可能返回可达但错误的 IP，探测"打不通"才切 DoH 会缓存住错误答案）。
    /// </summary>
    private async Task RelayAsync(
        NetworkStream clientStream,
        string host,
        int port,
        List<string>? headers,
        string? originRequestLine,
        ReadOnlyMemory<byte> leftover,
        CancellationToken ct,
        AttemptCounter attempts)
    {
        bool isMainSite = string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase);
        TcpClient? upstream = null;
        string? connectedIp = null;
        var sw = Stopwatch.StartNew();
        attempts.Value = 0; // 本请求试过的连接批次数 + 重连 IP 数（日志 attempts 字段）。

        // 体检确认可用的池 IP 优先（仅主站）：实测快 IP 比"上次连得上"的更可信——
        // 上次成功可能是系统 DNS 给的慢 IP（能连但跑不动），体检数据是此刻实测的。
        // 主站有静态官方 IP 段兜底 + 后台体检；子域名（raw./api. 等）用的是 CDN 动态
        // IP 段、静态池覆盖不到，走"系统 DNS/DoH 解析 + 上次成功 IP 复用"。
        IReadOnlyList<string> verified = Array.Empty<string>();
        if (isMainSite && port == 443 && _useIpPoolFallback)
        {
            verified = _ipPool.GetVerifiedCandidates(host);
            if (verified.Count > 0)
            {
                attempts.Value++;
                // 封顶 3：GetVerifiedCandidates 返回全部质量分新鲜的静态 IP（池全验证
                // 后就是 12 个），坏窗口里串行白耗 ~12s 才轮到竞速，与竞速的设计意图相悖。
                (upstream, connectedIp) = await ConnectUpstreamAsync(verified, port, ct, maxAttempts: 3);
            }
        }

        // 体检数据未积累时，退回"上次连通过的 IP"（第二个标签页/再次打开秒开）。
        // 主站要求 lastGood 仍有新鲜体检记录（避免白试已失效地址）；子域名 relaxed——
        // 它的 IP 来自动态解析，上次连通即够可信。preferred 为 null 就不进分支。
        string? preferred = port == 443 && _useIpPoolFallback
            ? _ipPool.GetPreferredIp(host, requireVerified: isMainSite)
            : null;
        if (upstream is null && preferred is not null)
        {
            attempts.Value++;
            (upstream, connectedIp) = await ConnectUpstreamAsync([preferred], port, ct);
        }

        // 池候选（实测质量排序）提到系统 DNS 之前——系统 DNS 常给出
        // "能连但跑不动"的慢 IP（TCP 一通就被信任是之前冷启动卡 20s+ 的根因），
        // 参照 FastGithub：永远从测速排序的候选里选，DNS 答案只补充候选池。仅主站。
        if (upstream is null && isMainSite && port == 443 && _useIpPoolFallback)
        {
            // 并发竞速：同时连全部候选、谁快用谁——坏窗口里 1-2s 出答案，串行
            // 试十几个候选每个 1s 超时会把首屏拖到十几秒。
            // 刚串行试过且全失败的 IP 不再并发重连：preferred（lastGood，排最前）
            // 与 verified 分支试过的（前 3 个）——留着只会让 attempts 虚高、
            // 同一 IP 白试两遍（与 preferred 同一排除理由）。
            IReadOnlyList<string> race = _ipPool.GetCandidates(host);
            var tried = new HashSet<string>(StringComparer.Ordinal);
            if (preferred is not null)
            {
                tried.Add(preferred);
            }

            foreach (string ip in verified.Take(3))
            {
                tried.Add(ip);
            }

            race = race.Where(ip => !tried.Contains(ip)).ToList();
            attempts.Value++;
            (upstream, connectedIp) = await ConnectUpstreamRaceAsync(race, port, ct);
        }

        // 系统 DNS 优先（快），池候选全连不通时才用。
        IReadOnlyList<string> ips = Array.Empty<string>();
        if (upstream is null)
        {
            try
            {
                ips = await SystemDnsResolveAsync(host, ct);
            }
            catch (Exception)
            {
                // 停止加速/客户端断开会取消 ct：安静收尾，不写 504、不记 FAILED（与 PumpAsync
                // 刻意吞 OCE 一致）；其余异常才是真解析失败，交给 DoH 兜底。
                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        if (upstream is null && ips.Count > 0)
        {
            attempts.Value++;
            // 封顶 3：系统/DoH 解析都可能返回多个 A 记录（污染解析尤甚），
            // 串行逐个试每个 1s，理论上可白耗十几秒才落下一层兜底。
            (upstream, connectedIp) = await ConnectUpstreamAsync(ips, port, ct, maxAttempts: 3);
        }

        if (upstream is null)
        {
            // 系统 DNS 的 IP 全部连不通或解析失败，用 DoH 取真实地址再试。
            try
            {
                ips = await _dns.ResolveAsync(host, ct);
                attempts.Value++;
                (upstream, connectedIp) = await ConnectUpstreamAsync(ips, port, ct, maxAttempts: 3);
            }
            catch (Exception)
            {
                // 同上：取消安静收尾；DoH 真失败才继续往下走 504。
                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        if (upstream is null)
        {
            if (ct.IsCancellationRequested)
            {
                // 走到全兜底都未连上、且此刻已被取消：不写 504（客户端早走了）、不记 FAILED。
                return;
            }

            // 客户端已走（写 504 时断开）：本地写入失败属正常噪声——包 try/catch
            // 静默吞掉，冒到 HandleAsync catch 会被误记 FAILED/UpstreamDead，与
            // "本地响应写入失败不记"的意图相悖（会造成同故障双行日志）。
            try
            {
                await WriteRawAsync(clientStream, "HTTP/1.1 504 Gateway Timeout\r\n\r\n");
            }
            catch (Exception)
            {
            }

            _accessLogger.Log(host, AccessOutcome.Failed, sw.Elapsed.TotalMilliseconds, null, attempts.Value, AccessCategory.ConnectFailed);
            return;
        }

        // 成功 IP 记入本域名池供下次复用。主站只记"体检确认过"的（只通 TCP 不算数，
        // Pages CDN 之类握手能过但 404 的地址若被钉成 lastGood 会阻断自愈）；
        // 子域名无体检门槛——它的 IP 来自动态解析，TCP 连通即记，复用价值大。
        if (connectedIp is not null && port == 443 && _useIpPoolFallback)
        {
            RecordGood(host, connectedIp, isMainSite);
        }

        // CONNECT：先把 ClientHello 预写给上游验活（写成功才回 200）——放在写 200 之前，
        // 换 IP 重连对客户端才无感且可安全换。竞速连上 ≠ 此刻可用：TCP 通不代表握手活。
        // 端口不限 443：非 443 CONNECT（如 :8443）若不转发 leftover，客户端数据被静默
        // 丢弃、连接挂到空闲超时；非 443 没有换 IP 重连（守卫在 TryReconnect 内），
        // 写失败按 HandshakeDeath 记日志收尾。
        if (headers is null && leftover.Length > 0)
        {
            bool delivered = false;
            try
            {
                await upstream.GetStream().WriteAsync(leftover, ct).ConfigureAwait(false);
                await upstream.GetStream().FlushAsync(ct).ConfigureAwait(false);
                delivered = true;
            }
            catch (Exception)
            {
                // 上游 socket 在"竞速连上"与"转发握手"之间的微秒窗口里被重置（GFW 见
                // TLS 目标即杀的签名，耗时常为 0ms）：写 ClientHello 直接失败。
                // 本连接内换池候选重连——窗口型干扰是间歇的，同一时刻总有窗口外的 IP。
                try
                {
                    var (retryClient, retryIp, tried) =
                        await TryReconnectAfterHandshakeDeath(host, port, connectedIp, leftover, ct);
                    attempts.Value += tried;
                    if (retryClient is not null)
                    {
                        upstream.Dispose(); // 旧连接让位（using 捕获的也是它，重复 Dispose 幂等安全）。
                        upstream = retryClient;
                        connectedIp = retryIp;
                        delivered = true;
                        // 重连接管的新 IP 尝试记入池（它刚被 ClientHello 写成功实测过活）：
                        // 主站走 RecordGood 体检门槛——verified 来源的 IP（有质量记录）
                        // 直接记录；回退名单来源的 IP 无体检记录则不钉 lastGood（证据标准
                        // 与体检一致，防 Pages CDN 假阳性钉死自愈链）。
                        if (connectedIp is not null)
                        {
                            RecordGood(host, connectedIp, isMainSite);
                        }
                        _accessLogger.Log(host, AccessOutcome.Ok, sw.Elapsed.TotalMilliseconds, connectedIp, attempts.Value, AccessCategory.Reconnected);
                    }
                }
                catch (Exception)
                {
                    // 重连路径自身逃逸的异常（池内部故障等）：旧连接先释放再上抛——
                    // using 声明在方法靠后处、不在本块作用域内，不释放的话 socket 只能
                    // 等 GC finalizer，极端时短暂占用端口。
                    upstream.Dispose();
                    throw;
                }
            }

            if (!delivered)
            {
                upstream.Dispose();
                _accessLogger.Log(host, AccessOutcome.Failed, sw.Elapsed.TotalMilliseconds, connectedIp, attempts.Value, AccessCategory.HandshakeDeath);
                return;
            }
        }

        using var _ = upstream;
        NetworkStream upstreamStream = upstream.GetStream();

        if (headers is null)
        {
            // ClientHello 已在上面预写并验活成功，此处直接宣告隧道建立、进入双向透传。
            // 不再对 ClientHello 做分片：该手法会把浏览器完整的 TLS 指纹拆包，
            // 反而触发 GitHub WAF 的 "Whoa there / invalid request" 滥用拦截，
            // 且在强阻断时段实测无效。字节原样转发，证书校验与 TLS 指纹都保持干净。
            // 客户端在宣告隧道建立的瞬间断开：本地写入失败属正常噪声，静默吞掉
            //（冒到 HandleAsync catch 会被误记 FAILED/UpstreamDead）。
            try
            {
                await WriteRawAsync(clientStream, "HTTP/1.1 200 Connection Established\r\n\r\n");
            }
            catch (Exception)
            {
            }
        }
        else
        {
            var builder = new StringBuilder(512);
            builder.Append(originRequestLine).Append("\r\n");
            foreach (string line in headers)
            {
                if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                builder.Append(line).Append("\r\n");
            }

            builder.Append($"Host: {host}{(port == 80 ? string.Empty : ":" + port)}").Append("\r\n\r\n");
            await WriteRawAsync(upstreamStream, builder.ToString());

            // 普通 HTTP 的 leftover 是请求 body（请求头已发出，换 IP 重连无意义），原样转发。
            if (leftover.Length > 0)
            {
                try
                {
                    await upstreamStream.WriteAsync(leftover, ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // body 转发失败（上游在收头后断开）：记真实原因收尾，与原行为一致。
                    _accessLogger.Log(host, AccessOutcome.Failed, sw.Elapsed.TotalMilliseconds, connectedIp, attempts.Value, AccessCategory.UpstreamDead, ex.Message);
                    return;
                }
            }
        }

        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watchdog = new IdleWatchdog(ct, _idleTimeout);
        // 客户端是上行方向的源、下行方向的汇：客户端侧 IO 失败被 PumpAsync fault 成
        // ClientDisconnectedException——客户端走了属正常噪声，收尾时吞掉不记日志。
        Task toUpstream = PumpAsync(clientStream, upstreamStream, watchdog, pumpCts.Token, clientIsSource: true);
        Task toClient = PumpAsync(upstreamStream, clientStream, watchdog, pumpCts.Token, clientIsSource: false);
        try
        {
            Task done = await Task.WhenAny(toUpstream, toClient);
            if (done.IsFaulted)
            {
                // 某方向异常退出：立即取消另一方向并等它收尾。
                pumpCts.Cancel();
                await Task.WhenAll(toUpstream, toClient);
            }
            else
            {
                // 某方向正常 EOF（读返回 0，半关闭）：不立刻掐断另一方向，
                // 让它把对方剩余的数据送完——它自带空闲超时兜底，不会永久挂住。
                await Task.WhenAll(toUpstream, toClient);
            }

            // 慢成功（≥5s）落盘：正常秒开不记，但"全慢但没失败"的劣化趋势只有记下来才看得见。
            if (sw.Elapsed.TotalMilliseconds >= 5000)
            {
                _accessLogger.Log(host, AccessOutcome.Ok, sw.Elapsed.TotalMilliseconds, connectedIp, attempts.Value, AccessCategory.Slow);
            }
        }
        catch (OperationCanceledException)
        {
            // 空闲超时/我们主动取消收尾产生的读写失败是清理副作用，不是访问失败——
            // 吞掉不冒泡到 HandleAsync（否则日志会记成 FAILED：那 10 条
            // "你的主机中的软件中止了一个已建立的连接"就是我们自己拆隧道拆出来的）。
            // 上游真死的 IOException/SocketException 不受影响，照旧记日志。
        }
        catch (ClientDisconnectedException)
        {
            // 客户端中途断开（关标签页/中止下载）：客户端侧事件，上游照常收尾，
            // 不记 FAILED——否则客户端断开会被误记成上游死亡，污染 cat 聚合统计。
        }
    }
    /// <summary>
    /// ClientHello 转发失败（上游"握手后即死"）后的本连接内换 IP 重连：
    /// 仅主站——对主站池候选最多再试 3 个，连上后立刻重发 ClientHello，
    /// 写成功才算接管（ConnectAsync 只管 TCP，握手后即死的地址写 ClientHello 会立刻抛，
    /// 正好拿写结果当活体验证：写成功 = 这个 IP 此刻没被杀）。返回 (接管的连接, 新 IP,
    /// 试过的 IP 数)；全部失败 Client 为 null，由调用方 Dispose 旧连接并记日志。
    /// 子域名不做本连接内重连：它们的池借的是主站静态段（那批 IP 不提供子域服务），
    /// 体检 verified 恒空、回退候选注定白耗 3×1s；子域 lastGood 死了下次连接
    /// 会重新 DoH 解析自愈。
    /// </summary>
    private async Task<(TcpClient? Client, string? Ip, int Tried)> TryReconnectAfterHandshakeDeath(
        string host, int port, string? deadIp,
        ReadOnlyMemory<byte> leftover, CancellationToken ct)
    {
        bool isMainSite = string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase);
        if (port != 443 || !isMainSite || !_useIpPoolFallback || leftover.Length == 0)
        {
            return (null, null, 0);
        }

        // 重试顺序：本域名体检确认过的（最可能活），其次池候选（排除刚死的那个，避免白试）。
        IReadOnlyList<string> retry = _ipPool.GetVerifiedCandidates(host);
        retry = retry.Where(ip => !string.Equals(ip, deadIp, StringComparison.Ordinal)).ToList();
        if (retry.Count == 0)
        {
            retry = _ipPool.GetCandidates(host)
                .Where(ip => !string.Equals(ip, deadIp, StringComparison.Ordinal))
                .Take(3)
                .ToList();
        }

        int tried = 0;
        foreach (string ip in retry.Take(3))
        {
            tried++;
            TcpClient? tcp = null;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(_connectTimeout);
                tcp = NewTcpClient();
                await tcp.ConnectAsync(IPAddress.Parse(ip), port, linked.Token);
                // 活体验证：ClientHello 写进去不抛才算这个 IP 此刻可用。
                await tcp.GetStream().WriteAsync(leftover, ct).ConfigureAwait(false);
                await tcp.GetStream().FlushAsync(ct).ConfigureAwait(false);
                return (tcp, ip, tried); // 旧连接由调用方 Dispose。
            }
            catch (Exception)
            {
                tcp?.Dispose(); // 这个 IP 也不通，试下一个。
            }
        }

        return (null, null, tried);
    }

    /// <summary>
    /// 每连接一份的请求头读取器：块状读（不再逐字节），缓冲复用，
    /// 总头大小超过 32KB 直接 431 断开（防无界堆增长）。
    /// </summary>
    private sealed class HeadReader : System.IDisposable
    {
        /// <summary>请求行前允许跳过的前导空行上限（RFC 9112 允许若干 CRLF）。</summary>
        private const int MaxLeadingBlankLines = 8;

        private readonly NetworkStream _stream;
        private readonly TimeSpan _idleTimeout;
        private readonly CancellationToken _ct;
        private readonly byte[] _buffer;

        private int _length;
        private int _consumed;
        private int _lineStart;
        private readonly List<string> _headers = new();
        private bool _headTooLarge;

        public HeadReader(NetworkStream stream, TimeSpan idleTimeout, CancellationToken ct)
        {
            _stream = stream;
            _idleTimeout = idleTimeout;
            _ct = ct;
            _buffer = BufferPool.Rent(MaxHeadBytes);
        }

        /// <summary>把租借的缓冲还给池（连接结束即调）。</summary>
        public void Dispose()
        {
            BufferPool.Return(_buffer);
        }

        /// <summary>
        /// 头读完后缓冲里剩余未消费的字节（POST body / CONNECT 后的 TLS ClientHello）。
        /// 块状读会把它们一并读进缓冲，必须原样转发给上游，否则请求被截断、TLS 握手被拆包。
        /// </summary>
        public ReadOnlyMemory<byte> LeftoverBytes => _buffer.AsMemory(_consumed, _length - _consumed);

        public async Task<(string? RequestLine, List<string> Headers, bool HeadTooLarge)> ReadRequestHeadAsync()
        {
            // RFC 9112 允许请求行前有若干前导空行（CRLF），应跳过而不是当成断连/空请求。
            // 客户端一直只发空行不发包则永远读不到请求行——用 MaxLeadingBlankLines 封顶，
            // 超过就当畸形请求交给上层 400，避免为一个不发请求的连接干等空闲超时。
            string? first = await ReadLineAsync();
            for (int blanks = 0; first is not null && first.Length == 0 && blanks < MaxLeadingBlankLines; blanks++)
            {
                first = await ReadLineAsync();
            }

            if (string.IsNullOrEmpty(first))
            {
                return (null, [], _headTooLarge);
            }

            while (true)
            {
                if (_headTooLarge)
                {
                    return (null, [], true);
                }

                string? line = await ReadLineAsync();
                if (line is null)
                {
                    return (null, [], _headTooLarge); // 客户端断开/空闲超时/头超限。
                }

                if (line.Length == 0)
                {
                    break;
                }

                _headers.Add(line);
            }

            return (first, _headers, false);
        }

        private async Task<string?> ReadLineAsync()
        {
            _lineStart = _consumed;
            while (true)
            {
                int found = -1;
                for (int i = _lineStart; i < _length; i++)
                {
                    if (_buffer[i] == (byte)'\n')
                    {
                        found = i;
                        break;
                    }
                }

                if (found >= 0)
                {
                    // found==0（首字节即 \n）时不能回看 _buffer[-1]，否则越界。
                    int end = found > 0 && _buffer[found - 1] == (byte)'\r' ? found - 1 : found;
                    string line = Encoding.Latin1.GetString(_buffer, _lineStart, end - _lineStart);
                    _consumed = found + 1;
                    return line;
                }

                // 这行还没读完，再收一块。缓冲满时先压缩（回收已消费前缀），压缩后仍放不下
                // 才是真·单行超限，置 431。否则一条长请求行中间会被误判成 431。
                if (_length >= _buffer.Length && !Compact())
                {
                    _headTooLarge = true;
                    return null;
                }

                if (!await EnsureBufferCapacityAsync())
                {
                    return null; // 空闲超时或客户端断开。
                }
            }
        }

        /// <summary>把已消费完的前缀挪到 0 腾出空间；返回是否腾出了至少 1 字节。</summary>
        private bool Compact()
        {
            if (_consumed <= 0)
            {
                return false; // 无已消费前缀可回收：一行就超缓冲。
            }

            Buffer.BlockCopy(_buffer, _consumed, _buffer, 0, _length - _consumed);
            _length -= _consumed;
            _lineStart -= _consumed;
            _consumed = 0;
            return _length < _buffer.Length;
        }

        private async Task<bool> EnsureBufferCapacityAsync()
        {
            // 先把已消费前缀挪到 0（能腾就腾），再收一块。
            Compact();

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            idle.CancelAfter(_idleTimeout);
            try
            {
                int read = await _stream.ReadAsync(_buffer.AsMemory(_length), idle.Token);
                if (read <= 0)
                {
                    return false;
                }

                _length += read;
                return true;
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false; // 空闲超时。
            }
        }
    }

    /// <summary>
    /// 单向搬运；对端关闭或长时间无数据即返回。
    /// 空闲看门狗由两方向共用（IdleWatchdog）：每连接 1 个 Timer 而非 2 个，
    /// 连接密集时 Timer 对象与线程池定时器压力减半。读与写共享同一段空闲预算。
    /// clientIsSource：客户端是源（上行方向）。客户端侧 IO 失败 fault 成
    /// ClientDisconnectedException（客户端走了——正常噪声，不是上游故障）；
    /// 上游侧失败原样上抛由 RelayAsync 记日志。
    /// </summary>
    private async Task PumpAsync(Stream source, Stream sink, IdleWatchdog watchdog, CancellationToken ct, bool clientIsSource)
    {
        const int BufferSize = 64 * 1024;
        byte[] buffer = BufferPool.Rent(BufferSize);
        // 本方向 IO 令牌：看门狗空闲超时 ∪ 上层故障取消（ RelayAsync 的 pumpCts）。
        using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(watchdog.IdleToken, ct);
        try
        {
            while (!ioCts.IsCancellationRequested)
            {
                // 本轮读+写共享这一个预算：从本轮开始计时，写挂住（对端不收数据）时
                // 同一段超时兜底取消，不依赖外层 ct 单独救写方向。
                watchdog.Touch();
                int read;
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), ioCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return; // 空闲超时或被取消。
                }
                catch (Exception) when (clientIsSource)
                {
                    // 读客户端流抛（客户端发 RST 等）：客户端侧事件。
                    throw new ClientDisconnectedException();
                }

                // 读上游流抛：真上游故障，原样上抛记日志。

                if (read > 0)
                {
                    try
                    {
                        await sink.WriteAsync(buffer.AsMemory(0, read), ioCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return; // 空闲超时或被取消。
                    }
                    catch (Exception) when (!clientIsSource)
                    {
                        // 写客户端流抛（客户端走了，如关标签页）：客户端侧事件。
                        throw new ClientDisconnectedException();
                    }

                    // 写上游流抛：上游不收数据，原样上抛。
                }

                if (read <= 0)
                {
                    return;
                }
            }
        }
        finally
        {
            BufferPool.Return(buffer);
        }
    }

    /// <summary>
    /// 每连接一个的空闲看门狗（两 pump 方向共用）：任一方向有读写就刷新计时，
    /// 超过 _idleTimeout 无任何活动则取消令牌拆隧道。共用后每连接 1 个 Timer
    /// （旧实现每方向各一个）。语义不劣化：旧实现里"方向 A 静默但 B 活跃"时 A 的
    /// 定时器照拆整条连接；共用后整条连接随任一方向活动而保活，只在真正全静默时拆。
    /// </summary>
    private sealed class IdleWatchdog : IDisposable
    {
        private const int WatchdogPeriodMs = 5000;

        private readonly System.Threading.Timer _timer;
        private readonly CancellationTokenSource _idle;
        private long _lastActivityTicks;

        public IdleWatchdog(CancellationToken ct, TimeSpan idleTimeout)
        {
            _idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _lastActivityTicks = DateTime.UtcNow.Ticks;
            _timer = new System.Threading.Timer(
                _ =>
                {
                    long elapsed = DateTime.UtcNow.Ticks - Volatile.Read(ref _lastActivityTicks);
                    if (elapsed > idleTimeout.Ticks)
                    {
                        try
                        {
                            _idle.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // 传输已结束、令牌已释放，看门狗晚到一拍——忽略。
                        }
                    }
                },
                null, WatchdogPeriodMs, WatchdogPeriodMs);
        }

        /// <summary>本轮读+写开始时调用：刷新"最后活动"时刻。</summary>
        public void Touch() => Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

        public CancellationToken IdleToken => _idle.Token;

        public void Dispose()
        {
            _timer.Dispose();
            _idle.Dispose();
        }
    }

    /// <summary>
    /// 逐个尝试候选 IP 直到打通一个。maxAttempts 封顶尝试数，避免主站串行试满
    /// 十几个候选（每个 1s 超时）把首屏拖到十几秒；verified 分支传 3（池全验证后
    /// 可达 12 个），preferred 单候选无需封顶。
    /// </summary>
    private async Task<(TcpClient? Client, string? Ip)> ConnectUpstreamAsync(
        IReadOnlyList<string> ips, int port, CancellationToken ct, int maxAttempts = int.MaxValue)
    {
        int tried = 0;
        foreach (string ip in ips)
        {
            if (tried >= maxAttempts)
            {
                break;
            }

            IPAddress? address;
            try
            {
                address = IPAddress.Parse(ip);
            }
            catch (Exception)
            {
                continue; // DoH 偶发返回脏数据（如带域名字符串），跳过这一个。
            }

            tried++;
            TcpClient? tcp = null;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(_connectTimeout);
                tcp = NewTcpClient();
                await tcp.ConnectAsync(address, port, linked.Token);
                return (tcp, ip);
            }
            catch (Exception)
            {
                // 这个地址连不上，试下一个。socket 必须立刻释放，不等 GC。
                tcp?.Dispose();
            }
        }

        return (null, null);
    }

    /// <summary>
    /// 并发竞速连接（参照 FastGithub OrderByConnectAnyAsync）：同时对所有候选发起 TCP，
    /// 谁先连上用谁——坏窗口里 1-2s 出答案，串行试 6 个要白等 6s+。
    /// 失败的任务立即淘汰继续等赢家；赢家出现即取消其余在途连接，不泄漏 socket。
    /// </summary>
    private async Task<(TcpClient? Client, string? Ip)> ConnectUpstreamRaceAsync(
        IReadOnlyList<string> ips, int port, CancellationToken ct)
    {
        var tasks = new List<Task<(TcpClient? Client, string? Ip)>>();
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        foreach (string ip in ips)
        {
            IPAddress? address;
            try
            {
                address = IPAddress.Parse(ip);
            }
            catch (Exception)
            {
                continue; // 脏数据跳过。
            }

            tasks.Add(Task.Run<(TcpClient?, string?)>(async () =>
            {
                TcpClient? tcp = null;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(raceCts.Token);
                    linked.CancelAfter(_connectTimeout);
                    tcp = NewTcpClient();
                    await tcp.ConnectAsync(address, port, linked.Token);
                    return (tcp, ip);
                }
                catch (Exception)
                {
                    // 连不上：socket 必须立刻释放，不等 GC。在途任务被 raceCts.Cancel()
                    // 取消时也走到这里（ConnectAsync 抛 OCE），同样靠这句清理。
                    tcp?.Dispose();
                    return (null, null);
                }
            }, ct));
        }

        if (tasks.Count == 0)
        {
            return (null, null);
        }

        var remaining = tasks;
        while (remaining.Count > 0)
        {
            Task<(TcpClient? Client, string? Ip)> done = await Task.WhenAny(remaining);
            remaining.Remove(done);
            if (done.IsCanceled)
            {
                // 停止加速会 _acceptCts.Cancel()，用 ct 创建的 Task.Run 任务随之 Canceled。
                // await 它会抛 OperationCanceledException 穿出 RelayAsync（假 FAILED + 赢家
                // socket 泄漏）。取消即淘汰，继续等其余在途连接，保持收尾安静。
                continue;
            }

            (TcpClient? Client, string? Ip) result = await done;
            if (result.Client is not null)
            {
                raceCts.Cancel(); // 立即取消其余在途连接（参照 FastGithub）。
                // 取消只作用于"仍在途"的任务（它们的 catch 会自行释放 socket）。
                // 已经连上、只是没抢到 WhenAny 头名的落选者持有的是活 socket，必须显式释放，
                // 否则随任务对象被丢弃而泄漏、等 GC finalizer 回收。
                //
                // 不能只对"此刻已完成的"落选者取 Client：落选者完全可能在检查之后才完成
                //（raceCts.Cancel() 刚到、ConnectAsync 的状态机 continuation 还没跑；或者
                // 取消后握手仍在途），检查-then-await 的窗口一漏就是一个活 TcpClient。
                // 所以先等全部落选者收尾再逐个释放。等待代价有界：取消已发出，在途
                // ConnectAsync 会立刻抛 OCE；即使某次取消不生效，任务内的 linked.CancelAfter
                // 也保证它在 _connectTimeout（默认 1s）内结束。
                try
                {
                    await Task.WhenAll(remaining).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 落选者被取消/连接异常都会让 WhenAll 抛（OCE 等）：各自的 task 内 catch
                    // 已经释放了 socket、返回值也是 (null,null)，这里只等收尾，异常不必外传。
                }

                foreach (Task<(TcpClient? Client, string? Ip)> other in remaining)
                {
                    if (other.IsCanceled || !other.IsCompletedSuccessfully)
                    {
                        // 取消/异常收尾：任务内 catch 已释放 socket（await 它反而会抛 OCE）。
                        continue;
                    }

                    // 走到这里说明它真的连上了却落选——活 socket 在这里释放。
                    (TcpClient? loserClient, _) = other.Result;
                    loserClient?.Dispose();
                }

                return result;
            }
        }

        return (null, null);
    }

    private static TcpClient NewTcpClient()
    {
        var tcp = new TcpClient();
        tcp.NoDelay = true;
        return tcp;
    }

    /// <summary>从请求行粗提主机名（CONNECT github.com:443 / GET https://...），非 GitHub
    /// 域名返回 null。仅供异常日志过滤用。</summary>
    private static string? TryExtractHost(string? requestLine)
    {
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return null;
        }

        string[] parts = requestLine.Split(' ');
        if (parts.Length < 2)
        {
            return null;
        }

        string target = parts[1];
        if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out Uri? uri))
            {
                return null;
            }

            target = uri.Host;
        }
        else
        {
            int colon = target.IndexOf(':');
            if (colon > 0)
            {
                target = target[..colon];
            }
        }

        target = target.TrimEnd('.').ToLowerInvariant();
        return target == "github.com"
            || target.EndsWith(".github.com", StringComparison.Ordinal)
            || target.EndsWith(".githubusercontent.com", StringComparison.Ordinal)
            ? target
            : null;
    }

    /// <summary>系统代理用 PAC 分流：GitHub 相关域名走本程序加速（带 DIRECT 兜底），其余流量直连。</summary>
    private async Task WritePacAsync(NetworkStream stream)
    {
        // 非 GitHub 流量的兜底：用户原本手动配了代理且端口此刻有人监听就还回原代理
        // （公司代理环境避免其它站点失联）；原本没配、或原代理已失效（端口没人听——
        // clash 没开之类）一律 DIRECT——把流量指向死端口会让所有非 GitHub 页面卡死。
        string fallback = await ResolveFallbackAsync().ConfigureAwait(false);
        string pac = $$"""
function FindProxyForURL(url, host) {
  if (host == "github.com" || shExpMatch(host, "*.github.com") || shExpMatch(host, "*.githubusercontent.com")) {
    return "PROXY 127.0.0.1:{{Port}}; DIRECT";
  }
  return "{{fallback}}";
}
""";
        string response =
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: application/x-ns-proxy-autoconfig\r\n" +
            $"Content-Length: {pac.Length}\r\n" +
            "Connection: close\r\n\r\n" +
            pac;
        await WriteRawAsync(stream, response);
    }

    /// <summary>
    /// 从 ProxyServer 原值里挑出可用于 PAC 兜底的 host:port。兼容两种写法：
    /// 简单形式 "host:port"（对 http/https/ftp 全协议生效）；
    /// 多协议形式 "http=h1:p1;https=h2:p2;socks=h3:p3"（Windows Internet 选项"高级"常见形态）。
    /// 多协议形式取 https 段（其次 http）——HTTP 代理能同时服务两种协议，socks 段不能当
    /// HTTP 代理写进 PAC 的 PROXY 指令。只有 socks、或解析不出 http/https 段时返回 false，
    /// 让上层安全回落 DIRECT（绝不输出非法的 PROXY 指令把非 GitHub 流量引到坏地址）。
    /// </summary>
    public static bool TrySelectFallbackProxy(string? proxyServer, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(proxyServer))
        {
            return false;
        }

        string trimmed = proxyServer.Trim();
        if (!trimmed.Contains('=', StringComparison.Ordinal))
        {
            return TryParseProxyEndpoint(trimmed, out host, out port);
        }

        // 多协议形式：按 ';' 拆段，每段 "协议=host:port"。Windows 不区分 ProxyEnable 下的
        // 各协议启用状态，这里只认 https 段（其次 http）作为 PAC 兜底代理。
        string? https = null;
        string? http = null;
        foreach (string raw in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string segment = raw.Trim();
            int eq = segment.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string scheme = segment[..eq].Trim().ToLowerInvariant();
            string endpoint = segment[(eq + 1)..].Trim();
            if (scheme == "https" && https is null)
            {
                https = endpoint;
            }
            else if (scheme == "http" && http is null)
            {
                http = endpoint;
            }
        }

        if (https is not null && TryParseProxyEndpoint(https, out host, out port))
        {
            return true;
        }

        if (http is not null && TryParseProxyEndpoint(http, out host, out port))
        {
            return true;
        }

        // 只有 socks（或无法解析）：回落 DIRECT 更安全。
        return false;
    }

    /// <summary>解析单个 "host:port" 端点，主机名非空且端口有效才算成功。</summary>
    private static bool TryParseProxyEndpoint(string endpoint, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        string trimmed = endpoint.Trim();
        int colon = trimmed.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(trimmed[(colon + 1)..], out port) || port <= 0 || port > 65535)
        {
            return false;
        }

        host = trimmed[..colon].Trim();
        return host.Length > 0;
    }

    /// <summary>PAC 兜底：非 GitHub 流量走原手动代理（仅当其端口此刻有人监听），否则 DIRECT。</summary>
    private async Task<string> ResolveFallbackAsync()
    {
        string origin = OriginalProxyServer.Trim();
        if (origin.StartsWith(PacFallbackPrefix, StringComparison.OrdinalIgnoreCase))
        {
            // 用户原本走 PAC 脚本（AutoConfigUrl 有值）。PAC 的 PROXY 指令只能写代理地址、
            // 无法嵌套另一个 PAC 脚本，且该脚本是浏览器在取本 PAC 之前已经评过的——
            // 此时对非 GitHub 流量回落 DIRECT 最安全（绝不输出非法的 PROXY 指令引到坏地址）。
            return "DIRECT";
        }

        if (!TrySelectFallbackProxy(origin, out string host, out int port))
        {
            return "DIRECT";
        }

        string endpoint = $"{host}:{port}";
        return await IsPortListeningAsync(endpoint).ConfigureAwait(false)
            ? $"PROXY {endpoint}"
            : "DIRECT"; // 原代理已失效：指向死端口会让所有非 GitHub 页面卡死。
    }

    /// <summary>端口探测结果缓存（浏览器可能反复拉 PAC，避免每次都同步探测 1s）。</summary>
    private static readonly object _portProbeGate = new();
    private static string? _portProbeServer;
    private static bool _portProbeResult;
    private static DateTime _portProbeUtc = DateTime.MinValue;
    private static readonly TimeSpan PortProbeCacheTtl = TimeSpan.FromSeconds(10);

    /// <summary>探测 host:port 是否有进程在监听（1s 超时），结果缓存 10s。
    /// 用于判断原手动代理是否还活着；连接处理里同步探测很贵，缓存挡住重复探测。</summary>
    private static async Task<bool> IsPortListeningAsync(string endpoint)
    {
        string trimmed = endpoint.Trim();
        if (!TryParseProxyEndpoint(trimmed, out string host, out int port))
        {
            return false;
        }

        lock (_portProbeGate)
        {
            if (string.Equals(_portProbeServer, endpoint, StringComparison.Ordinal)
                && DateTime.UtcNow - _portProbeUtc < PortProbeCacheTtl)
            {
                return _portProbeResult;
            }
        }

        bool listening = await ProbePortOnceAsync(host, port).ConfigureAwait(false);

        lock (_portProbeGate)
        {
            _portProbeServer = endpoint;
            _portProbeResult = listening;
            _portProbeUtc = DateTime.UtcNow;
        }

        return listening;
    }

    /// <summary>真正发起一次异步探测（1s 超时），不做缓存。用异步连接而非
    /// BeginConnect+WaitOne：后者会在 async PAC 下发路径里同步阻塞线程池线程 1s。</summary>
    private static async Task<bool> ProbePortOnceAsync(string host, int port)
    {
        try
        {
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task WriteRawAsync(NetworkStream stream, string text)
    {
        // Latin1 而非 ASCII：请求头是按 Latin1 解码的，非 ASCII 字节（0x80-0xFF）用
        // ASCII 重编码会变 '?' 损坏数据，Latin1 原样保留（ASCII 字节两者结果相同）。
        byte[] bytes = Encoding.Latin1.GetBytes(text);
        await stream.WriteAsync(bytes.AsMemory());
        await stream.FlushAsync();
    }

    /// <summary>系统 DNS 解析（快路径优先），只取有效的公网 IPv4。</summary>
    private static async Task<IReadOnlyList<string>> SystemDnsResolveAsync(string host, CancellationToken ct)
    {
        // 系统 DNS 不自带超时：坏 DNS 会每次干等 5-15s。给一个独立 1.5s 超时，
        // 超时直接抛给调用方落到 DoH，不拖慢主链路。
        using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dnsCts.CancelAfter(TimeSpan.FromSeconds(1.5));
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, dnsCts.Token);
        var valid = new List<string>();
        foreach (var a in addresses)
        {
            if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                continue; // 跳过 IPv6。
            }

            string ip = a.ToString();
            if (ip == "0.0.0.0" || ip == "255.255.255.255")
            {
                continue; // 被污染返回的无效地址。
            }

            valid.Add(ip);
        }

        return valid;
    }

    /// <summary>
    /// CONNECT 目标是否属于 GitHub 相关域名（主站、子域名、usercontent 资源域）。
    /// 大小写不敏感；精确匹配 github.com，其余按 *.github.com / *.githubusercontent.com 通配。
    /// </summary>
    private static bool IsGitHubHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        return normalized.Equals("github.com", StringComparison.Ordinal)
            || normalized.EndsWith(".github.com", StringComparison.Ordinal)
            || normalized.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    private static bool TryParseHostPort(string target, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        int colon = target.LastIndexOf(':');
        if (colon < 0)
        {
            return false;
        }

        host = target[..colon];
        return host.Length > 0 && int.TryParse(target[(colon + 1)..], out port) && port is > 0 and <= 65535;
    }

    /// <summary>空闲且无活跃隧道时，把工作集还给系统。</summary>
    private void MaybeTrim(object? _)
    {
        if (Volatile.Read(ref _activeConnections) != 0)
        {
            return;
        }

        long last = Volatile.Read(ref _lastActivityTicks);
        if (last == 0 || DateTime.UtcNow.Ticks - last < TimeSpan.FromSeconds(60).Ticks)
        {
            return;
        }

        TrimWorkingSet();
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    private static void TrimWorkingSet()
    {
        // 不做 GC.Collect：本工具关了并发 GC（封顶工作集），全量 GC 是 stop-the-world，
        // 会把 UI 线程也冻住。只把工作集还给 OS，让系统按需要回页面。
        SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
    }

    public void Dispose()
    {
        _healthChecker?.Dispose();
        _healthChecker = null;
        _trimTimer?.Dispose();
        _trimTimer = null;
        _acceptCts?.Cancel();
        _listener?.Stop();
        _listener?.Dispose();
        _listener = null;
        _acceptCts?.Dispose();
        _acceptCts = null;
    }
}
