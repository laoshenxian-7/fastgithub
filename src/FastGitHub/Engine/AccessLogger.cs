using System.Globalization;
using System.IO;
using System.Text;

namespace FastGitHub.Engine;

/// <summary>访问日志结果：OK / FAILED。</summary>
public enum AccessOutcome
{
    Ok,
    Failed,
}

/// <summary>
/// 访问日志分类（替代自由文本 reason，可直接聚合统计）。
/// 慢成功是成功但 ≥5s 的访问；换IP重连成功是握手即死后本连接内换 IP 接管。
/// </summary>
public enum AccessCategory
{
    /// <summary>成功且秒开（不落盘，仅作枚举占位）。</summary>
    FastOk,
    /// <summary>成功但 ≥5s。</summary>
    Slow,
    /// <summary>全候选连不通 / 504。</summary>
    ConnectFailed,
    /// <summary>TCP 通但 TLS ClientHello 转发失败（握手后即死）。</summary>
    HandshakeDeath,
    /// <summary>隧道建立后上游断开（body 转发失败 / pump 中途抛错）。</summary>
    UpstreamDead,
    /// <summary>握手即死后本连接内换 IP 重连成功。</summary>
    Reconnected,
}

/// <summary>
/// 访问日志写入器：结构化为行格式，失败/慢访问全域名记录，按天轮转 + 7 天清理。
/// 行格式：`时间 域名 结果 耗时ms [ip=..] [attempts=..] cat=分类 [reason=..]`
/// 写入失败绝不影响代理本体（所有 IO 吞异常）。
/// </summary>
public sealed class AccessLogger
{
    private const long MaxFileBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private readonly string _logDirectory;
    private readonly object _gate = new();
    private readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private StreamWriter? _writer;
    private string _currentDate = "";
    private long _currentBytes;

    public AccessLogger(string? logDirectory = null)
    {
        _logDirectory = logDirectory ?? AppContext.BaseDirectory;
        CleanupOldFiles();
    }

    /// <summary>落盘一条记录。分类 FastOk 且 <5s 的成功不记（正常秒开，保持精简）。</summary>
    public void Log(string host, AccessOutcome outcome, double elapsedMs, string? ip, int attempts, AccessCategory category, string? reason = null)
    {
        // 慢成功（Slow）与重连成功（Reconnected）不论耗时都记——前者是劣化趋势，
        // 后者是换 IP 自愈的关键取证事件。其余成功 <5s 不记（正常秒开，保持精简）。
        if (outcome == AccessOutcome.Ok
            && category != AccessCategory.Slow
            && category != AccessCategory.Reconnected
            && elapsedMs < 5000)
        {
            return;
        }

        string line =
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {host} {(outcome == AccessOutcome.Ok ? "OK" : "FAILED")} {elapsedMs:F0}ms" +
            (ip is null ? string.Empty : " ip=" + ip) +
            $" attempts={Math.Max(1, attempts)}" +
            $" cat={category}" +
            (reason is null ? string.Empty : " reason=" + reason);

        try
        {
            lock (_gate)
            {
                EnsureWriterLocked();
                _writer!.WriteLine(line);
                _writer.Flush();
                // 显式 Flush 保留：日志只记失败/慢/换 IP，频率低、syscall 代价可忽略；
                // 换来的是失败风暴时 tail 日志实时可见（缓冲态数据不落盘）。
                _currentBytes += Encoding.UTF8.GetByteCount(line) + 2;
                if (_currentBytes > MaxFileBytes)
                {
                    RollLocked();
                }
            }
        }
        catch (Exception)
        {
            // 日志失败绝不影响代理本体。
        }
    }

    private void EnsureWriterLocked()
    {
        string today = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (_writer is not null && today == _currentDate)
        {
            return;
        }

        _writer?.Dispose();
        _writer = null;
        _currentBytes = 0;
        _currentDate = today;
        _writer = new StreamWriter(
            Path.Combine(_logDirectory, $"access-{today}.log"), append: true, _utf8);
    }

    /// <summary>单文件超 2MB：改带时刻的新文件继续写（历史不清空）。
    /// 同分钟第二次轮转时文件名追加序号——否则 append:false 会截断前一个文件的内容。</summary>
    private void RollLocked()
    {
        _writer?.Dispose();
        _writer = null;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        string path = Path.Combine(_logDirectory, $"access-{stamp}.log");
        if (File.Exists(path))
        {
            int seq = 1;
            while (File.Exists(Path.Combine(_logDirectory, $"access-{stamp}-{seq}.log")))
            {
                seq++;
            }

            path = Path.Combine(_logDirectory, $"access-{stamp}-{seq}.log");
        }

        _writer = new StreamWriter(path, append: false, _utf8);
        _currentBytes = 0;
    }

    /// <summary>启动时清理 7 天前的 access-*.log。</summary>
    private void CleanupOldFiles()
    {
        try
        {
            if (!Directory.Exists(_logDirectory))
            {
                return;
            }

            DateTime cutoff = DateTime.Now - Retention;
            foreach (string file in Directory.GetFiles(_logDirectory, "access-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception)
                {
                    // 单个文件删不掉不影响其它。
                }
            }
        }
        catch (Exception)
        {
            // 目录不可访问：跳过清理，不影响本体。
        }
    }
}
