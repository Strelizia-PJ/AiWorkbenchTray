using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AiWorkbenchTray;

/// <summary>
/// 自绘右下角轻量悬浮通知卡片（不依赖容易被 Windows 11 勿扰模式/重启后吞掉的系统 BalloonTip）
/// 特点：置顶、不抢占当前窗口焦点、4 秒自动关闭、点击即关闭、自动贴合任务栏上方。
/// </summary>
public sealed class ToastPopup : Form
{
    private static ToastPopup? _activePopup;
    private readonly System.Windows.Forms.Timer _autoCloseTimer;
    private readonly Color _accentColor;

    // 防止弹窗抢走用户正在输入的窗口焦点
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_TOPMOST (0x08) | WS_EX_TOOLWINDOW (0x80) | WS_EX_NOACTIVATE (0x08000000)
            cp.ExStyle |= 0x08 | 0x80 | 0x08000000;
            return cp;
        }
    }

    private ToastPopup(string title, string message, ToolTipIcon icon, int durationMs)
    {
        _accentColor = icon switch
        {
            ToolTipIcon.Error => Color.FromArgb(232, 72, 85),
            ToolTipIcon.Warning => Color.FromArgb(245, 166, 35),
            _ => Color.FromArgb(56, 132, 255),
        };

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(30, 32, 38);
        Padding = new Padding(16, 12, 16, 12);
        Cursor = Cursors.Hand;

        var titleLabel = new Label
        {
            Text = title,
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
            AutoSize = true,
            MaximumSize = new Size(340, 0),
            Location = new Point(18, 12),
            BackColor = Color.Transparent,
        };

        var bodyLabel = new Label
        {
            Text = message,
            ForeColor = Color.FromArgb(218, 222, 232),
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular),
            AutoSize = true,
            MaximumSize = new Size(340, 0),
            Location = new Point(18, 36),
            BackColor = Color.Transparent,
        };

        Controls.Add(titleLabel);
        Controls.Add(bodyLabel);

        // 根据实际文本宽高自适应卡片尺寸，保证第一眼完整显示不截断
        var contentWidth = Math.Max(titleLabel.PreferredWidth, bodyLabel.PreferredWidth);
        var cardWidth = Math.Clamp(contentWidth + 36, 260, 380);
        bodyLabel.Location = new Point(18, titleLabel.Bottom + 6);
        var cardHeight = bodyLabel.Bottom + 14;
        Size = new Size(cardWidth, cardHeight);

        // 定位到主屏工作区右下角（任务栏正上方留 14px 边距）
        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(workArea.Right - Width - 14, workArea.Bottom - Height - 14);

        // 点击卡片任意位置立即关闭
        Click += (_, _) => Close();
        titleLabel.Click += (_, _) => Close();
        bodyLabel.Click += (_, _) => Close();

        _autoCloseTimer = new System.Windows.Forms.Timer { Interval = Math.Max(1500, durationMs) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };
        _autoCloseTimer.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

        // 绘制细边框与左侧状态色条
        using var borderPen = new Pen(Color.FromArgb(62, 66, 78), 1f);
        e.Graphics.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);

        using var accentBrush = new SolidBrush(_accentColor);
        e.Graphics.FillRectangle(accentBrush, 0, 0, 5, Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _autoCloseTimer.Stop();
            _autoCloseTimer.Dispose();
            if (ReferenceEquals(_activePopup, this))
            {
                _activePopup = null;
            }
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// 在 UI 线程安全弹出右下角浮窗（自动替换上一条未关闭的浮窗）
    /// </summary>
    public static void ShowToast(string title, string message, ToolTipIcon icon = ToolTipIcon.Info, int durationMs = 4200)
    {
        if (_activePopup != null && !_activePopup.IsDisposed)
        {
            _activePopup.Close();
        }
        var popup = new ToastPopup(title, message, icon, durationMs);
        _activePopup = popup;
        popup.Show();
    }
}
