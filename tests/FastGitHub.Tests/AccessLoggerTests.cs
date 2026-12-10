using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FastGitHub.Engine;
using Xunit;

namespace FastGitHub.Tests;

/// <summary>
/// AccessLogger（访问日志落盘）的单元测试。
/// 每个用例都在独立的临时目录里跑，断言的重点是"防哪种回归"而不是覆盖率：
/// 过滤规则、行格式、按天命名、2MB 滚动、7 天清理、UTF-8 无 BOM。
/// </summary>
public sealed class AccessLoggerTests
{
    /// <summary>行格式全文：`时间 域名 结果 耗时ms [ip=..] attempts=N cat=分类 [reason=..]`。</summary>
    private static readonly Regex LinePattern = new(
        @"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) (?<host>\S+) (?<outcome>OK|FAILED) (?<elapsed>\d+)ms" +
        @"(?: ip=(?<ip>\S+))? attempts=(?<attempts>\d+) cat=(?<cat>\w+)(?: reason=(?<reason>.+))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // ---------- 1. 过滤规则 ----------

    [Fact]
    public void Fast_ok_access_is_not_written()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 正常秒开：绝不落盘（access.log 只记异常，防止日常浏览把日志刷爆、淹没故障）。
            logger.Log("github.com", AccessOutcome.Ok, 120, "140.82.112.3", 1, AccessCategory.FastOk);
            logger.Log("api.github.com", AccessOutcome.Ok, 4999, "140.82.112.4", 1, AccessCategory.FastOk);

            Assert.Empty(Directory.GetFiles(dir));
        });
    }

    [Fact]
    public void Failed_access_is_written()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 失败必须留痕，否则线上排查时完全看不到"什么时候哪些域名连不通"。
            logger.Log("github.com", AccessOutcome.Failed, 120, null, 4, AccessCategory.ConnectFailed);

            string[] lines = ReadLines(SingleLogFile(dir));
            Assert.Single(lines);
            Assert.Contains(" FAILED ", lines[0]);
            Assert.Contains("cat=ConnectFailed", lines[0]);
        });
    }

    [Fact]
    public void Slow_success_is_written()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 慢成功（≥5s）是成功的另一面：用户体感很差但不会报错，只能靠日志暴露。
            logger.Log("codeload.github.com", AccessOutcome.Ok, 6000, "140.82.112.9", 2, AccessCategory.Slow);

            string[] lines = ReadLines(SingleLogFile(dir));
            Assert.Single(lines);
            Assert.Contains(" OK ", lines[0]);
            Assert.Contains("cat=Slow", lines[0]);
        });
    }

    [Fact]
    public void Reconnected_success_is_written()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 换 IP 重连成功是质量事件，必须能落盘（IP 池退化的早期信号）。
            // 这里用 ≥5s 的耗时走通"落盘"这条路；<5s 的重连见下面被 Skip 的契约缺口用例。
            logger.Log("github.com", AccessOutcome.Ok, 5200, "140.82.113.1", 2, AccessCategory.Reconnected);

            string[] lines = ReadLines(SingleLogFile(dir));
            Assert.Single(lines);
            Assert.Contains("cat=Reconnected", lines[0]);
        });
    }

    /// <summary>重连事件不论耗时都记（Ok+Reconnected+<5s 也落盘）——换 IP 自愈的关键取证。</summary>
    [Fact]
    public void Fast_reconnected_success_is_written()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            logger.Log("github.com", AccessOutcome.Ok, 40, "140.82.113.1", 2, AccessCategory.Reconnected);

            string[] lines = ReadLines(SingleLogFile(dir));
            Assert.Single(lines);
            Assert.Contains("cat=Reconnected", lines[0]);
        });
    }

    [Fact]
    public void Five_second_boundary_flips_the_filter()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 门槛是 elapsedMs < 5000：4999 不记、5000 记。
            // 防回归：别把边界写成 <=（会漏掉刚好 5s 的慢访问）或把耗时门槛和分类条件弄反。
            logger.Log("github.com", AccessOutcome.Ok, 4999, null, 1, AccessCategory.FastOk);
            Assert.Empty(Directory.GetFiles(dir));

            logger.Log("github.com", AccessOutcome.Ok, 5000, null, 1, AccessCategory.FastOk);

            string[] lines = ReadLines(SingleLogFile(dir));
            Assert.Single(lines);
            Assert.Contains(" 5000ms ", lines[0]);
        });
    }

    // ---------- 2. 行格式 ----------

    [Fact]
    public void Line_contains_every_field_in_expected_order()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 字段顺序和写法直接决定后续能不能用正则/awk 聚合统计，一旦被改写线上日志就断代了。
            logger.Log("api.github.com", AccessOutcome.Failed, 5123, "140.82.112.7", 3,
                AccessCategory.HandshakeDeath, "tls reset");

            string line = Assert.Single(ReadLines(SingleLogFile(dir)));
            Match m = LinePattern.Match(line);
            Assert.True(m.Success, $"行格式不符合契约: {line}");

            Assert.True(DateTime.TryParseExact(
                m.Groups["ts"].Value, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _), "时间戳必须是 yyyy-MM-dd HH:mm:ss");

            Assert.Equal("api.github.com", m.Groups["host"].Value);
            Assert.Equal("FAILED", m.Groups["outcome"].Value);
            Assert.Equal("5123", m.Groups["elapsed"].Value);
            Assert.Equal("140.82.112.7", m.Groups["ip"].Value);
            Assert.Equal("3", m.Groups["attempts"].Value);
            Assert.Equal("HandshakeDeath", m.Groups["cat"].Value);
            Assert.Equal("tls reset", m.Groups["reason"].Value);
        });
    }

    [Fact]
    public void Line_drops_ip_and_reason_segments_when_absent()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // ip / reason 为 null 时整段不出现（不是写空串 ip= ），attempts 下限钳到 1。
            // 防回归：别把可空段写成空值占位，也别把 attempts=0 原样写出去（会误导"没试过就连不上"的解读）。
            logger.Log("github.com", AccessOutcome.Failed, 250, null, 0, AccessCategory.ConnectFailed);

            string line = Assert.Single(ReadLines(SingleLogFile(dir)));
            Assert.DoesNotContain("ip=", line);
            Assert.DoesNotContain("reason=", line);
            Assert.Contains(" attempts=1 ", line);
            Assert.Matches(LinePattern, line);
        });
    }

    // ---------- 3. 按天一个文件 ----------

    [Fact]
    public void Same_day_writes_append_to_one_daily_file()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // DateTime.Now 不可注入，跨天真跑不出来；这里锁住"文件名按天 + 同日追加同一个文件"。
            // 防回归：别把文件名改成固定 access.log（历史归档和按天 grep 都会失效），
            // 也别每次 Log 都 append:false 把前一条冲掉。
            logger.Log("github.com", AccessOutcome.Failed, 100, null, 1, AccessCategory.ConnectFailed);
            logger.Log("api.github.com", AccessOutcome.Failed, 200, null, 1, AccessCategory.UpstreamDead);

            string file = SingleLogFile(dir);
            Assert.Matches(@"^access-\d{8}\.log$", Path.GetFileName(file));
            Assert.Equal(2, ReadLines(file).Length);
        });
    }

    // ---------- 4. 超 2MB 滚动 ----------

    [Fact]
    public void Exceeding_two_megabytes_rolls_to_timestamped_file_without_data_loss()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 单文件过 2MB 后改写到 access-yyyyMMdd-HHmm.log，旧文件保留不清空。
            // 断言"日文件 + 滚动文件的行序号连续 0..N"，同时防两类回归：
            // 一是滚动时把日文件截断/删除（丢历史），二是新行继续写进超限的日文件（文件无上限膨胀）。
            const int padLength = 3996;
            const int total = 530; // 530 × ~4060B ≈ 2.1MB，跨过 2MB 门槛

            for (int i = 0; i < total; i++)
            {
                string reason = "pad" + i.ToString("D4", CultureInfo.InvariantCulture) + new string('x', padLength);
                logger.Log("github.com", AccessOutcome.Failed, 900, null, 1, AccessCategory.ConnectFailed, reason);
            }

            string[] rollFiles = Directory.GetFiles(dir, "access-*-*.log");
            string rollFile = Assert.Single(rollFiles);
            Assert.Matches(@"^access-\d{8}-\d{4}\.log$", Path.GetFileName(rollFile));

            string[] dailyFiles = Directory.GetFiles(dir, "access-????????.log");
            string dailyFile = Assert.Single(dailyFiles);
            Assert.True(new FileInfo(dailyFile).Length > 2 * 1024 * 1024,
                "滚动应发生在日文件超过 2MB 之后，而不是提前");
            Assert.True(ReadLines(rollFile).Length > 0, "滚动后新记录必须写进带时刻的新文件");

            int[] written = ReadLines(dailyFile).Concat(ReadLines(rollFile))
                .Select(l => int.Parse(
                    Regex.Match(l, @"reason=pad(\d{4})").Groups[1].Value, CultureInfo.InvariantCulture))
                .ToArray();

            Assert.Equal(total, written.Length);
            Assert.Equal(Enumerable.Range(0, total), written);
        });
    }

    // ---------- 5. 7 天清理 ----------

    [Fact]
    public void Construction_deletes_only_logs_older_than_seven_days()
    {
        WithLoggerDir(
            setup: dir =>
            {
                string stale = Path.Combine(dir, "access-old.log");
                File.WriteAllText(stale, "stale\r\n");
                File.SetLastWriteTime(stale, DateTime.Now.AddDays(-8));

                string fresh = Path.Combine(dir, "access-recent.log");
                File.WriteAllText(fresh, "fresh\r\n");
                File.SetLastWriteTime(fresh, DateTime.Now.AddDays(-2));

                // 不是 access-*.log 的文件一个都不能碰。
                string unrelated = Path.Combine(dir, "notes.log");
                File.WriteAllText(unrelated, "keep me\r\n");
                File.SetLastWriteTime(unrelated, DateTime.Now.AddDays(-30));
            },
            body: (dir, _) =>
            {
                // 防回归：清理条件写成 >=、差一天，或者把 *.log 都当自己的删掉。
                Assert.False(File.Exists(Path.Combine(dir, "access-old.log")), "8 天前的 access-*.log 必须被清理");
                Assert.True(File.Exists(Path.Combine(dir, "access-recent.log")), "7 天内的日志不能在启动时被删");
                Assert.True(File.Exists(Path.Combine(dir, "notes.log")), "非 access-*.log 的文件不归日志器管");
            });
    }

    // ---------- 6. UTF-8 无 BOM ----------

    [Fact]
    public void Log_file_is_utf8_without_bom()
    {
        WithLoggerDir(setup: null, body: (dir, logger) =>
        {
            // 无 BOM 才能被 tail/awk/grep 当纯文本处理，也保证追加多次不会在文件中段塞进 BOM。
            // 中文 reason 顺带验证真的按 UTF-8 编码，而不是被系统代码页转成问号。
            logger.Log("github.com", AccessOutcome.Failed, 250, null, 2, AccessCategory.UpstreamDead, "上游断开");

            byte[] raw = ReadRawBytes(SingleLogFile(dir));
            Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF,
                "日志文件不能带 UTF-8 BOM");
            Assert.Equal((byte)'2', raw[0]); // 首个字节是年份首位，直接排除 BOM 和空文件

            string text = new UTF8Encoding(false).GetString(raw);
            Assert.Contains("上游断开", text);
            Assert.DoesNotContain('\uFEFF', text);
        });
    }

    // ---------- 基础设施 ----------

    /// <summary>
    /// 建一个独立临时目录，先跑 <paramref name="setup"/>（用于预置旧文件），再构造 AccessLogger，
    /// 结束后关掉日志句柄并尽力删目录。setup 为 null 表示目录保持空。
    /// </summary>
    private static void WithLoggerDir(Action<string>? setup, Action<string, AccessLogger> body)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"fastgithub-accesslog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        AccessLogger? logger = null;
        try
        {
            setup?.Invoke(dir);
            logger = new AccessLogger(dir);
            body(dir, logger);
        }
        finally
        {
            // AccessLogger 没有 Dispose（生产里随进程存活），测试收尾得手工放掉它的写入句柄，
            // 否则 Windows 上临时目录删不掉。
            CloseWriter(logger);
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // 句柄还占着就留给系统临时目录，别让清理噪音盖掉真正的断言失败。
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void CloseWriter(AccessLogger? logger)
    {
        if (logger is null)
        {
            return;
        }

        object? writer = typeof(AccessLogger)
            .GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(logger);
        (writer as IDisposable)?.Dispose();
    }

    private static string SingleLogFile(string dir)
    {
        string file = Assert.Single(Directory.GetFiles(dir, "access-*.log"));
        return file;
    }

    /// <summary>日志器保持写入句柄打开，读取必须显式共享 ReadWrite，否则会 IOException。</summary>
    private static byte[] ReadRawBytes(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string[] ReadLines(string path)
    {
        string text = new UTF8Encoding(false).GetString(ReadRawBytes(path)).TrimStart('\uFEFF');
        return text.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Length > 0)
            .ToArray();
    }
}
