using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace FastGitHub.Engine;

/// <summary>
/// 后台链路体检：空闲时轮流对池内 IP 做"带 github.com SNI 的 TLS 握手"实测，
/// 把结果写回 GitHubIpPool，让主站连接优先使用此刻真正可用的 IP。
/// 探测只握手、不传页面流量，极轻量；有活跃隧道时自动让路。
/// 注意：探测必须带 github.com SNI——裸 IP 探测会给出假阳性（实测某些 IP
/// 只在 SNI 不是 github.com 时通，带正确域名反而被掐）。
/// </summary>
public sealed class LinkHealthChecker : IDisposable
{
    private const string ProbeHost = "github.com";
    private const int ProbePort = 443;

    /// <summary>
    /// 忙时（活跃隧道 ≥2）每 30s 仍探的 IP 数。忙时降到 1 个会让 12 个候选一轮走 6 分钟、
    /// 撞上质量分 TTL（6 分钟）导致高峰期整池过期；2 个让一轮缩到 3 分钟，留足余量
    /// （轮换步长恒等于本轮探测数，窗口平铺候选池，6 轮必探遍 12 个）。
    /// </summary>
    private const int BusyPerCycle = 2;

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

    /// <param name="ipPool">质量分写回的目标池。</param>
    /// <param name="isBusy">有活跃隧道时返回 true，体检让路。</param>
    /// <param name="tcpTimeout">TCP 连接超时。</param>
    /// <param name="tlsTimeout">TLS 握手超时。</param>
    /// <param name="httpTimeout">HTTP 层（发 GET + 读状态行）超时。</param>
    /// <param name="perCycle">每轮体检的 IP 数（轮换覆盖全池）。</param>
    public LinkHealthChecker(
        GitHubIpPool ipPool,
        Func<bool>? isBusy = null,
        TimeSpan? tcpTimeout = null,
        TimeSpan? tlsTimeout = null,
        int perCycle = 3,
        TimeSpan? httpTimeout = null)
    {
        _ipPool = ipPool ?? throw new ArgumentNullException(nameof(ipPool));
        _isBusy = isBusy ?? (() => false);
        _tcpTimeout = tcpTimeout ?? TimeSpan.FromSeconds(1.5);
        _tlsTimeout = tlsTimeout ?? TimeSpan.FromSeconds(3);
        _httpTimeout = httpTimeout ?? TimeSpan.FromSeconds(3);
        _perCycle = Math.Max(1, perCycle);
    }

    /// <summary>启动体检循环：首轮 45s 后开始（避开启动瞬间），之后每 30s 一轮。</summary>
    public void Start()
    {
        if (_timer is not null)
        {
            return;
        }

        _timer = new System.Threading.Timer(OnTick, null, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// 启动预热：对全部候选 IP 并发实测（TCP+TLS+HTTP 三关），把最快的可用 IP 立刻写回池。
    /// 不等首轮 45s——参照 FastGithub 的"持续测速选最快 IP"，池必须一开加速就是热的，
    /// 否则主站连接只能信任系统 DNS 给的"能连但未必最快"的 IP。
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

            IReadOnlyList<string> targets = _ipPool.GetCandidates();
            var probes = new List<Task>(targets.Count);
            foreach (string ip in targets)
            {
                probes.Add(ProbeOneAsync(ip));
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
            // 轮换计数先推进。忙闲两态只差"本轮探几个"，轮换步长恒等于本轮探测数
            //（见 GitHubIpPool.GetProbeTargets），窗口因此首尾相接平铺候选池：
            // 忙时每 30s 探 BusyPerCycle 个，12 个候选 6 轮必探遍（3 分钟 < 质量分 TTL 6 分钟），
            // 高峰期整池不会在轮完之前就整体过期。
            int round = _round++;
            int perCycle = _isBusy() ? BusyPerCycle : _perCycle;

            IReadOnlyList<string> targets = _ipPool.GetProbeTargets(perCycle, round);
            foreach (string ip in targets)
            {
                await ProbeOneAsync(ip).ConfigureAwait(false);
            }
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

    /// <summary>
    /// 探测单个 IP：TCP 连通 + 带 github.com SNI 的 TLS 握手（校验证书，与浏览器一致）
    /// + 发一个真实 HTTP GET，要求拿到 2xx/3xx 才算可用。
    /// 只握手会被 Pages CDN 之类的 IP 假阳性骗过（握手能过但对 github.com 返回 404），
    /// 所以必须走到 HTTP 层确认这个 IP 真的在提供 github.com 服务。
    /// </summary>
    private async Task ProbeOneAsync(string ip)
    {
        IPAddress address;
        try
        {
            address = IPAddress.Parse(ip);
        }
        catch (Exception)
        {
            _ipPool.ReportQuality(ip, false, 0);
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
            _ipPool.ReportQuality(ip, false, 0);
            return;
        }

        // 默认校验证书（targetHost=github.com）：证书不对的 IP 直接判不可用。
        using var ssl = new SslStream(tcp.GetStream(), false);
        // TLS 握手必须可取消：用带 CancellationToken 的重载，否则慢握手会挂住、
        // 令牌取消也无效，体检循环停摆。
        using var tlsCts = new CancellationTokenSource();
        tlsCts.CancelAfter(_tlsTimeout);
        try
        {
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = ProbeHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };
            await ssl.AuthenticateAsClientAsync(options, tlsCts.Token).ConfigureAwait(false);

            // HTTP 层确认：GET / 要拿到 2xx/3xx（Pages CDN 会握手成功但回 404，必须排除）。
            byte[] request = "GET / HTTP/1.1\r\nHost: github.com\r\nUser-Agent: FastGitHub-Probe\r\nConnection: close\r\n\r\n"u8.ToArray();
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
                _ipPool.ReportQuality(ip, false, 0);
                return;
            }

            // 状态行形如 "HTTP/1.1 200 ..."，取第 9-12 位状态码。
            string statusLine = Encoding.Latin1.GetString(head, 0, Math.Min(read, 64));
            if (!statusLine.StartsWith("HTTP/"))
            {
                _ipPool.ReportQuality(ip, false, 0);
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
                _ipPool.ReportQuality(ip, false, 0); // 404/403 等：这个 IP 不提供 github.com 服务。
                return;
            }
        }
        catch (Exception)
        {
            _ipPool.ReportQuality(ip, false, 0);
            return;
        }

        _ipPool.ReportQuality(ip, true, stopwatch.Elapsed.TotalMilliseconds);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
