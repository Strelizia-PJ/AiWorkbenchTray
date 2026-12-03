using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AiWorkbenchTray;

/// <summary>
/// 单条连通性检测结果
/// </summary>
public record ProbeResult(string Name, bool Ok, int StatusCode, long LatencyMs, string Detail);

/// <summary>
/// 当前系统与 AI 工作台实时状态快照
/// </summary>
public record WorkbenchStatus(
    bool ClashRunning,
    string ClashMode,
    bool TunEnabled,
    bool SystemProxyEnabled,
    int MixedPort,
    bool AntigravityRunning,
    bool CodexRunning
);

/// <summary>
/// 负责 Clash Verge Rev、Mihomo Named Pipe API、系统代理、连通性检测及 AI 应用进程控制的核心服务
/// </summary>
public static class ClashController
{
    private static readonly Dictionary<string, string> LocalConfig = LoadLocalConfig();

    public static readonly string ClashExe = ResolvePath(
        envKey: "CLASH_VERGE_EXE",
        configKey: "clashVergeExe",
        fallbackCandidates: new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Clash Verge", "clash-verge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Clash Verge", "clash-verge.exe"),
        }
    );

    public static readonly string ClashConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "io.github.clash-verge-rev.clash-verge-rev"
    );

    public static readonly string AntigravityExe = ResolvePath(
        envKey: "ANTIGRAVITY_EXE",
        configKey: "antigravityExe",
        fallbackCandidates: new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "antigravity", "Antigravity.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Antigravity", "Antigravity.exe"),
        }
    );

    private const string InternetSettingsRegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int DefaultProxyPort = 7897;

    /// <summary>
    /// 从程序目录及向上最多 4 层目录查找可选的 local.config.json（便于开发态与发布态共享本机路径配置）
    /// </summary>
    private static Dictionary<string, string> LoadLocalConfig()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "local.config.json");
                if (!File.Exists(candidate)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(candidate, Encoding.UTF8));
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        result[prop.Name] = prop.Value.GetString()!;
                    }
                }
                break;
            }
        }
        catch
        {
            // 配置文件解析异常时回退到环境变量与默认路径探测
        }
        return result;
    }

    /// <summary>
    /// 按优先级解析本机应用路径：环境变量 > local.config.json > 常见安装目录探测
    /// </summary>
    private static string ResolvePath(string envKey, string configKey, string[] fallbackCandidates)
    {
        var fromEnv = Environment.GetEnvironmentVariable(envKey);
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;

        if (LocalConfig.TryGetValue(configKey, out var fromCfg) && !string.IsNullOrWhiteSpace(fromCfg))
        {
            return fromCfg;
        }

        return fallbackCandidates.FirstOrDefault(File.Exists) ?? fallbackCandidates[0];
    }

    /// <summary>
    /// 动态查找当前活动的 Mihomo Named Pipe 名称（兼容 production / sidecar 等不同内核模式）
    /// </summary>
    public static string? FindMihomoPipeName()
    {
        try
        {
            var pipes = Directory.GetFiles(@"\\.\pipe\").Select(Path.GetFileName).Where(n => n != null).Cast<string>().ToList();
            return pipes.FirstOrDefault(n => n.StartsWith("verge-mihomo-production-", StringComparison.OrdinalIgnoreCase))
                ?? pipes.FirstOrDefault(n => n.StartsWith("verge-mihomo-", StringComparison.OrdinalIgnoreCase))
                ?? pipes.FirstOrDefault(n => n.Contains("mihomo", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从 Clash Verge 配置文件中读取本地 secret（若存在）
    /// </summary>
    private static string ReadClashSecret()
    {
        try
        {
            var yamlPath = Path.Combine(ClashConfigDir, "clash-verge.yaml");
            if (!File.Exists(yamlPath)) return string.Empty;
            var content = File.ReadAllText(yamlPath, Encoding.UTF8);
            var m = Regex.Match(content, @"^secret:\s*([^\r\n#]+)", RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value.Trim().Trim('\'', '"') : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 使用原生的 NamedPipeClientStream 与 Mihomo 内核进行 HTTP/1.1 通信
    /// </summary>
    private static async Task<(int StatusCode, string Body)> RequestMihomoAsync(
        string pipeName, string method, string path, string? jsonBody = null, string? secret = null)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(5000, ct);
                return pipe;
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        using var req = new HttpRequestMessage(new HttpMethod(method), $"http://localhost{path}");
        if (!string.IsNullOrWhiteSpace(secret))
        {
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret}");
        }
        if (jsonBody != null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var resp = await client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        return ((int)resp.StatusCode, body);
    }

    /// <summary>
    /// 读取 Mihomo 当前配置（若启用了 secret 鉴权失败，自动回退无鉴权重试一次）
    /// </summary>
    private static async Task<(bool Ok, JsonDocument? Doc, string SecretUsed)> GetMihomoConfigsAsync(string pipeName)
    {
        var secret = ReadClashSecret();
        try
        {
            var (code, body) = await RequestMihomoAsync(pipeName, "GET", "/configs", null, secret);
            if (code == 401 && !string.IsNullOrEmpty(secret))
            {
                secret = string.Empty;
                (code, body) = await RequestMihomoAsync(pipeName, "GET", "/configs", null, string.Empty);
            }
            if (code == 200 && !string.IsNullOrWhiteSpace(body))
            {
                return (true, JsonDocument.Parse(body), secret);
            }
        }
        catch
        {
            // 管道尚未完全就绪时忽略异常
        }
        return (false, null, secret);
    }

    /// <summary>
    /// 读取或修改 Windows 当前用户系统代理开关
    /// </summary>
    public static (bool Enabled, string Server) GetSystemProxyState()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, writable: false);
        if (key == null) return (false, string.Empty);
        var enabled = Convert.ToInt32(key.GetValue("ProxyEnable", 0)) == 1;
        var server = Convert.ToString(key.GetValue("ProxyServer", string.Empty)) ?? string.Empty;
        return (enabled, server);
    }

    public static void SetSystemProxy(bool enable, int proxyPort = DefaultProxyPort)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, writable: true);
        if (key == null) return;
        key.SetValue("ProxyEnable", enable ? 1 : 0, RegistryValueKind.DWord);
        if (enable)
        {
            key.SetValue("ProxyServer", $"127.0.0.1:{proxyPort}", RegistryValueKind.String);
        }
    }

    /// <summary>
    /// 检查指定进程名是否运行中
    /// </summary>
    public static bool IsProcessRunning(string processName)
    {
        return Process.GetProcessesByName(processName).Length > 0;
    }

    /// <summary>
    /// 获取当前工作台状态快照（供左键点击托盘图标时展示）
    /// </summary>
    public static async Task<WorkbenchStatus> GetStatusAsync()
    {
        var clashRunning = IsProcessRunning("clash-verge");
        var mode = "未运行";
        var tun = false;
        var port = DefaultProxyPort;

        var pipe = FindMihomoPipeName();
        if (pipe != null)
        {
            var (ok, doc, _) = await GetMihomoConfigsAsync(pipe);
            if (ok && doc != null)
            {
                using (doc)
                {
                    if (doc.RootElement.TryGetProperty("mode", out var m)) mode = m.GetString() ?? "unknown";
                    if (doc.RootElement.TryGetProperty("mixed-port", out var p) && p.TryGetInt32(out var pv)) port = pv;
                    if (doc.RootElement.TryGetProperty("tun", out var t) && t.TryGetProperty("enable", out var te)) tun = te.GetBoolean();
                }
            }
        }

        var (sysProxy, _) = GetSystemProxyState();
        return new WorkbenchStatus(
            ClashRunning: clashRunning,
            ClashMode: mode,
            TunEnabled: tun,
            SystemProxyEnabled: sysProxy,
            MixedPort: port,
            AntigravityRunning: IsProcessRunning("Antigravity"),
            CodexRunning: IsProcessRunning("codex")
        );
    }

    /// <summary>
    /// 步骤 1：启动 Clash Verge Rev 并确保处于「规则模式 + 系统代理 + TUN 模式」
    /// </summary>
    public static async Task<int> EnsureClashRuleSysProxyTunAsync()
    {
        if (!IsProcessRunning("clash-verge"))
        {
            if (!File.Exists(ClashExe))
            {
                throw new FileNotFoundException($"未找到 Clash Verge 程序：{ClashExe}");
            }
            Process.Start(new ProcessStartInfo(ClashExe) { UseShellExecute = true });
        }

        // 等待 Mihomo 控制管道就绪（最多 20 秒）
        string? pipe = null;
        for (var i = 0; i < 20; i++)
        {
            pipe = FindMihomoPipeName();
            if (pipe != null) break;
            await Task.Delay(1000);
        }
        if (pipe == null)
        {
            throw new TimeoutException("等待 Clash Verge 内核就绪超时（未检测到 Mihomo 管道）。");
        }

        var (ok, doc, secret) = await GetMihomoConfigsAsync(pipe);
        if (!ok || doc == null)
        {
            throw new InvalidOperationException("无法读取 Clash Verge 内核配置。");
        }

        int port = DefaultProxyPort;
        string mode = string.Empty;
        bool tun = false;
        using (doc)
        {
            if (doc.RootElement.TryGetProperty("mixed-port", out var p) && p.TryGetInt32(out var pv)) port = pv;
            if (doc.RootElement.TryGetProperty("mode", out var m)) mode = (m.GetString() ?? "").ToLowerInvariant();
            if (doc.RootElement.TryGetProperty("tun", out var t) && t.TryGetProperty("enable", out var te)) tun = te.GetBoolean();
        }

        // 若不是 rule 模式或未开启 TUN，则自动补齐
        if (mode != "rule" || !tun)
        {
            var (patchCode, patchBody) = await RequestMihomoAsync(
                pipe, "PATCH", "/configs", "{\"mode\":\"rule\",\"tun\":{\"enable\":true}}", secret);
            if (patchCode >= 400)
            {
                throw new InvalidOperationException($"切换规则/TUN 失败（HTTP {patchCode}）：{patchBody}");
            }
            await Task.Delay(1000);
        }

        // 确保系统代理已开启并指向本地混合端口
        var (sysEnabled, sysServer) = GetSystemProxyState();
        if (!sysEnabled || !sysServer.Contains($"127.0.0.1:{port}"))
        {
            SetSystemProxy(true, port);
        }

        // 等待混合代理端口 TCP 可达
        var tcpReady = false;
        for (var i = 0; i < 8; i++)
        {
            if (await CheckTcpPortAsync("127.0.0.1", port))
            {
                tcpReady = true;
                break;
            }
            await Task.Delay(500);
        }
        if (!tcpReady)
        {
            throw new InvalidOperationException($"本地代理端口 127.0.0.1:{port} 未监听。");
        }

        return port;
    }

    private static async Task<bool> CheckTcpPortAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(1500);
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 探测单个 HTTPS 端点连通性（支持代理与直连）
    /// </summary>
    private static async Task<ProbeResult> ProbeEndpointAsync(string name, string url, string? proxyUrl, int timeoutSec = 8)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = !string.IsNullOrEmpty(proxyUrl),
                Proxy = !string.IsNullOrEmpty(proxyUrl) ? new WebProxy(proxyUrl) : null,
                AllowAutoRedirect = false,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSec) };
            using var resp = await client.GetAsync(url);
            sw.Stop();
            var code = (int)resp.StatusCode;
            // 2xx/3xx/401/403 均表明已成功穿透代理并完成远端 HTTPS 握手
            var ok = code >= 200 && code < 500;
            return new ProbeResult(name, ok, code, sw.ElapsedMilliseconds, $"HTTP {code} ({sw.ElapsedMilliseconds}ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = ex.InnerException?.Message ?? ex.Message;
            return new ProbeResult(name, false, 0, sw.ElapsedMilliseconds, msg);
        }
    }

    /// <summary>
    /// 步骤 2：实测三路连通性（Google/Gemini、OpenAI/Codex 与智谱直连，自动重试最多 maxAttempts 次）
    /// </summary>
    public static async Task<(bool AllCoreOk, List<ProbeResult> Results)> TestConnectivityAsync(int proxyPort, int maxAttempts = 3)
    {
        var proxyUrl = $"http://127.0.0.1:{proxyPort}";
        List<ProbeResult> latest = new();

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var tasks = new[]
            {
                ProbeEndpointAsync("Google / Gemini", "https://www.google.com/generate_204", proxyUrl, 8),
                ProbeEndpointAsync("OpenAI / Codex", "https://api.openai.com/v1/models", proxyUrl, 8),
                ProbeEndpointAsync("智谱 / ZCode", "https://open.bigmodel.cn", null, 6),
            };
            latest = (await Task.WhenAll(tasks)).ToList();

            // 核心判据：Google 与 OpenAI 代理通道均正常
            if (latest[0].Ok && latest[1].Ok)
            {
                return (true, latest);
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(2500);
            }
        }

        return (false, latest);
    }

    /// <summary>
    /// 步骤 3：启动目标 AI 应用
    /// </summary>
    public static void LaunchApps(bool launchAntigravity, bool launchCodex)
    {
        if (launchAntigravity)
        {
            if (!File.Exists(AntigravityExe))
            {
                throw new FileNotFoundException($"未找到 Antigravity 程序：{AntigravityExe}");
            }
            Process.Start(new ProcessStartInfo(AntigravityExe) { UseShellExecute = true });
        }

        if (launchCodex)
        {
            Process.Start(new ProcessStartInfo("cmd.exe", "/c start \"Codex CLI\" codex")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
    }

    /// <summary>
    /// 优雅关闭指定进程（先发 CloseMainWindow 等 3 秒保存状态，再强杀残留进程树）
    /// </summary>
    private static async Task CloseProcessesGracefullyAsync(string[] processNames, int waitMs = 3000)
    {
        var targets = processNames
            .SelectMany(name => Process.GetProcessesByName(name))
            .ToList();

        if (targets.Count == 0) return;

        // 1. 先温和通知有窗口的进程关闭
        foreach (var p in targets)
        {
            try
            {
                if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                {
                    p.CloseMainWindow();
                }
            }
            catch { /* 忽略无权限或已退出进程 */ }
        }

        // 2. 等待最多 waitMs 毫秒，让应用自行保存状态退出
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            var anyAlive = processNames.Any(IsProcessRunning);
            if (!anyAlive) return;
            await Task.Delay(250);
        }

        // 3. 强杀尚未退出的残留进程
        foreach (var name in processNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (!p.HasExited) p.Kill(entireProcessTree: true);
                }
                catch { /* 忽略已退出进程 */ }
            }
        }
    }

    /// <summary>
    /// 关闭 Clash 的 TUN 模式（通过 Mihomo Named Pipe API）
    /// </summary>
    public static async Task<bool> DisableTunAsync()
    {
        var pipe = FindMihomoPipeName();
        if (pipe == null) return false;
        var (ok, _, secret) = await GetMihomoConfigsAsync(pipe);
        if (!ok) return false;
        var (code, _) = await RequestMihomoAsync(pipe, "PATCH", "/configs", "{\"tun\":{\"enable\":false}}", secret);
        return code < 400;
    }

    /// <summary>
    /// 收工方案 A：先关闭 Antigravity 和 Codex，然后关闭 Clash 的 TUN 模式（保留 Clash 与系统代理）
    /// </summary>
    public static async Task ShutdownAiAndDisableTunAsync()
    {
        await CloseProcessesGracefullyAsync(new[] { "Antigravity", "codex" }, waitMs: 3000);
        await DisableTunAsync();
    }

    /// <summary>
    /// 收工方案 B：先关闭 Antigravity 和 Codex，再关闭 Clash Verge（先关 TUN 并温和退出，兜底清理系统代理防断网）
    /// </summary>
    public static async Task ShutdownAllIncludingClashAsync()
    {
        await CloseProcessesGracefullyAsync(new[] { "Antigravity", "codex" }, waitMs: 3000);

        // 先通过内核 API 关闭 TUN，再温和关闭 Clash Verge（模拟右键退出），超时则强杀
        await DisableTunAsync();
        await CloseProcessesGracefullyAsync(new[] { "clash-verge", "verge-mihomo" }, waitMs: 3000);

        // 幂等兜底：若 Clash 被强杀导致系统代理残留，自动关闭系统代理防止断网
        var (sysEnabled, _) = GetSystemProxyState();
        if (sysEnabled)
        {
            SetSystemProxy(false);
        }
    }
}
