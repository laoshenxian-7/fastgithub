using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace FastGitHub.Engine;

/// <summary>
/// 后台链路体检：按域名轮换探测各域名池内 IP，做"带该域名 SNI 的 TLS 握手"实测，
/// 把结果写回对应的域名池，让连接优先使用此刻真正可用的 IP。
/// 池数据只对本域名负责（主站与子域名 IP 段不同，混池会把主站数据错派给子域名）。
/// 探测只握手、发一个 HTTP GET，不传页面流量，极轻量；有活跃隧道时自动降频。
/// 注意：探测必须带该域名 SNI——裸 IP 探测会给出假阳性（实测某些 IP
/// 只在 SNI 不是 github.com 时通，带正确域名反而被掐）。
/// </summary>
public sealed class LinkHealthChecker : IDisposable
{
    private const int ProbePort = 443;

    /// <summary>
    /// 每轮体检的 IP 数（空闲时，仅主站池）。4 轮 × 30s = 2 分钟探遍 12 个候选，
    /// 远小于质量分 TTL（6 分钟），坏窗口翻好的瞬间池里总有新鲜数据。
    /// 子域名池每轮至多探 1 个（只探 lastGood 动态地址，见 GitHubIpPool.GetProbeTargets）。
    /// </summary>
    private const int IdlePerCycle = 3;

    private readonly GitHubIpPool _ipPool;
    private readonly TimeSpan _tcpTimeout;
    private readonly TimeSpan _tlsTimeout;
    private readonly TimeSpan _httpTimeout;
    private readonly Func<bool> _isBusy;
    private readonly int _perCycle;
    private readonly object _gate = new();

    private System.Threading.Timer? _timer;
    private int _round;
    private bool _running;

    /// <param name="ipPool">质量分写回的目标池（按域名分池）。</param>
    /// <param name="isBusy">有活跃隧道时返回 true，体检降频。</param>
    /// <param name="tcpTimeout">TCP 连接超时。</param>
    /// <param name="tlsTimeout">TLS 握手超时。</param>
    /// <param name="httpTimeout">HTTP 层（发 GET + 读状态行）超时。</param>
    /// <param name="perCycle">每轮体检每池的 IP 数（轮换覆盖全池）。</param>
    public LinkHealthChecker(
        GitHubIpPool ipPool,
        Func<bool>? isBusy = null,
        TimeSpan? tcpTimeout = null,
        TimeSpan? tlsTimeout = null,
        int perCycle = IdlePerCycle,
        TimeSpan? httpTimeout = null)
    {
        _ipPool = ipPool ?? throw new ArgumentNullException(nameof(ipPool));
        _isBusy = isBusy ?? (() => false);
        _tcpTimeout = tcpTimeout ?? TimeSpan.FromSeconds(1.5);
        _tlsTimeout = tlsTimeout ?? TimeSpan.FromSeconds(3);
        _httpTimeout = httpTimeout ?? TimeSpan.FromSeconds(3);
        _perCycle = Math.Max(1, perCycle);
    }

    /// <summary>
    /// 启动体检循环：首轮 45s 后开始（避开启动瞬间），之后每 30s 一轮。
    /// 每轮并发探测所有活跃域名池（主站 + 已建池子域名）。
    /// </summary>
    public void Start()
    {
        if (_timer is not null)
        {
            return;
        }

        _timer = new System.Threading.Timer(OnTick, null, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// 启动预热：不等首轮 45s，先跑一轮体检（每池头部 perCycle 个 IP），
    /// 让主站头部候选一开加速就有实测质量数据；周期体检轮转补齐全池。
    /// 与周期体检共用 _running 互斥：预热在跑时 tick 跳过，预热后 tick 补测。
    /// </summary>
    public async Task WarmUpAsync()
    {
        lock (_gate)
        {
            if (_running)
            {
                return; // 已有体检/预热在跑。
            }
            _running = true;
        }

        try
        {
            if (_isBusy())
            {
                return; // 正在服务用户连接，预热让路。
            }

            IReadOnlyList<string> hosts = GetActiveHosts();
            var probes = new List<Task>(hosts.Count);
            foreach (string host in hosts)
            {
                probes.Add(ProbePoolAsync(host));
            }
            await Task.WhenAll(probes).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 预热是尽力而为，失败不影响代理本体。
        }
        finally
        {
            lock (_gate)
            {
                _running = false;
            }
        }
    }

    /// <summary>
    /// 当前活跃域名池列表（主站恒在 + 池已建的所有子域名）。
    /// 池建即知（LocalProxy 连接时 PoolFor 建池），无需另行注册。
    /// </summary>
    private IReadOnlyList<string> GetActiveHosts()
    {
        var hosts = new List<string>(_ipPool.GetKnownHosts());
        if (!hosts.Contains("github.com", StringComparer.OrdinalIgnoreCase))
        {
            hosts.Insert(0, "github.com"); // 没接过任何连接时至少预热主站。
        }
        return hosts;
    }

    private async void OnTick(object? _)
    {
        lock (_gate)
        {
            if (_running)
            {
                return; // 上一轮还没跑完，跳过本轮。
            }
            _running = true;
        }

        try
        {
            // 轮换计数每池独立推进：池被注册/移除时 start 可能跳位，但轮换只求覆盖，
            // 跳过一轮自愈、下一轮回到正位（探测数即步长，窗口首尾相接）。
            int round = _round++;
            // 降级为忙时降频：从"同时探全部池 × perCycle"降到"只探主站 × 2"。
            // 注意不再完全跳过：子域名连通性也要持续刷新。
            bool busy = _isBusy();
            // 下限 2（不是 1）：整数除法 _perCycle/2 在 _perCycle=3 时会得 1，
            // 主站池扫完一圈要 12 轮 × 30s = 6 分钟，恰等于质量分 TTL——
            // "坏窗口翻好时池里总有新鲜数据"的保证被削弱。Math.Min 夹回闲时值：
            // 注入 perCycle<2 时忙时不该探得比闲时还多。
            int perCycle = busy ? Math.Min(_perCycle, Math.Max(2, _perCycle / 2)) : _perCycle;
            IReadOnlyList<string> hosts = GetActiveHosts();
            var probes = new List<Task>(hosts.Count);
            foreach (string host in hosts)
            {
                probes.Add(ProbePoolAsync(host, round, perCycle));
            }
            await Task.WhenAll(probes).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 体检是尽力而为，失败不影响代理本体。
        }
        finally
        {
            lock (_gate)
            {
                _running = false;
            }
        }
    }

    /// <summary>对单个域名的池串行探测一轮（各池之间并发，池内串行）。</summary>
    private async Task ProbePoolAsync(string host, int? round = null, int? perCycle = null)
    {
        int r = round ?? 0;
        int n = perCycle ?? _perCycle;
        IReadOnlyList<string> targets = _ipPool.GetProbeTargets(host, n, r);
        foreach (string ip in targets)
        {
            await ProbeOneAsync(ip, host).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 探测单个 IP 对 host：TCP 连通 + 带 host SNI 的 TLS 握手（校验证书，与浏览器一致）
    /// + 发一个 HTTP GET，要求拿到 2xx/3xx 才算可用。
    /// 只握手会被 Pages CDN 之类的 IP 假阳性骗过（握手能过但对 github.com 返回 404），
    /// 所以必须走到 HTTP 层确认这个 IP 真的在提供该域名服务。
    /// </summary>
    private async Task ProbeOneAsync(string ip, string host)
    {
        IPAddress address;
        try
        {
            address = IPAddress.Parse(ip);
        }
        catch (Exception)
        {
            _ipPool.ReportQuality(host, ip, false, 0);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        using var tcp = new TcpClient();
        tcp.NoDelay = true;
        // TCP 阶段独立超时，与 TLS/HTTP 各自独立，互不拖累。
        using var tcpCts = new CancellationTokenSource();
        tcpCts.CancelAfter(_tcpTimeout);
        try
        {
            await tcp.ConnectAsync(address, ProbePort, tcpCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _ipPool.ReportQuality(host, ip, false, 0);
            return;
        }

        // 默认校验证书（targetHost=host）：证书不对的 IP 直接判不可用。
        using var ssl = new SslStream(tcp.GetStream(), false);
        // TLS 握手必须可取消：用带 CancellationToken 的重载，否则慢握手会挂住、
        // 令牌取消也无效，体检循环停摆。
        using var tlsCts = new CancellationTokenSource();
        tlsCts.CancelAfter(_tlsTimeout);
        try
        {
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };
            await ssl.AuthenticateAsClientAsync(options, tlsCts.Token).ConfigureAwait(false);

            // HTTP 层确认：GET / 要拿到 2xx/3xx（Pages CDN 会握手成功但回 404，必须排除）。
            byte[] request = Encoding.Latin1.GetBytes(
                $"GET / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: FastGitHub-Probe\r\nConnection: close\r\n\r\n");
            using var httpCts = new CancellationTokenSource();
            httpCts.CancelAfter(_httpTimeout);
            await ssl.WriteAsync(request.AsMemory(), httpCts.Token).ConfigureAwait(false);

            // 单次 ReadAsync 不保证读满状态行或读到 \r\n，拆包会误判；循环读到出现 \r\n 或超时。
            var head = new byte[64];
            int read = 0;
            while (read < head.Length)
            {
                int n = await ssl.ReadAsync(head.AsMemory(read, head.Length - read), httpCts.Token).ConfigureAwait(false);
                if (n <= 0)
                {
                    break; // 对端关闭。
                }

                read += n;
                if (read >= 2 && head[read - 2] == (byte)'\r' && head[read - 1] == (byte)'\n')
                {
                    break; // 状态行读完。
                }
            }

            if (read < 12)
            {
                _ipPool.ReportQuality(host, ip, false, 0);
                return;
            }

            // 状态行形如 "HTTP/1.1 200 ..."，取第 9-12 位状态码。
            string statusLine = Encoding.Latin1.GetString(head, 0, Math.Min(read, 64));
            if (!statusLine.StartsWith("HTTP/"))
            {
                _ipPool.ReportQuality(host, ip, false, 0);
                return;
            }

            int code = 0;
            for (int i = 9; i < Math.Min(read, 12); i++)
            {
                if (head[i] >= (byte)'0' && head[i] <= (byte)'9')
                {
                    code = code * 10 + (head[i] - (byte)'0');
                }
            }

            if (code < 200 || code >= 400)
            {
                _ipPool.ReportQuality(host, ip, false, 0); // 404/403 等：这个 IP 不提供该域名服务。
                return;
            }
        }
        catch (Exception)
        {
            _ipPool.ReportQuality(host, ip, false, 0);
            return;
        }

        _ipPool.ReportQuality(host, ip, true, stopwatch.Elapsed.TotalMilliseconds);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}