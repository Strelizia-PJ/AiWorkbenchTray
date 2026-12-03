using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AiWorkbenchTray;

/// <summary>
/// Windows 右下角系统托盘主控制器
/// 提供右键一键启动、测通、收工（关 AI+关 TUN）、全关（关 AI+关 Clash）、开机自启以及左键查看状态。
/// </summary>
public sealed class TrayAppContext : ApplicationContext
{
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "AiWorkbenchTray";

    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _itemLaunchAg;
    private readonly ToolStripMenuItem _itemLaunchBoth;
    private readonly ToolStripMenuItem _itemTestProxy;
    private readonly ToolStripMenuItem _itemShutdownTun;
    private readonly ToolStripMenuItem _itemShutdownAll;
    private readonly ToolStripMenuItem _itemAutoStart;
    private readonly Icon _idleIcon;
    private readonly Icon _busyIcon;

    // 防止用户连续点击触发并发启停冲突
    private bool _isBusy;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    public TrayAppContext()
    {
        _idleIcon = CreateTrayIcon(Color.FromArgb(45, 110, 245));
        _busyIcon = CreateTrayIcon(Color.FromArgb(235, 155, 25));

        _itemLaunchAg = new ToolStripMenuItem("一键启动 (Antigravity)", null, async (_, _) => await RunStartupFlowAsync(launchCodex: false));
        _itemLaunchBoth = new ToolStripMenuItem("一键启动 (Antigravity + Codex)", null, async (_, _) => await RunStartupFlowAsync(launchCodex: true));
        _itemTestProxy = new ToolStripMenuItem("仅测试代理连通性", null, async (_, _) => await RunProbeOnlyAsync());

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
            _itemTestProxy,
            new ToolStripSeparator(),
            _itemShutdownTun,
            _itemShutdownAll,
            new ToolStripSeparator(),
            _itemAutoStart,
            itemExit
        });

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
    /// 动态绘制简洁清晰的圆角托盘图标（无需外部 .ico 文件）
    /// </summary>
    private static Icon CreateTrayIcon(Color bgColor)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(bgColor);
        g.FillEllipse(bgBrush, 2, 2, 28, 28);

        using var font = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Color.White);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("AI", font, textBrush, new RectangleF(1, 2, 30, 29), sf);

        var hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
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
        _itemTestProxy.Enabled = !busy;
        _itemShutdownTun.Enabled = !busy;
        _itemShutdownAll.Enabled = !busy;
    }

    private void ShowTip(string title, string text, ToolTipIcon icon)
    {
        _trayIcon.ShowBalloonTip(3500, title, text, icon);
    }

    /// <summary>
    /// 左键点击：读取并展示当前 Clash / TUN / 系统代理 / AI 进程状态
    /// </summary>
    private async Task ShowCurrentStatusAsync()
    {
        try
        {
            var s = await Task.Run(ClashController.GetStatusAsync);
            var msg =
                $"Clash: {(s.ClashRunning ? $"运行中 ({s.ClashMode}, :{s.MixedPort})" : "未运行")}\n" +
                $"TUN: {(s.TunEnabled ? "已开启" : "已关闭")} | 系统代理: {(s.SystemProxyEnabled ? "已开启" : "已关闭")}\n" +
                $"Antigravity: {(s.AntigravityRunning ? "运行中" : "未运行")} | Codex: {(s.CodexRunning ? "运行中" : "未运行")}";
            ShowTip("AI 工作台当前状态", msg, ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            ShowTip("读取状态失败", ex.Message, ToolTipIcon.Warning);
        }
    }

    /// <summary>
    /// 一键启动主流程：打开 Clash（规则+系统代理+TUN）-> 实测三路连通（最多重试3次）-> 启动目标应用
    /// </summary>
    private async Task RunStartupFlowAsync(bool launchCodex)
    {
        if (_isBusy) return;
        SetBusy(true, "AI 工作台：正在启动 Clash 并测通代理...");
        try
        {
            ShowTip("一键启动中 (1/3)", "正在检查 Clash Verge（规则模式 + 系统代理 + TUN）...", ToolTipIcon.Info);
            var port = await Task.Run(ClashController.EnsureClashRuleSysProxyTunAsync);

            ShowTip("一键启动中 (2/3)", $"正在通过 127.0.0.1:{port} 实测代理连通性...", ToolTipIcon.Info);

            // 支持测不通时弹窗让用户选择：重试 / 强行启动 / 取消
            while (true)
            {
                var (allCoreOk, results) = await Task.Run(() => ClashController.TestConnectivityAsync(port, maxAttempts: 3));
                var summary = string.Join("\n", results.Select(r => $"{(r.Ok ? "[通]" : "[断]")} {r.Name}: {r.Detail}"));

                if (allCoreOk)
                {
                    ClashController.LaunchApps(launchAntigravity: true, launchCodex: launchCodex);
                    var launched = launchCodex ? "Antigravity + Codex" : "Antigravity";
                    ShowTip("一键启动完成", $"已启动 {launched}\n{summary}", ToolTipIcon.Info);
                    break;
                }

                // 3 次重试后仍不通，弹出原生对话框让用户决定
                var choice = MessageBox.Show(
                    $"代理连通性测试未通过（已自动重试 3 次）：\n\n{summary}\n\n" +
                    "点击「中止」= 取消启动\n点击「重试」= 重新测试连通性\n点击「忽略」= 仍强行打开应用",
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
                    ClashController.LaunchApps(launchAntigravity: true, launchCodex: launchCodex);
                    ShowTip("已强行启动", "代理存在异常，已按你的选择继续打开应用。", ToolTipIcon.Warning);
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
    /// 仅测试当前代理连通性
    /// </summary>
    private async Task RunProbeOnlyAsync()
    {
        if (_isBusy) return;
        SetBusy(true, "AI 工作台：正在测速...");
        try
        {
            var status = await Task.Run(ClashController.GetStatusAsync);
            var (allCoreOk, results) = await Task.Run(() => ClashController.TestConnectivityAsync(status.MixedPort, maxAttempts: 1));
            var summary = string.Join("\n", results.Select(r => $"{(r.Ok ? "[通]" : "[断]")} {r.Name}: {r.Detail}"));
            ShowTip(allCoreOk ? "代理连通正常" : "代理连通异常", summary, allCoreOk ? ToolTipIcon.Info : ToolTipIcon.Warning);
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
            await Task.Run(ClashController.ShutdownAiAndDisableTunAsync);
            ShowTip("收工完成", "已关闭 Antigravity 与 Codex，并关闭 TUN 模式（Clash 保持后台运行）。", ToolTipIcon.Info);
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
            ShowTip("已全部关闭", "已关闭 Antigravity、Codex 与 Clash Verge。", ToolTipIcon.Info);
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
