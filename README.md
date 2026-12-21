# 网络配置中心 · V2（v3.0.2）

独立的 Windows 11 x64 原生桌面工具（.NET 10 WPF 自包含单文件），配合 **Clash Verge Rev / Mihomo** 管理本机海外固定节点分流、严格防火墙、TUN、DNS 过滤、IPv6 禁用、地区时间策略与可逆的浏览器 WebRTC 策略。

> **V1 代码已完整保留**：历史 Python / PowerShell / 本地网页版代码冻结在 [`v1-legacy`](https://github.com/bohaibo/clash-claude-network/tree/v1-legacy) 分支与 [`v1-final`](https://github.com/bohaibo/clash-claude-network/releases/tag/v1-final) 标签（历史发布见 `v2.13.0`、`v2.12.1`）。本分支（`main`）为 V2 原生桌面版。

> **安全与测试边界**：本项目仅支持 Windows 11 x64，不安装或登录 Claude，不管理账号或浏览器指纹。**禁止连接 Claude/Anthropic 进行测试**；开发、回归与验收均不访问真实 Claude 服务或域名，也不启动浏览器测试。真实 Claude/Anthropic 服务、账号可用性、标准浏览器 WebRTC 运行态及 Docker / WSL 虚拟网络内部出口一律标为未验证。

## 核心功能

- **五种配置方式**：单节点、双节点链式、自动前置组与固定出口、前置节点/自动组与静态 IP 出口、独立静态 IP 出口，以及 **Secret Gist 链接导入**（仅提取节点与拓扑并由本机重新生成完整规则，不信任远端规则）。
- **核心安全不变量**：Claude 保护规则与海外 `geolocation-!cn` 优先于国内白名单；固定 `select` 代理组不含 `DIRECT` 或自动轮换；严格防火墙默认出站阻断（节点故障保留国内直连，内核停止阻断公网）；全路径 DNS Type 64/65 过滤；TUN `strict-route` 与 `find-process-mode: strict`；系统 IPv6 全局禁用与网卡绑定关闭。
- **首次基线与独立看护**：首次配置自动捕获并固定本机原始恢复点（拒绝把已受管状态当作基线）；配置与故障演练由独立提权看护进程监控，超时或异常时按事务边界回滚；支持分步断点恢复，保留用户后续订阅更新。
- **7 阶段完整网络验收**：`firewall-before` → `node-outage`（前置组与出口故障演练 + 连通性）→ `tun-off` → `core-exit` → `ipv6` 复查 → `post-recovery` → `firewall-after`。配置写入结果与网络验收结果分开记录。
- **规则更新与多设备同步**：支持手动或定时刷新 Loyalsoldier 国内/私有规则（含变动审核与事务恢复）；支持 Android Clash Meta / iPhone Shadowrocket 导出与 Secret Gist 同步，以及 Windows 私人临时直连分组的 scrypt + AES-256-GCM 加密同步。
- **标准浏览器受管 WebRTC 策略**：仅管理 Chrome / Edge / Firefox 的受管策略（含离线备用扩展包摘要校验），不修改默认浏览器资料或语言；恢复时按独立记录还原。
- **本地存储与诊断**：支持 `.local/` 存储扫描、性能阶段统计、过期文件预览清理与脱敏诊断包导出；软件更新通过 GitHub Releases 拉取并使用内嵌 P-256 SPKI 公钥校验 `.sig` 签名。

## 安装与从 V1 迁移

### 全新安装

1. 手动安装并启动 **Clash Verge Rev** 及其内核服务（`clash_verge_service`），并确保数据目录已有 `geosite.dat` 与 `geoip.dat`。
2. 从 [GitHub Releases](https://github.com/bohaibo/clash-claude-network/releases/latest) 下载 `NetworkManager-3.0.2-win-x64.zip`、`NetworkManager-3.0.2-win-x64.zip.sha256`（以及用于程序验签的 `.sig`）。
3. 核对压缩包 SHA-256 后，将全部文件解压到一个**普通用户可写的独立目录**（不要覆盖旧版目录）。
4. 以普通用户双击运行 **`NetworkManager.exe`**（控制台备用入口：`NetworkManager.exe --menu`）。程序会拒绝以管理员身份直接打开主界面，仅在执行系统操作时按需申请 Windows UAC。
5. 点击右上角 **「本机操作 → 完整配置」**，选择精确节点与出口地区，核对变更预览后确认应用。写入成功后将自动执行 7 阶段完整网络验收（公网会短暂中断，请先保存工作）。
6. 修改全局 IPv6 禁用（`DisabledComponents=255`）与区域格式后，建议重启 Windows 使设置全系统生效。

> 发行压缩包已使用本机专用更新私钥生成 `.sig` 签名供程序更新验签；`NetworkManager.exe` 未进行 Windows Authenticode 代码签名。

### 从 V1 迁移

1. 保留 V1 原目录及首次原始快照 `.local/snapshots/`，**不要**提前使用 V2 写入本机配置。
2. 在 V1 中执行恢复原始快照并确认成功，随后**重启 Windows**，核对防火墙、IPv6、地区及 Clash 原状态正常。
3. 将 V2 解压到独立目录，**不要复制 V1 的 `.local/`**。两个版本不能同时管理同一台电脑。
4. 打开 V2 重新选择精确节点，由 V2 创建独立首次基线并执行完整配置与验收。

## 常用命令行参数

- `NetworkManager.exe`：打开图形界面（单实例，普通权限）
- `NetworkManager.exe --menu`：控制台交互菜单
- `NetworkManager.exe --self-check`：运行本机自检（不影响系统网络）
- `NetworkManager.exe --installed-health`：核对已安装目录与程序完整性

## 本地开发与离线测试

构建环境需要 Windows 11 x64、PowerShell 7.2+ 与 .NET 10 SDK（本项目不修改系统环境或安装全局运行时依赖）：

```powershell
# 完整构建预览版（不含真实系统操作入口）并运行全部离线检查与打包验证
pwsh -NoProfile -File build.ps1

# 依赖已缓存时跳过 NuGet 还原
pwsh -NoProfile -File build.ps1 -NoRestore

# 正式本机版构建（需提供 P-256 SPKI DER 发行公钥）
pwsh -NoProfile -File build.ps1 -NoRestore -Live -ReleasePublicKey .local/release-identity/release.der
```

主要测试覆盖：`tests/CheckProject.ps1`（发布边界与依赖固定）、`tests/NativeChecks.ps1`（39 项原生 PowerShell 适配断言）、`tests/Checks.csproj`（配置、恢复、集成、维护、验收、探针、临时直连与静态代理全量离线断言）、便携包白名单校验、`--self-check` 与 WPF 离屏窗口检查。

## 仓库与目录结构

- `src/Core/`：配置生成与校验、快照恢复与看护、Windows 集成、规则更新与同步、验收与诊断核心
- `src/Desktop/`：WPF 桌面界面、表单核对、提权进程通信（本地命名管道 + 进程身份校验）
- `tests/`：离线断言套件、原生适配检查、项目发布边界检查与冻结对照脚本
- `build.ps1`：本地构建、离线验证与白名单打包脚本
- `.github/workflows/offline.yml`：Windows runner 离线构建与回归工作流

本机运行数据、快照、订阅、节点、日志、私钥与构建产物全部位于 `.gitignore` 忽略的 `.local/` 中，严禁提交或发布。

## 未验证事项与免责声明

- 本工具不保证 Claude 服务可用性或账号资格，不规避平台风控。
- 真实 Claude/Anthropic HTTP/API/WebSocket/DNS 与桌面/网页客户端行为均未验证。
- 标准浏览器 WebRTC 实际运行效果、隐私窗口覆盖情况及外部指纹浏览器未验证。
- Docker、WSL 与虚拟机内部网络出口须在对应环境内单独验证。
- 任意应用程序自带的加密 DNS 或独立代理隧道不在默认保证范围内。

## 许可证

见 [LICENSE](LICENSE)；第三方依赖许可随发行包 `Runtime/` 目录提供。
