---
name: clash-claude-network
description: Configure/restore a Windows Clash Verge Rev/Mihomo network with one exact overseas node, Claude-priority routing, TUN, DNS Type 64/65 filtering, IPv6 off, strict firewall, reversible WebRTC policies for standard browsers, and a local GUI with rule updates. Does not install Clash or Claude or guarantee account eligibility. Fingerprint browsers are managed externally.
---

# Windows Claude network environment

Windows 11 only. Read [README.md](README.md), [INSTALL.md](INSTALL.md), and [references/windows.md](references/windows.md) before changing a machine.

禁止连接 Claude 进行测试：开发、回归和验收只允许对 Claude/Anthropic 使用离线样例和 mock，不访问真实 HTTP/API/WebSocket，不查询相关域名 DNS，不打开 Claude 网页、桌面程序或登录页，也不为测试启动浏览器。真实 Claude 路由、应用和账号行为一律标为未验证。

- The human supplies an **exact existing node name**. Never invent, replace or guess nodes. Default exit country is SG.
- The root `一键网络.cmd` opens the GUI; `--menu` is the console fallback.
- Python 3.13, PyYAML and Node.js live in project `.runtime`; never install them system-wide or modify PATH. Run `scripts/bootstrap.ps1` if `.runtime` is missing.
- Missing runtimes resolve latest compatible official releases (Python 3.13 Windows embedded, Node LTS x64, requirements-constrained PyYAML). Verify archive SHA256 against official release metadata; fetch current get-pip over official HTTPS when pip is missing. Reuse working runtimes. Actual source/digest records belong in `.local/runtime-downloads.json`; `assets/runtime-provenance.json` is historical reference only.
- Do not configure or launch a browsing profile, change browser language, or register a default browser. The GUI uses `.local/gui/browser-profile` only for the loopback management window. Preserve legacy browser data and policy backups for recovery.
- The GUI is loopback-only and non-admin; admin actions are delegated to `scripts/run.ps1` with UAC. Keep it bound to `127.0.0.1`.

Workflow:

1. `python scripts/client.py discover` shows subscriptions/node names without credentials.
3. Windows Settings → Time & language → Language & region → Regional format follows the selected region's culture (SG → zh-SG, US → en-US). Keep Locale and LocaleName consistent, verify in a fresh process, and restore the pinned original culture. First apply creates the original snapshot automatically. Later applies reuse the pinned first recovery point; manual snapshots are additive. Never overwrite the baseline with the current state.
4. Apply: `scripts/run.ps1 -Action apply -Node "<exact>" -Acknowledged` (or the GUI). Use `-Subscription` for duplicate names and `-Region` when the hint is wrong.
   Chain mode uses the same apply/system/guard/restore path, with a `.local/`-only `-ChainSpecPath` containing two exact existing remote nodes and the user-chosen new name. Clone nodes into an independent registered local source; never edit either original subscription. Preserve entry-node encrypted DNS only for that node's server domain. Confirm the loaded exit's `dialer-proxy` and the single pinned group locally. Both hops must fail closed; the audit exercises each hop. The final hop determines region.
   Secret Gist import mode (`gist_import.py`) downloads `android-clash-meta.yaml` over HTTPS (direct or unauthenticated loopback Clash proxy, restricted to `gist.github.com` / `gist.githubusercontent.com`), validates and extracts only the node/chain topology and node DNS (never copying remote rules directly), and rebuilds full Windows rules/TUN/sniffer/firewall/baseline locally via `managed_chain` and `-ChainSpecPath`. Saved source URLs for one-click re-fetch stay under `.local/gist-import-sources.json`; scheduled rule updates only refresh rule lists and never auto-pull remote Gists. Android exports carry a `# ccn-region: XX` header comment when available (older Gists fall back to node-name inference).
5. Apply/supplement block all non-project outbound allows, close IPv6 bindings, set strict firewall and system region/language. Node failure keeps domestic direct; core failure blocks all public traffic. Explain this before acting.
6. Rule updates: manual, or scheduled every 1–365 days at HH:MM (current user task). Read `.local/ui-settings.json`; do not replace a manual choice with a scheduled task.
7. After a successful one-click apply, run the complete audit with `scripts/safety_audit.py`. The same audit can be rerun from the network page. Its connectivity checks cover domestic HTTP, foreign exit region, DNS 1/64/65, fake-IP, IPv6 block, UDP STUN/route, and Git/npm. Record the configuration and audit results separately.
9. Restore: use the GUI snapshot page or `-Action restore`. Restore keeps current subscriptions/node updates and removes the project update task; it restores the managed WebRTC policies without editing browser profiles.
10. Report what changed, evidence, and untested items. Never commit `.local`, `.runtime`, credentials, real profiles or IP logs.

Never install or log in to Claude. HTTP 403 means transport responded, not that Claude is usable. Never claim zero leakage, no bans or universal coverage.

配置及补充配置会关闭自动定位、自动时区和 Windows 自动校时，按所选地区设置国家/地区、区域格式及预设时区。新增状态在改动前保存为恢复点内的 region-time.json；首次基线不覆盖。恢复还原服务启动/运行/延迟启动状态、校时模式和原地区设置，不回拨备份日期。关闭校时后可能产生误差；实际 Windows 行为及联网校时需实测。


配置一致性检查：海外 geolocation-!cn 规则及对应 DNS 策略先于国内白名单；配置前要求 Clash 数据目录已有 geosite.dat 和 geoip.dat，规则库缺失或内核校验失败则停止。

网络环境页依次显示上次网络验收、检查与故障演练、维护与恢复，操作说明通过圆形问号悬停或键盘聚焦查看。当前固定配置、分流顺序、配置一致性和浏览器 WebRTC 详细状态移至「使用说明」；其中显示配置生成版本、进程匹配、IPv6 绑定、国家/区域格式/时区的当前值与目标值。不一致时分别使用重新配置或补充配置。完整配置在内核重启后再次关闭并核对 IPv6 绑定；恢复记录累积在原恢复点内，不替换首次基线。验收记录标为历史结果并显示时间，本地配置一致不等于实际网络通过。

配置/补充管理标准 Chrome、Edge、Firefox 的受管 WebRTC 策略：Firefox 锁定 media.peerconnection.enabled=false；Chrome/Edge 限制非代理 UDP 并自动设置各自官方商店的 WebRTC Control 安装策略（已有扩展复用；项目离线包保留备用；离线版恢复点新增独立自动安装恢复记录，不覆盖原记录）。改动前将策略及扩展条目分别存入 webrtc-policies.json、webrtc-extensions.json 并封存；旧基线只补存新增记录。使用空闲编号，保留其他扩展及后续变化，冲突停止。恢复撤销本项目新增条目，可能触发扩展卸载。不得把策略写入当作 Chrome/Edge 内核完全关闭或扩展已安装/已启用；隐私窗口不自动覆盖。外部指纹浏览器不管理，浏览器实际行为、虚拟网络、Claude 服务和账号未验证。保留旧版 .local/browser 资料。

国内域名统一使用 Loyalsoldier/clash-rules 的 direct.txt，国内 IP、私有域名、局域网地址分别使用 cncidr.txt、private.txt、lancidr.txt；不融合其他直连名单。保留精确域名与 +. 后缀的原始语义。首次切换来源请在规则更新页点击「立即更新」，定时任务会提示等待手动迁移。

更新先下载并严格校验四份来源，保存候选摘要；发布成功后才更新已应用来源记录。国内域名/IP 的增删总量超过 max(100, 原数量的 10%) 时，定时更新停止，手动审核仅对当前候选及参与配置的输入生效。过宽网段按真正新增的地址覆盖检查；私有/LAN 变化、新增过宽覆盖或未经审核的顶级域仍会阻止发布。首次手动切换来源时，国内域名数量差异沿用迁移规则。内容和生成版本均未变化时无需重载。

已核实的 Loyalsoldier 正式发布 `202612032237` BGP 名单切换可自动通过 IP 数量审核。仅在来源及候选 SHA-256 匹配、IPv4 覆盖净缩小、新增 IPv4 不超过 2,816 个且无新增 IPv6 覆盖时生效，继续执行其他校验和发布回滚。

规则变化审核逐份覆盖主配置及同步的其他配置；新增过宽网段不得因主配置已有而绕过其他配置的审核。更新下载前记录参与配置的订阅、脚本、链式两跳和 LAN 缓存摘要，发布前统一复核；无变化路径也必须复核输入。存在 rule-update-pending.json 时暂停其他项目写操作，在规则更新页使用「恢复上次更新」只恢复本机事务，不下载新规则、不恢复系统快照；不得删除记录以绕过保护。恢复记录不作为本次规则已检查到最新的证据。

每次发布前在 .local/rule-updates/ 保存更新前文件及校验摘要；发布后通过本机控制通道核对海外优先顺序和规则数量，失败尝试恢复。未完成事务在下次更新前先恢复；发现用户后续改动或备份校验失败则停止，不覆盖用户修改。来源记录和配置版本随成功发布一起更新，界面显示规则数量及增减；恢复失败明确标记待处理。规则更新不连接 Claude/Anthropic，不启动浏览器，不更新 geosite.dat/geoip.dat 或内核。

完整复核与故障演练：在「网络环境」点击对应操作，经 Windows 管理员授权后检查完整防火墙，再分别演练节点故障、关闭 TUN 但保持同一内核运行、内核退出，并在恢复后复测及再次复核防火墙。不重新配置规则、节点或系统地区，不启动浏览器，不访问 Claude/Anthropic。公网会短暂中断。

TUN 演练先确认正常状态可连接通用测试 IP，再启用独立本机恢复看护，只临时切换 TUN 开关；核对关闭状态、网卡状态及同一内核进程，验证新建直连 TCP、UDP/TCP DNS 被阻断，最后恢复 TUN。显式本机代理、浏览器及虚拟网络不在此演练范围内。恢复未完成时阻止后续项目操作并保留 .local/tun-drills/ 记录。

防火墙复核必须验证管理员权限、核心文件可读、实际运行路径、三个有效配置文件、PersistentStore/ActiveStore 中五条项目规则的全部筛选条件，以及其他有效放行规则。权限不足、核心不可读或证据不足不得标记完整复核通过。仅同一操作中包含节点故障、TUN 关闭、停核、恢复后复测、前后两次完整防火墙复核，才显示完整网络验收；旧三阶段报告显示部分阶段。

完整配置的看护准备阶段仍为 180 秒，首次防火墙修改后的写入与本地确认窗口为 360 秒；超时仍请求回滚，不允许无限延期。独立完整复核不修改防火墙规则，TUN 切换另有 60 秒恢复看护。

软件版本由 assets/app-release.json 统一管理。打包严格遵守 assets/package-files.json，不包含 .local、.runtime、节点、密钥、日志或基线；包输出放 .local/packages/。软件更新只检查指定 GitHub Releases 并提示，不自动执行下载文件或覆盖程序；网络失败或私有来源不得显示已是最新。打包授权不等于提交、推送或发布授权。

一键配置确认写入后自动执行完整网络验收。候选内核校验、本机控制通道写入确认、防火墙写入核对、IPv6 绑定核对及超时回滚均先于验收。恢复并重新配置完成后可在「网络环境」点击「完整网络验收」手动执行。历史验收按对应的配置显示。


性能维护：完整配置在关闭 Clash 客户端前下载并校验规则，使用 `.local/rule-preparations/` 内本次操作专属、15 分钟有效的一次性记录；禁止复用过期记录或回退旧规则。关闭后重新选择精确节点，写入前核对准备输入摘要，输入变化停止。YAML 只允许安全 Loader/Dumper；C 实现不可用时使用安全 Python 回退。耗时记录仅放 `.local/performance/`，不得记录参数、结果、节点或错误正文；记录失败不得阻断恢复。按变更范围使用规则更新、补充或完整应用，不基于缓存自动跳过校验。首次基线、系统写入串行、候选内核校验、两阶段看护和本机确认保持不变。

临时直连（`scripts/direct_bypass.py` 与「临时直连」页）：状态仅保存在 `.local/direct-bypass.json`，开启则保持生效、关闭则立即收回，恢复快照时自动停用开关。所有临时直连规则（IPv4/CIDR、域名/后缀、进程名）严格位于公网 IPv6 阻断与全部 Claude 保护规则之后、`GEOSITE,geolocation-!cn` 之前，拒绝 Claude 保护资产、浏览器/系统进程、IPv6 与 `< /16` 过宽网段；域名自动联动 `fake-ip-filter`、保留 Type 64/65 过滤的国内 DoH 与 `sniffer.skip-domain`。经由非管理员热重载事务生效（不改 Windows 防火墙），精准断开受影响旧连接并刷新系统 DNS 缓存；多设备导出与 Secret Gist 自动剥离本机临时直连条目。
