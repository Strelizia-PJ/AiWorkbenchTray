using System.Diagnostics;
using System.Drawing;
using Microsoft.Win32;

namespace AiWorkbenchTray;

/// <summary>
/// Windows 右下角系统托盘主控制器
/// 提供右键一键启动、打开 Clash、测通、收工（关 AI+关 TUN）、全关（关 AI+关 Clash）、开机自启以及左键查看状态。
/// </summary>
public sealed class TrayAppContext : ApplicationContext
{
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "AiWorkbenchTray";
    // 嵌入的多尺寸托盘图标（Assets\app.ico 与 Assets\app-busy.ico）
    private const string IdleIconResourceName = "AiWorkbenchTray.Icons.Idle.ico";
    private const string BusyIconResourceName = "AiWorkbenchTray.Icons.Busy.ico";

    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _itemLaunchAg;
    private readonly ToolStripMenuItem _itemLaunchBoth;
    private readonly ToolStripMenuItem _itemLaunchCodex;
    private readonly ToolStripMenuItem _itemOpenClashTun;
    private readonly ToolStripMenuItem _itemOpenClashWithoutTun;
    private readonly ToolStripMenuItem _itemTestProxy;
    private readonly ToolStripMenuItem _itemShutdownTun;
    private readonly ToolStripMenuItem _itemShutdownAll;
    private readonly ToolStripMenuItem _itemAutoStart;
    private readonly Icon _idleIcon;
    private readonly Icon _busyIcon;

    // 防止用户连续点击触发并发启停冲突
    private bool _isBusy;
    private int _tunStatusVersion;

    public TrayAppContext()
    {
        _idleIcon = LoadTrayIcon(IdleIconResourceName);
        _busyIcon = LoadTrayIcon(BusyIconResourceName);

        _itemLaunchAg = new ToolStripMenuItem("一键启动 (Antigravity)", null, async (_, _) => await RunStartupFlowAsync(launchAntigravity: true, launchCodex: false));
        _itemLaunchBoth = new ToolStripMenuItem("一键启动 (Antigravity + Codex)", null, async (_, _) => await RunStartupFlowAsync(launchAntigravity: true, launchCodex: true));
        _itemLaunchCodex = new ToolStripMenuItem("一键启动 (仅 Codex)", null, async (_, _) => await RunStartupFlowAsync(launchAntigravity: false, launchCodex: true));
        _itemOpenClashTun = new ToolStripMenuItem("打开 Clash（TUN）", null, async (_, _) => await RunOpenClashAsync(enableTun: true));
        _itemOpenClashWithoutTun = new ToolStripMenuItem("打开 Clash（非 TUN）", null, async (_, _) => await RunOpenClashAsync(enableTun: false));
        _itemTestProxy = new ToolStripMenuItem("仅测试代理连通性", null, async (_, _) => await RunProbeOnlyAsync())
        {
            Enabled = false
        };

        _itemShutdownTun = new ToolStripMenuItem("收工：关闭 AI + 关闭 TUN（保留 Clash）", null, async (_, _) => await RunShutdownTunOnlyAsync());
        _itemShutdownAll = new ToolStripMenuItem("全关：关闭 AI + 关闭 Clash", null, async (_, _) => await RunShutdownAllAsync());

        _itemAutoStart = new ToolStripMenuItem("开机自启", null, (_, _) => ToggleAutoStart())
        {
            Checked = IsAutoStartEnabled()
        };

        var itemExit = new ToolStripMenuItem("退出托盘", null, (_, _) => ExitApp());

        _menu = new ContextMenuStrip();
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _itemLaunchAg,
            _itemLaunchBoth,
            _itemLaunchCodex,
            _itemOpenClashTun,
            _itemOpenClashWithoutTun,
            _itemTestProxy,
            new ToolStripSeparator(),
            _itemShutdownTun,
            _itemShutdownAll,
            new ToolStripSeparator(),
            _itemAutoStart,
            itemExit
        });
        _menu.Opening += async (_, _) => await RefreshTestProxyAvailabilityAsync();

        _trayIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "AI 工作台控制中心（左键看状态 / 右键菜单）",
            ContextMenuStrip = _menu,
            Visible = true
        };

        // 左键单击托盘图标时，实时展示当前状态气泡
        _trayIcon.MouseClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                await ShowCurrentStatusAsync();
            }
        };

        ShowTip("AI 工作台已就绪", "左键点击查看实时状态，右键选择一键启动或一键关闭。", ToolTipIcon.Info);
    }

    /// <summary>
    /// 从嵌入的多尺寸 .ico 中取出与当前 DPI 下托盘尺寸最匹配的一帧
    /// </summary>
    private static Icon LoadTrayIcon(string resourceName)
    {
        using var stream = typeof(TrayAppContext).Assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            throw new InvalidOperationException($"缺少嵌入的托盘图标资源：{resourceName}");
        }
        // 图标数据在构造时已完整读入内存，流可以随即释放
        return new Icon(stream, SystemInformation.SmallIconSize);
    }

    /// <summary>
    /// 切换忙碌状态，禁用动作菜单防止并发冲突
    /// </summary>
    private void SetBusy(bool busy, string? statusText = null)
    {
        _isBusy = busy;
        _trayIcon.Icon = busy ? _busyIcon : _idleIcon;
        _trayIcon.Text = statusText ?? "AI 工作台控制中心（左键看状态 / 右键菜单）";

        _itemLaunchAg.Enabled = !busy;
        _itemLaunchBoth.Enabled = !busy;
        _itemLaunchCodex.Enabled = !busy;
        _itemOpenClashTun.Enabled = !busy;
        _itemOpenClashWithoutTun.Enabled = !busy;
        _itemShutdownTun.Enabled = !busy;
        _itemShutdownAll.Enabled = !busy;

        // 启停操作可能改变 TUN 状态，使操作前的查询结果失效。
        _tunStatusVersion++;
        _itemTestProxy.Enabled = false;
        if (!busy && _menu.Visible)
        {
            _ = RefreshTestProxyAvailabilityAsync();
        }
    }

    private async Task RefreshTestProxyAvailabilityAsync()
    {
        var version = ++_tunStatusVersion;
        _itemTestProxy.Enabled = false;
        if (_isBusy) return;

        try
        {
            var status = await Task.Run(ClashController.GetStatusAsync);
            if (version == _tunStatusVersion && !_isBusy && !_menu.IsDisposed)
            {
                _itemTestProxy.Enabled = status.TunEnabled;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"读取测通菜单的 TUN 状态失败：{ex.Message}");
        }
    }

    private void ShowTip(string title, string text, ToolTipIcon icon)
    {
        // 使用自绘右下角浮窗，彻底避免 Windows 11 重启后或勿扰模式下系统 BalloonTip 被静默吞掉的问题
        ToastPopup.ShowToast(title, text, icon, icon == ToolTipIcon.Error ? 6000 : 4200);
    }

    /// <summary>
    /// 将三路测通结果格式化为紧凑 2 行短文本，确保右下角通知第一眼显示完整
    /// </summary>
    private static string FormatCompactProbes(List<ProbeResult> results)
    {
        static string ShortItem(ProbeResult r) =>
            r.Ok ? $"{r.Name} {r.StatusCode}({r.LatencyMs}ms)" : $"{r.Name} 断";

        if (results.Count >= 3)
        {
            return $"{ShortItem(results[0])} | {ShortItem(results[1])}\n{ShortItem(results[2])}";
        }
        return string.Join(" | ", results.Select(ShortItem));
    }

    /// <summary>
    /// 左键点击：读取并展示当前 Clash / TUN / 系统代理 / AI 进程状态（极简两行）
    /// </summary>
    private async Task ShowCurrentStatusAsync()
    {
        try
        {
            var s = await Task.Run(ClashController.GetStatusAsync);
            var clashPart = s.ClashRunning ? $"{s.ClashMode}(:{s.MixedPort})" : "关";
            var msg =
                $"Clash:{clashPart} | TUN:{(s.TunEnabled ? "开" : "关")} | 代理:{(s.SystemProxyEnabled ? "开" : "关")}\n" +
                $"反重力:{(s.AntigravityRunning ? "开" : "关")} | Codex:{(s.CodexRunning ? "开" : "关")}";
            ShowTip("工作台状态", msg, ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            ShowTip("读取状态失败", ex.Message, ToolTipIcon.Warning);
        }
    }

    /// <summary>
    /// 一键启动主流程：打开 Clash（规则+系统代理+TUN）-> 实测三路连通（最多重试3次）-> 启动目标应用
    /// </summary>
    private async Task RunStartupFlowAsync(bool launchAntigravity, bool launchCodex)
    {
        if (_isBusy) return;
        SetBusy(true, "AI 工作台：正在启动 Clash 并测通代理...");
        try
        {
            var port = await Task.Run(ClashController.EnsureClashRuleSysProxyTunAsync);
            var launched = (launchAntigravity, launchCodex) switch
            {
                (true, true) => "反重力 + Codex",
                (true, false) => "反重力",
                _ => "Codex"
            };

            // 支持测不通时弹窗让用户选择：重试 / 强行启动 / 取消
            while (true)
            {
                var (allCoreOk, results) = await Task.Run(() => ClashController.TestConnectivityAsync(port, maxAttempts: 3));
                var compact = FormatCompactProbes(results);

                if (allCoreOk)
                {
                    ClashController.LaunchApps(launchAntigravity, launchCodex);
                    ShowTip($"已启动 {launched}", compact, ToolTipIcon.Info);
                    break;
                }

                // 3 次重试后仍不通，弹出原生对话框让用户决定
                var detail = string.Join("\n", results.Select(r => $"{(r.Ok ? "[通]" : "[断]")} {r.Name}: {r.Detail}"));
                var choice = MessageBox.Show(
                    $"代理连通性测试未通过（已重试 3 次）：\n\n{detail}\n\n" +
                    "中止 = 取消启动 | 重试 = 重新测试 | 忽略 = 仍强行打开",
                    "AI 工作台 - 代理未连通",
                    MessageBoxButtons.AbortRetryIgnore,
                    MessageBoxIcon.Warning
                );

                if (choice == DialogResult.Retry)
                {
                    continue;
                }
                if (choice == DialogResult.Ignore)
                {
                    ClashController.LaunchApps(launchAntigravity, launchCodex);
                    ShowTip($"已强行启动 {launched}", "代理异常，已继续打开应用。", ToolTipIcon.Warning);
                    break;
                }

                ShowTip("已取消启动", "代理未连通，已停止打开应用。", ToolTipIcon.Info);
                break;
            }
        }
        catch (Exception ex)
        {
            ShowTip("一键启动失败", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// 启动 Clash 或切换已运行实例的 TUN 模式
    /// </summary>
    private async Task RunOpenClashAsync(bool enableTun)
    {
        if (_isBusy) return;
        var tunState = enableTun ? "开" : "关";
        SetBusy(true, $"AI 工作台：正在配置 Clash（TUN {tunState}）...");
        try
        {
            await Task.Run(() => ClashController.EnsureClashRuleSysProxyAsync(enableTun));
            ShowTip($"Clash 已就绪（TUN {tunState}）", "规则模式 | 系统代理已开", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            ShowTip($"打开 Clash 失败（TUN {tunState}）", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// 仅测试当前代理连通性
    /// </summary>
    private async Task RunProbeOnlyAsync()
    {
        if (_isBusy) return;
        SetBusy(true, "AI 工作台：正在测速...");
        try
        {
            var status = await Task.Run(ClashController.GetStatusAsync);
            if (!status.TunEnabled)
            {
                ShowTip("测试已取消", "TUN 未开启。", ToolTipIcon.Warning);
                return;
            }

            var (allCoreOk, results) = await Task.Run(() => ClashController.TestConnectivityAsync(status.MixedPort, maxAttempts: 1));
            ShowTip(allCoreOk ? "代理连通正常" : "代理连通异常", FormatCompactProbes(results), allCoreOk ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            ShowTip("测试失败", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// 收工方案 A：关闭 Antigravity 和 Codex，然后关闭 Clash 的 TUN 模式（保留 Clash 与系统代理）
    /// </summary>
    private async Task RunShutdownTunOnlyAsync()
    {
        if (_isBusy) return;
        SetBusy(true, "AI 工作台：正在关闭 AI 并关闭 TUN...");
        try
        {
            var (tunClosed, detail) = await Task.Run(ClashController.ShutdownAiAndDisableTunAsync);
            if (tunClosed)
            {
                ShowTip("收工完成", "AI 已关 | TUN: 关 | Clash 保持运行", ToolTipIcon.Info);
            }
            else
            {
                ShowTip("AI 已关，但 TUN 未关闭", detail, ToolTipIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            ShowTip("收工操作异常", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// 收工方案 B：先关闭 Antigravity 和 Codex，然后退出 Clash Verge（并兜底防断网）
    /// </summary>
    private async Task RunShutdownAllAsync()
    {
        if (_isBusy) return;
        SetBusy(true, "AI 工作台：正在全关 AI 与 Clash...");
        try
        {
            await Task.Run(ClashController.ShutdownAllIncludingClashAsync);
            ShowTip("已全部关闭", "反重力、Codex 与 Clash 均已退出", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            ShowTip("全关操作异常", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// 检查与切换当前用户的 Windows 开机自启注册表项
    /// </summary>
    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: false);
        return key?.GetValue(AutoStartValueName) != null;
    }

    private void ToggleAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: true);
            if (key == null) return;

            if (_itemAutoStart.Checked)
            {
                key.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
                _itemAutoStart.Checked = false;
                ShowTip("开机自启已关闭", "下次开机将不再自动运行 AI 工作台托盘。", ToolTipIcon.Info);
            }
            else
            {
                var exePath = Environment.ProcessPath ?? Application.ExecutablePath;
                key.SetValue(AutoStartValueName, $"\"{exePath}\"", RegistryValueKind.String);
                _itemAutoStart.Checked = true;
                ShowTip("开机自启已开启", "下次开机将自动驻留右下角托盘。", ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            ShowTip("设置开机自启失败", ex.Message, ToolTipIcon.Error);
        }
    }

    private void ExitApp()
    {
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _menu.Dispose();
        _idleIcon.Dispose();
        _busyIcon.Dispose();
        ExitThread();
    }
}
