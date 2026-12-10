# 第九轮审查核实与修复（opencode）

核实对象：docs/baogao9.md 的 5 条结论，逐条对源码核实，全部属实，无误报。

## 修复内容（5 条）

1. [P3] 忙时 perCycle 整数除法退化 — LinkHealthChecker 忙时下限 Math.Max(1,_perCycle/2)
   在 _perCycle=3 时得 1，主站池扫完一圈 12 轮 × 30s = 6 分钟恰等于质量分 TTL，
   削弱"坏窗口翻好时池里有新鲜数据"保证。改为 Math.Min(_perCycle, Math.Max(2, _perCycle/2))——下限 2 且夹回闲时值（注入 perCycle<2 时忙时不该探得比闲时还多，code-reviewer 复审追加）。
   （第六轮把常量 2 改成除法时引入的回归。）
2. [P3] verified 串行连接未封顶 — LocalProxy verified 分支传 maxAttempts: 3
   （GetVerifiedCandidates 池全验证后可达 12 个，坏窗口串行白耗 ~12s 才轮到竞速）；
   方法注释同步。preferred 单候选无需封顶。
3. [P3] 窗口图标流提前 dispose — MainWindow 图标改 BitmapImage +
   BitmapCacheOption.OnLoad（EndInit 时像素拷入内存，之后 dispose 流安全）。
4. [P3] 自动开启失败不落盘 — App.xaml.cs 失败分支调 SaveSettings（LastEnabled
   由 IsAccelerating 派生，失败时必为 false），不再每次开机静默重试无提示。
5. [P3] SettingsStore.AtomicWrite 残留 .tmp — 写入/替换失败时清 .tmp 再上抛，
   与 ActiveStateFile.AtomicWrite 行为一致。

## code-reviewer 技能复审追加 nit（已采纳）

App.xaml.cs 失败分支曾显式赋 _parts.Settings.LastEnabled = false——死代码：
SaveSettings 无条件用 IsAccelerating 覆写该值，失败路径上它必为 false。
已删除显式赋值，注释改为说明派生关系。

## 验证

- dotnet build FastGitHub.sln -c Release：0 错误
- dotnet test FastGitHub.Tests：74/74 通过（2m1s）