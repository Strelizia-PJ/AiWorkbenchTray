# AiWorkbenchTray

基于 `.NET 6 WinForms` 构建的轻量级 **Windows 右下角系统托盘控制中心**（零黑框、原生 Named Pipe 直连 Clash Verge Rev 内核）。

## 功能一览

- **左键单击托盘图标**：气泡实时展示 Clash 运行/模式、TUN 开关、系统代理以及 Antigravity / Codex 进程状态。
- **右键托盘菜单**：
  - **一键启动 (Antigravity)**：自动拉起 Clash Verge Rev 并确保处于 **规则模式（`rule`）+ 系统代理 + TUN** → 实测 Google / OpenAI / 智谱三路连通（失败自动重试 3 次，仍不通弹窗选「重试 / 忽略强开 / 中止」）→ 打开 Antigravity。
  - **一键启动 (Antigravity + Codex)**：同上流程，同时启动 Antigravity 与 Codex。
  - **一键启动 (仅 Codex)**：同上流程，只启动 Codex。
  - **打开 Clash（TUN） / 打开 Clash（非 TUN）**：启动 Clash Verge Rev 或切换已运行实例，使用规则模式与系统代理，并按菜单选择开启或关闭 TUN。
  - **仅测试代理连通性**：TUN 已开启且托盘空闲时可点击，检测三路网络延迟。
  - **收工：关闭 AI + 关闭 TUN（保留 Clash）**：先优雅关闭 Antigravity 和 Codex（3 秒后清残留），再关闭 TUN 模式，保留 Clash 与系统代理供日常浏览。
  - **全关：关闭 AI + 关闭 Clash**：先优雅关闭 Antigravity 和 Codex，再关闭 TUN 并温和退出 Clash（超时强杀并兜底关闭系统代理防止断网）。
  - **开机自启**：一键切换当前用户注册表自启项。

## 本地配置与构建

1. **可选本机路径配置**：
   如果 Clash Verge 或 Antigravity 未安装在默认目录，复制 `local.config.example.json` 为 `local.config.json`（已被 `.gitignore` 忽略），填入本机 `.exe` 路径；也支持通过环境变量 `CLASH_VERGE_EXE` / `ANTIGRAVITY_EXE` 覆盖。
2. **编译运行**（需安装 `.NET 6 SDK`）：
   ```powershell
   dotnet build -c Release
   ```
   编译产物位于 `bin\Release\net6.0-windows\AiWorkbenchTray.exe`，直接双击运行即可驻留右下角系统托盘。
