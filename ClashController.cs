using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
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

    // 微软商店版 OpenAI Codex 桌面端默认 AppUserModelID（可通过环境变量或 local.config.json 覆盖）
    public static readonly string CodexAppId = ResolveString(
        envKey: "CODEX_APP_ID",
        configKey: "codexAppId",
        defaultValue: "OpenAI.Codex_2p2nqsd0c76g0!App"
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
    /// 按优先级解析字符串配置：环境变量 > local.config.json > 默认值
    /// </summary>
    private static string ResolveString(string envKey, string configKey, string defaultValue)
    {
        var fromEnv = Environment.GetEnvironmentVariable(envKey);
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;

        if (LocalConfig.TryGetValue(configKey, out var fromCfg) && !string.IsNullOrWhiteSpace(fromCfg))
        {
            return fromCfg;
        }

        return defaultValue;
    }

    /// <summary>
    /// 动态查找当前活动的 Mihomo Named Pipe 名称（兼容 production / sidecar 等不同内核模式）
    /// </summary>
    public static string? FindMihomoPipeName() => FindMihomoPipeName(throwOnError: false);

    private static string? FindMihomoPipeName(bool throwOnError)
    {
        try
        {
            var pipes = Directory.GetFiles(@"\\.\pipe\").Select(Path.GetFileName).Where(n => n != null).Cast<string>().ToList();
            return pipes.FirstOrDefault(n => n.StartsWith("verge-mihomo-production-", StringComparison.OrdinalIgnoreCase))
                ?? pipes.FirstOrDefault(n => n.StartsWith("verge-mihomo-", StringComparison.OrdinalIgnoreCase))
                ?? pipes.FirstOrDefault(n => n.Contains("mihomo", StringComparison.OrdinalIgnoreCase));
        }
        catch when (!throwOnError)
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
    /// 使用原生 NamedPipeClientStream 直发标准 HTTP/1.1 请求与 Mihomo 内核通信（避免 SocketsHttpHandler 兼容问题）
    /// </summary>
    private static async Task<(int StatusCode, string Body)> RequestMihomoAsync(
        string pipeName, string method, string path, string? jsonBody = null, string? secret = null)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await pipe.ConnectAsync(cts.Token);

        var bodyBytes = jsonBody != null ? Encoding.UTF8.GetBytes(jsonBody) : Array.Empty<byte>();
        var sb = new StringBuilder();
        sb.Append($"{method} {path} HTTP/1.1\r\n");
        sb.Append("Host: localhost\r\n");
        sb.Append("Connection: close\r\n");
        if (!string.IsNullOrWhiteSpace(secret))
        {
            sb.Append($"Authorization: Bearer {secret}\r\n");
        }
        if (bodyBytes.Length > 0)
        {
            sb.Append("Content-Type: application/json\r\n");
            sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        }
        sb.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await pipe.WriteAsync(headerBytes, cts.Token);
        if (bodyBytes.Length > 0)
        {
            await pipe.WriteAsync(bodyBytes, cts.Token);
        }
        await pipe.FlushAsync(cts.Token);

        // 读取完整响应直到服务端按 Connection: close 关闭管道
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await pipe.ReadAsync(buffer, cts.Token)) > 0)
        {
            ms.Write(buffer, 0, read);
        }

        var raw = Encoding.UTF8.GetString(ms.ToArray());
        var sepIdx = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headerPart = sepIdx >= 0 ? raw[..sepIdx] : raw;
        var bodyPart = sepIdx >= 0 ? raw[(sepIdx + 4)..] : string.Empty;

        // 解析状态码（如 HTTP/1.1 204 No Content）
        var firstLine = headerPart.Split("\r\n", StringSplitOptions.None).FirstOrDefault() ?? string.Empty;
        var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var statusCode = parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : 0;

        // 若服务端使用 Transfer-Encoding: chunked，还原分块正文
        if (headerPart.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
        {
            bodyPart = DecodeChunkedBody(bodyPart);
        }

        return (statusCode, bodyPart);
    }

    /// <summary>
    /// 解码 HTTP/1.1 chunked 响应体
    /// </summary>
    private static string DecodeChunkedBody(string chunked)
    {
        var result = new StringBuilder();
        var pos = 0;
        while (pos < chunked.Length)
        {
            var lineEnd = chunked.IndexOf("\r\n", pos, StringComparison.Ordinal);
            if (lineEnd < 0) break;
            var sizeHex = chunked[pos..lineEnd].Split(';')[0].Trim();
            if (!int.TryParse(sizeHex, System.Globalization.NumberStyles.HexNumber, null, out var size) || size == 0)
            {
                break;
            }
            pos = lineEnd + 2;
            if (pos + size > chunked.Length) break;
            result.Append(chunked.AsSpan(pos, size));
            pos += size + 2;
        }
        return result.ToString();
    }

    /// <summary>
    /// 读取 Mihomo 当前配置（若启用了 secret 鉴权失败，自动回退无鉴权重试一次）
    /// </summary>
    private static async Task<(JsonDocument Doc, string SecretUsed)> ReadMihomoConfigsAsync(string pipeName)
    {
        var secret = ReadClashSecret();
        var (code, body) = await RequestMihomoAsync(pipeName, "GET", "/configs", null, secret);
        if (code == 401 && !string.IsNullOrEmpty(secret))
        {
            secret = string.Empty;
            (code, body) = await RequestMihomoAsync(pipeName, "GET", "/configs", null, secret);
        }
        if (code != 200 || string.IsNullOrWhiteSpace(body))
        {
            throw new InvalidOperationException($"无法读取 Clash 内核配置（HTTP {code}）。");
        }
        return (JsonDocument.Parse(body), secret);
    }

    private static async Task<(bool Ok, JsonDocument? Doc, string SecretUsed)> GetMihomoConfigsAsync(string pipeName)
    {
        try
        {
            var (doc, secret) = await ReadMihomoConfigsAsync(pipeName);
            return (true, doc, secret);
        }
        catch
        {
            // 状态查询与收工流程沿用失败时的状态提示
            return (false, null, string.Empty);
        }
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
    /// 检查 Windows 系统中 Mihomo TUN 虚拟网卡当前是否处于活跃（Up）状态
    /// </summary>
    public static bool IsMihomoTunAdapterUp() => IsMihomoTunAdapterUp(throwOnError: false);

    private static bool IsMihomoTunAdapterUp(bool throwOnError)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
                nic.OperationalStatus == OperationalStatus.Up &&
                (nic.Name.Contains("Mihomo", StringComparison.OrdinalIgnoreCase) ||
                 nic.Description.Contains("Meta Tunnel", StringComparison.OrdinalIgnoreCase)));
        }
        catch when (!throwOnError)
        {
            return false;
        }
    }

    /// <summary>
    /// 同步更新 Clash Verge Rev 的 verge.yaml 中 enable_tun_mode，避免配置重载时把 TUN 拉回旧状态
    /// </summary>
    private static void SyncVergeYamlTunFlag(bool enable, bool allowMissing = false)
    {
        var vergeYaml = Path.Combine(ClashConfigDir, "verge.yaml");
        string content;
        try
        {
            content = File.ReadAllText(vergeYaml, Encoding.UTF8);
        }
        catch (IOException ex) when (allowMissing && (ex is FileNotFoundException or DirectoryNotFoundException))
        {
            // 首次启动前可能还没有配置文件，启动后再同步
            return;
        }

        var targetLine = $"enable_tun_mode: {(enable ? "true" : "false")}";
        const string pattern = @"^enable_tun_mode:(?:[ \t]*[^#\r\n \t]+)?";
        var updated = Regex.IsMatch(content, pattern, RegexOptions.Multiline)
            ? Regex.Replace(content, pattern, targetLine, RegexOptions.Multiline)
            : content.TrimEnd() + Environment.NewLine + targetLine + Environment.NewLine;
        if (!string.Equals(content, updated, StringComparison.Ordinal))
        {
            File.WriteAllText(vergeYaml, updated, new UTF8Encoding(false));
        }
    }

    /// <summary>
    /// 精准判断 Codex 桌面客户端是否运行中（排除系统后台常驻的 app-server-daemon 误报）
    /// </summary>
    public static bool IsCodexDesktopRunning()
    {
        foreach (var p in Process.GetProcessesByName("ChatGPT"))
        {
            try
            {
                var path = p.MainModule?.FileName ?? string.Empty;
                if (path.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // 若遇到权限受限的同名商店进程，按带主窗口兜底判断
                if (p.MainWindowHandle != IntPtr.Zero) return true;
            }
        }
        return false;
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
            TunEnabled: tun || IsMihomoTunAdapterUp(),
            SystemProxyEnabled: sysProxy,
            MixedPort: port,
            AntigravityRunning: IsProcessRunning("Antigravity"),
            CodexRunning: IsCodexDesktopRunning()
        );
    }

    /// <summary>
    /// 一键启动的第一步：确保 Clash 处于规则模式并启用系统代理与 TUN
    /// </summary>
    public static Task<int> EnsureClashRuleSysProxyTunAsync() => EnsureClashRuleSysProxyAsync(enableTun: true);

    /// <summary>
    /// 启动 Clash 或切换已运行实例，确保规则模式、目标 TUN 状态和系统代理就绪
    /// </summary>
    public static async Task<int> EnsureClashRuleSysProxyAsync(bool enableTun)
    {
        if (!IsProcessRunning("clash-verge"))
        {
            if (!File.Exists(ClashExe))
            {
                throw new FileNotFoundException($"未找到 Clash Verge 程序：{ClashExe}");
            }
            // 冷启动前先同步目标 TUN 状态，避免 Clash 读到上次的开关值
            SyncVergeYamlTunFlag(enableTun, allowMissing: true);
            Process.Start(new ProcessStartInfo(ClashExe) { UseShellExecute = true });
        }

        var (pipe, doc, secret) = await WaitForMihomoConfigsAsync();
        using (doc)
        {
            if (!IsClashModeReady(doc.RootElement, enableTun))
            {
                var payload = JsonSerializer.Serialize(new { mode = "rule", tun = new { enable = enableTun } });
                var (code, body) = await RequestMihomoAsync(pipe, "PATCH", "/configs", payload, secret);
                if (code < 200 || code >= 300)
                {
                    throw new InvalidOperationException($"切换 Clash 规则/TUN 模式失败（HTTP {code}）：{body}");
                }
            }
        }

        // 即使内核已经处于目标模式，也要同步 Verge 配置，避免重载时恢复旧值
        SyncVergeYamlTunFlag(enableTun);
        var port = await WaitForClashModeAsync(pipe, enableTun);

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

        // 混合端口就绪后再启用系统代理，避免指向未监听的端口
        var proxyServer = $"127.0.0.1:{port}";
        var (sysEnabled, sysServer) = GetSystemProxyState();
        if (!sysEnabled || sysServer != proxyServer)
        {
            SetSystemProxy(true, port);
            (sysEnabled, sysServer) = GetSystemProxyState();
            if (!sysEnabled || sysServer != proxyServer)
            {
                throw new InvalidOperationException($"无法将系统代理设置为 {proxyServer}。");
            }
        }

        return port;
    }

    private static async Task<(string Pipe, JsonDocument Doc, string Secret)> WaitForMihomoConfigsAsync()
    {
        // 管道可能先出现，等待内核实际可读取配置后再切换模式
        var timer = Stopwatch.StartNew();
        Exception? lastError = null;
        while (timer.Elapsed < TimeSpan.FromSeconds(20))
        {
            try
            {
                var pipe = FindMihomoPipeName(throwOnError: true);
                if (pipe != null)
                {
                    var (doc, secret) = await ReadMihomoConfigsAsync(pipe);
                    return (pipe, doc, secret);
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
            await Task.Delay(1000);
        }

        throw new TimeoutException($"等待 Clash Verge 内核就绪超时：{lastError?.Message ?? "未检测到 Mihomo 管道。"}", lastError);
    }

    private static bool IsClashModeReady(JsonElement config, bool enableTun)
    {
        return config.TryGetProperty("mode", out var mode)
            && string.Equals(mode.GetString(), "rule", StringComparison.OrdinalIgnoreCase)
            && config.TryGetProperty("tun", out var tun) && tun.ValueKind == JsonValueKind.Object
            && tun.TryGetProperty("enable", out var enabled)
            && enabled.ValueKind == (enableTun ? JsonValueKind.True : JsonValueKind.False)
            && IsMihomoTunAdapterUp(throwOnError: true) == enableTun;
    }

    private static async Task<int> WaitForClashModeAsync(string pipe, bool enableTun)
    {
        var timer = Stopwatch.StartNew();
        const string modeNotReady = "内核模式、TUN 开关或 Mihomo 虚拟网卡未达到目标状态。";
        var detail = modeNotReady;
        while (timer.Elapsed < TimeSpan.FromSeconds(8))
        {
            try
            {
                var (doc, _) = await ReadMihomoConfigsAsync(pipe);
                using (doc)
                {
                    if (!IsClashModeReady(doc.RootElement, enableTun))
                    {
                        detail = modeNotReady;
                    }
                    else if (doc.RootElement.TryGetProperty("mixed-port", out var mixedPort)
                        && mixedPort.ValueKind == JsonValueKind.Number
                        && mixedPort.TryGetInt32(out var port) && port is > 0 and <= IPEndPoint.MaxPort)
                    {
                        return port;
                    }
                    else
                    {
                        detail = "Mihomo 未提供有效的混合代理端口。";
                    }
                }
            }
            catch (Exception ex)
            {
                detail = ex.Message;
            }
            await Task.Delay(500);
        }

        throw new TimeoutException($"等待 Clash 进入规则模式（TUN {(enableTun ? "开" : "关")}）超时：{detail}");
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
                ProbeEndpointAsync("Google", "https://www.google.com/generate_204", proxyUrl, 8),
                ProbeEndpointAsync("OpenAI", "https://api.openai.com/v1/models", proxyUrl, 8),
                ProbeEndpointAsync("智谱", "https://open.bigmodel.cn", null, 6),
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
            // 通过 Windows AppsFolder 拉起真正的 Codex 桌面端 GUI，避免弹出命令行黑框
            Process.Start(new ProcessStartInfo("explorer.exe", $@"shell:AppsFolder\{CodexAppId}")
            {
                UseShellExecute = true,
            });
        }
    }

    /// <summary>
    /// 优雅关闭所有 AI 工作台进程（Antigravity + Codex 桌面端 ChatGPT.exe + 关联 codex 进程）
    /// </summary>
    private static async Task CloseAiProcessesAsync(int waitMs = 3000)
    {
        // 先收集属于 OpenAI.Codex 的桌面端进程，避免误杀其他无关应用
        var codexDesktopProcs = new List<Process>();
        foreach (var p in Process.GetProcessesByName("ChatGPT"))
        {
            try
            {
                var path = p.MainModule?.FileName ?? string.Empty;
                if (path.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase))
                {
                    codexDesktopProcs.Add(p);
                }
            }
            catch
            {
                codexDesktopProcs.Add(p);
            }
        }

        foreach (var p in codexDesktopProcs)
        {
            try
            {
                if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow();
            }
            catch { /* 忽略已退出进程 */ }
        }

        await CloseProcessesGracefullyAsync(new[] { "Antigravity", "codex", "codex-code-mode-host" }, waitMs);

        // 兜底清理尚未退出的 Codex 桌面端残留进程
        foreach (var p in codexDesktopProcs)
        {
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch { /* 忽略已退出进程 */ }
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
    /// 关闭 Clash 的 TUN 模式，同步更新 verge.yaml，并双重校验内核配置与 Mihomo 虚拟网卡均已关闭
    /// </summary>
    public static async Task<(bool Ok, string Message)> DisableTunAsync()
    {
        var pipe = FindMihomoPipeName();
        if (pipe == null) return (false, "未找到 Clash 内核管道");

        var (ok, doc, secret) = await GetMihomoConfigsAsync(pipe);
        doc?.Dispose();
        if (!ok) return (false, "读取 Clash 内核配置失败");

        var (code, body) = await RequestMihomoAsync(pipe, "PATCH", "/configs", "{\"tun\":{\"enable\":false}}", secret);
        if (code < 200 || code >= 300)
        {
            return (false, $"内核拒绝关闭 TUN (HTTP {code}): {body}");
        }

        // 同步更新 Clash Verge 配置文件，防止后续配置重载把 TUN 拉回开启状态
        try
        {
            SyncVergeYamlTunFlag(false, allowMissing: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"同步 Clash Verge 的 TUN 配置失败：{ex.Message}");
        }

        // 等待 800ms 后严格双重校验：回读内核必须成功且 tun.enable==false，同时 Mihomo 虚拟网卡必须已下线
        await Task.Delay(800);
        var (vOk, vDoc, _) = await GetMihomoConfigsAsync(pipe);
        if (!vOk || vDoc == null)
        {
            return (false, "关闭后回读内核配置失败，无法确认 TUN 已关闭");
        }

        bool kernelTunOn;
        using (vDoc)
        {
            kernelTunOn = vDoc.RootElement.TryGetProperty("tun", out var t)
                && t.TryGetProperty("enable", out var te)
                && te.GetBoolean();
        }

        var adapterUp = IsMihomoTunAdapterUp();
        if (kernelTunOn || adapterUp)
        {
            return (false, $"TUN 仍未关闭（内核:{(kernelTunOn ? "开" : "关")} / 网卡:{(adapterUp ? "在线" : "已关")}）");
        }

        return (true, "TUN 已关闭");
    }

    /// <summary>
    /// 收工方案 A：先关闭 Antigravity 和 Codex，然后关闭 Clash 的 TUN 模式（保留 Clash 与系统代理）
    /// </summary>
    public static async Task<(bool TunClosed, string Detail)> ShutdownAiAndDisableTunAsync()
    {
        await CloseAiProcessesAsync(waitMs: 3000);
        return await DisableTunAsync();
    }

    /// <summary>
    /// 收工方案 B：先关闭 Antigravity 和 Codex，再关闭 Clash Verge（先关 TUN 并温和退出，兜底清理系统代理防断网）
    /// </summary>
    public static async Task ShutdownAllIncludingClashAsync()
    {
        await CloseAiProcessesAsync(waitMs: 3000);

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
