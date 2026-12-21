"""Verify actual run evidence, keeping frozen assertions and platform differences separate."""
import csv
import json
import re
import sys
from pathlib import Path
from collections import Counter

sys.path.insert(0, str(Path(__file__).resolve().parent))
import review_phase7

root = Path(__file__).resolve().parents[1]
spans = review_phase7.review(root)
local = root / '.local'
work = Path(sys.argv[1]).resolve()
assert work.parent == (local / 'builds').resolve()
report = json.loads((work / 'report.json').read_text(encoding='utf-8-sig'))
assert report['WindowCheck'] and Path(report['Build']).resolve() == work and report['PackageFiles'] == 10
def read(path):
    with path.open(encoding='utf-8-sig', newline='') as f:
        return list(csv.DictReader(f))
def save(path, rows):
    with path.open('w', encoding='utf-8-sig', newline='') as f:
        writer = csv.DictWriter(f, fieldnames=rows[0])
        writer.writeheader()
        writer.writerows(rows)

old = read(local / '阶段7复测索引-alpha11.csv')
fresh = read(work / '测试索引.csv')
assert len(old) == len(fresh) == 1245
detail = read(work / '逐项复核.csv')
numbers = Counter(r['索引编号'] for r in detail if r['类型'] != '上下文')
assert sum(numbers.values()) == 2624
passed = {line[5:] for file in ['core.log','frozen-native.log','native.log']
          for line in (work / file).read_text(encoding='utf-8-sig').splitlines() if line.startswith('PASS ')}
ui = {}
for file in (work / '中文 路径' / '.local').glob('*-checks.json'):
    for n in json.loads(file.read_text(encoding='utf-8-sig')):
        ui[n] = file.name
assert len(set(ui.values())) >= 5
# Each entry specifies the observable V2 boundary. No group or keyword counts as a pass.
reviews = {}
def add(ids, evidence, scope):
    for n in map(int, ids.split()):
        assert n not in reviews, n
        reviews[n] = (evidence, scope)

add('98','@98 @771 @97','离线验证软件检查异常或无效响应不缓存不泄密，后续自动检查可正常重试。无旧 JSON 缓存读取路径。')
add('106','','仅从固定清单生成本地 ZIP，拒绝未列出的文件名与越界路径。')
add('158','','离线验证 SingleFlight 合并并发轮询并丢弃过期观察结果。')
add('163 321','','终态任务耗时固定为原始结束时间减去开始时间。')
add('166','','离线验证重载后可见外部终止状态并保留下一条未决任务。')
add('168 169','','在线句柄不可被覆盖，查询失败不产生虚假退出。')
add('173','','离线验证仅出口节点携带 dialer-proxy 且空组被拒绝。')
add('176','','离线验证入口节点 DNS 限定域名、启用类型 64/65 过滤且隐藏凭据。')
add('254 256 257','', '固定进程快照验证退出、未退出、无桌面客户端分支。未操作真实客户端。')
add('258','','离线验证境外规则优先级与 DNS 同组策略，篡改即拒绝。')
add('259','','离线验证旧生成版本、缺失地区与地区漂移均产生明确告警。')
add('264','@264 @1017','离线验证 WPF 主窗口加载全部目录页且单实例运行，未启动浏览器或旧 JS 运行时。')
add('265','','离线验证安全 YAML 往返保持标量语义并拒绝损坏语法与锚点。')
add('266 268','V1-0266 confirmation is consumed once|S06 expired preparation','离线验证准备令牌绑定操作编号且仅消费一次。')
add('269','','离线验证规则来源损坏时拒绝发布且不改动已应用记录与客户端文件。')
add('271','V1-0271 unrelated broken YAML skipped|V1-0271 ambiguous selection needs all sources','按 UID 隔离 YAML，身份不明确时不忽略候选。')
add('276','@276 @5 @6 @7|scope review','离线验证建议按钮按状态路由到目标页，清空建议后隐藏旧项与提醒计数。')
add('289','','离线验证 DNS 类型 1/64/65 查询报文与应答解析（含截断 A 记录拒绝）。')
add('328','@328 @358 @359 @361 @362 @364 @365 @367','离线验证任务停靠栏追踪、取消文案、失联与终止。旧 HTTP 会话改为本机进程。')
add('329','@329 @194 @195 @196 @249 @912','离线验证表单精确选择、来源变更使确认失效与提交字段构建。')
add('431 433 435 470','@431 @433 @435 @470 @8 @356 @409|L04 operation lock','离线验证窗口忙碌时拒绝关闭与重复提交，异常后解锁并允许空闲关闭。')
add('432 434 443','@412 @413','V1→V2 架构替换：WPF 主窗口单实例控制应用生命期，取消浏览器心跳 HTTP 存活推断。')
add('436','@436|B01 B02 B03 L03 resume exact task after restart|@409','离线验证设置恢复请求合同、只读事务编号及规则优先于设置的恢复顺序。')
add('437','@437 @383 @384 @385','离线验证无历史成功时读取失败不标通过、不泄密，过期读取不覆盖缓存。')
add('440','V1-0440 no evidence of supervised worker|V1-0718 confirmed interruption','拒绝不明状态，监督锁均已释放且看护已结束时允许恢复。')
add('442 444','@412 @413|B02 same session handshake','V1→V2 架构替换：单进程 WPF 窗口与本地管道唤醒替代旧无窗口 HTTP 服务器。')
add('445','','首次基线缺失或损坏时拒绝重新捕获。')
add('447','','删除快照须精确确认且受首点、引用与锁保护。')
add('448','@448 @415 @416 @419','离线验证软件检查异步非阻塞、并发去重与手动强制重试。')
add('449','@449|P07 single use|P07 operation lock|@994','离线验证清理预览确认、单次令牌失效、演练锁保护及清理后复位。')
add('451','@451 @772 @974 @975|V1-0103 modified payload rejected','离线验证便携包清单校验、防并发点击、异常失败不落盘且拒绝覆盖已有文件。')
add('452','@452|N04 local export|@65 @66','离线验证读取已校验本地导出并拒绝路径穿越，不经 HTTP 路由。')
add('453','@64','V1→V2 架构替换：仅复制固定 GitHub Gist 首页地址，不再由程序直接启动浏览器。')
add('455','','离线模拟 API 仅返回包含移动文件的私密 Gist。')
add('456','','离线模拟 API 验证私密创建及按文件名增量更新。')
add('463','','离线验证安全重配流程并拒绝失效选择。')
add('465','','离线验证无历史 plan.json 时首次配置可创建基线并提交。')
add('468','V1-0468 elevated and regular console|@888','读取两种本地输出，窗口显示阶段日志。')
add('471','@471 @1003 @1004 @1005 @1006','离线验证错误与常规日志分区隔离，常规日志默认折叠。')
add('472','@472|B02 same session handshake','离线验证命名管道连接未写字节即断开时监听仍保持存活，后续唤醒正常。')
add('473','','离线验证自定义间隔天数持久化并同步至任务模型。')
add('474','V1-0474 stuck job interrupted and cancellable policy|B06 observed exit|B06 protected|B06 race','离线验证失联任务标记为中断、受保护操作拒绝取消、确认退出后解除占用。')
add('477','@477 @854 @855','离线验证已配置无验收记录时显示未验收而非通过，配置状态与验收状态分离。')
add('483','','离线验证写入失败保留原始设置文件与任务注册。')
add('485 486 487','@485 @486 @487|B09 partial start discarded|@358 @367','离线验证启动前失败不留任务目录、运行中拒绝并发追踪、终态结案按终止记录计算耗时。')
add('501 658','A01 disabled actions|@412','V1→V2 架构替换：自包含单文件运行，不再寻找 Python、依赖断言优化或引导安装模块。')
add('502','','离线验证重启前要求客户端退出且阻止 PID 复用替代。')
add('506 507','','离线验证看护使用原始封存快照且仅回滚一次，篡改快照拒绝救援。')
add('510','@510|O01 ToolFailure|P04 no raw data','离线验证导出、日志读取与状态刷新失败均返回中文安全摘要，不泄露原始异常或凭据。')
add('514 515','','离线验证 LAN 原始变动拒绝与规范化后无变化放行。')
add('518','','离线验证无订阅时独立静态出口可配置并更新规则。')
add('533 534','V1-0533 rules and traffic rolled back|V1-0534 traffic-only rollback preserves original bytes|K10 raw index rollback|K11 physical quota only','离线验证规则与流量同批发布失败及仅流量写入失败时回滚并保留原始字节。')
add('536','','离线验证恢复时剥离托管脚本并保留最新远程/本地来源。')
add('537 538 539','','离线验证候选校验、增强脚本与加载确认三层均拒绝错误方向或绕过。')
add('541 545','','离线验证链式更新失败完整回滚及普通主配置下伴随链式继续更新。')
add('542 543','@542 @543 @178 @179 @207 @252|B02 IPC roles Apply','离线验证双跳选择经本机 HostMessage IPC 授权传递，且凭据在摘要与模型 ToString 中脱敏。')
add('551','V1-0551 exact source and rule files|P02 same count wrong policy and duplicate node','离线验证规则库缺失、节点不匹配、重复节点与损坏 YAML 的配置核查行为。')
add('571 574 643 645','','离线验证规则或设置未决标记在任何写入前阻断新操作。')
add('583','','离线验证 ApplyImpact 返回 6 项类型化差异并在过期时转为待核实。')
add('646 650 657','B05 persisted|@657 @888','离线验证失败任务记录起止事件且缺失补充计划不产生系统写入。')
add('649','','离线验证预检失败保持客户端打开并记录失败耗时。')
add('653 654 655 656 659 662','','控制台编号、取消和结果文案采用离线输入或返回码。')
add('660 661','V1-0468 elevated and regular console|@884 @885','V1→V2 架构替换：受管工作进程以结构化阶段与退出码通信，替代提权 PowerShell 原始控制台捕获。')
add('664 666 667 668 669 670','V1-0114 altered release|V1-0117 untrusted package rejected before write|V1-0138 no metadata redirects|V1-0665 manifest modified','V1→V2 架构替换：移除 Python/Node 运行库下载器，改为签名发行、摘要、禁用重定向与固定清单校验。')
add('671 673','','恢复最小连通性，首个有效响应即停止，三次失败不得通过。')
add('674 735','','离线验证拒绝替换首次基线指针且保护旧版单目录基线。')
add('677','deployment Reconfigure|@888','V1→V2 架构替换：安全重配由独立受管工作进程执行，经结构化记录传递阶段而非浏览器与原始控制台。')
add('679 680','','离线验证已提交看护不回滚，父进程失联后离线触发恢复。')
add('683 685','','离线验证阶段超时停止受管工作进程且 180s/360s 看护时限精确生效。')
add('684 721 807','reload no content|startup retry','模拟无响应管道被取消及 204 响应立即返回。')
add('686','','离线验证恢复计划不重放备份中历史 clash-verge.yaml。')
add('687','','当前 Windows 进程 PID 和启动时间复核。')
add('689 693 694 695 699 700 720','','TUN 对照、网卡、恢复、监督及失败记录。全部为故障样例。')
add('703 705','O02 no faults','防火墙证据不完整时不注入故障。')
add('704 707 709 712','','验证阶段顺序、配置版本、进度和恢复后报告。')
add('706','O02 finally TunDnsLeak','DNS 泄漏样例后仍核对 IPv6 绑定。')
add('713','P03 legacy classification|@985 @986 @987','缺失阶段降级为旧版并将防火墙标为未核实。')
add('714 715 716','','离线验证有界看护窗口、双故障类型恢复及失败恢复保留待重试。')
add('718','V1-0718 confirmed interruption|V1-0718 watcher active|V1-0718 worker active','缺失失败记录时须有监督及退出证据。')
add('723 724 729','V1-0723 absent file and absent task restored|V1-0724 rollback failure stays pending|V1-0729 crash before task write needs no task rollback|L03 absent after rollback|L03 interrupted task registration|L03 original XML DACL and disabled state','离线验证无原始文件/任务回滚、回滚失败保留未决标记、任务写入前崩溃无需回滚任务。')
add('727','','离线验证并发保存被互斥锁拒绝且不改动文件与任务。')
add('739 741','','独立目录中的 Windows 目录联接。')
add('755 758','','离线验证无 plan.json 可执行恢复且锁冲突拒绝而非跳过。')
add('761 762','','离线验证重载失败不重试，查询空响应允许有限重试。')
add('765 767','','独立子进程持锁并直接退出，验证新进程可重新取锁。')
add('768','','离线验证预检失败从未停止或重启客户端。')
add('788 790 791 793 794 805','','离线验证后加订阅、后改脚本、旧覆盖解包、重复应用及无日志恢复矩阵。')
add('799','','离线验证拒绝错误 provider URL 的运行配置。')
add('1079 1080','@1079 @1080|safe errors|V1-0517 no raw script errors|@72','离线验证已知校验错误与未知异常均展示中文安全摘要，不泄露异常类名或敏感正文。')
add('1081','','离线验证任务状态检查为只读布尔返回且不触发写入。')
add('1113','','离线验证自动同步严格遵守绑定、同意、全局开关和活动配置。')
add('1121','','离线验证规则恢复校验确认口令且不依赖当前配置读取。')
add('1135 1136 1137','V1-1135 direct bypass rolls back with active configuration|V1-1136 provider mismatch rolled back|V1-1137 incomplete rollback keeps pending marker|V1-1137 pending blocks next update|V1-1137 recovered before next update','离线验证临时直连回滚、重载不符回滚、回滚未完成阻断后续更新及恢复。')
add('1142','@1142 @1089 @1090 @1092 @1094','离线验证更新面板描述涵盖关联变化跳过、域名/IP 增删计数及链式配置同步提示。')
add('1143 1145 1146 1147','','离线验证活动链式保留控制密钥、篡改拦截、非活动链式不重载与缺节点不替换。')
add('1150','','离线验证完整配置写入与验收分离且安全重配不自动验收。')
add('1161','','离线验证失败阶段由枚举记录，不从错误文案推断。')
add('1167','V1-1167 timeout stops inherited child process|O01 ToolFailure|V1-0767 process termination releases lock','离线验证 Worker.Run 超时终止继承句柄的 PowerShell 子进程树并保留输出日志。')
add('1217 1235','','离线验证扩展包损坏时拒绝且不产生任何策略写入。')
add('1219','','离线验证嵌入式 WebRTC 扩展声明与主世界拦截脚本完整。')
add('1221 1225','','离线验证首次封存策略不被覆盖且篡改封存记录拒绝校验。')
add('1237 1239','V1-1237 offline baseline migration preserves original and later addons|V1-1239 missing sealed automatic migration record rejected|V1-1236 offline restore leaves force list untouched|V1-1238 offline record cannot write force list|V1-1229 changed slot blocks both operations before writes','离线验证 v2 离线基线迁移保留原记录及后续扩展、自动迁移记录缺失时拒绝核验。')
add('1245','','离线验证捕获、封存、写入、检测与恢复完整往返。')

assert len(reviews) == 178, len(reviews)
def evidence(key):
    if not key:
        return []
    if key.startswith('@'):
        return [ui[int(i)] + '#' + i for i in key.replace('@','').split()]
    assert key in passed, key
    return [key]
changes = {
    64:'固定地址复制，未直接打开网页。',
    66:'导出文件经本地校验读取，无 HTTP 下载。',
    1017:'八个明确选项，拆分自动前置、静态出口及已保存模式。',
    925:'原生列表按需生成控件，筛选移除旧项目。',
    412:'WPF 主窗口及本机单实例监听。',
    413:'三个本地唤醒信号代替浏览器心跳。',
    871:'忙时快捷入口可聚焦提示，不切换正在执行的操作。',
    236:'导入令牌在本地校验，传输经验证的选择对象。',
    194:'原精确节点失效时停止。未调用真实提交。',
    1038:'WPF 逻辑焦点，未验证物理键盘或读屏软件。'
}
for i in [349,350,351,352,364,365,988,989]:
    changes[i]='旧 HTTP 接口改为窗口直接调用或本机 IPC，未启动 HTTP 服务。'
for i in [13,14,16,43,47,48]:
    changes[i]='核对确认、目标或加密上传结果，旧网页请求字段已替换。'
def todo(r):
    return not any(r[f'alpha.{i} 新增执行证据'] for i in [9,10,11])
counts = Counter()
for r, current in zip(old, fresh, strict=True):
    rid = r['索引编号']
    assert all(r[k] == current[k] for k in ('索引编号','冻结内容摘要','起始行','结束行','测试文件','复核状态')), rid
    assert numbers[rid] == int(r['直接检查点数'])
    n = int(rid[3:])
    status = r['复核状态']
    tracks = sorted(t for t in passed if rid in t)
    if n in ui:
        tracks += [ui[n] + '#' + str(n)]
    note = ''
    if not todo(r):
        kind = '已有记录'
    elif status.startswith('旧版界面'):
        assert n in ui, rid
        kind = 'WPF 分项复测'
        note = changes.get(n, '离屏控件、状态或提交前模型。实际系统未操作。')
    elif status.startswith('静态'):
        keys, note = reviews[n]
        for item in keys.split('|'):
            tracks += evidence(item)
        assert tracks, rid
        kind = '静态项专测' if n in ui or any(rid in t for t in passed) else '相关分项复核'
    elif status.startswith('已核对'):
        tracks += evidence(r['V2 断言或差异编号'])
        kind = '既有分项重跑'
        note = '仅验证列出的断言，未证明原方法全部分支。'
    elif status.startswith('自包含'):
        kind = '自包含架构差异'
        tracks += evidence('V1-0117 untrusted package rejected before write') + ['report.json / WindowCheck']
        note = '不分发或安装解释器。检查解压启动、文件清单及受信发行边界。'
    elif status.startswith('候选'):
        assert numbers[rid] == 0
        kind = '上下文'
        note = '导入、模拟行为或断言辅助函数，无独立断言。'
    elif status.startswith('需对照'):
        assert n == 845
        kind = '原生预览替换'
        tracks += evidence('D01 empty firewall inventory') + evidence('@891')
        note = '旧 PowerShell 预览改为编译后的 C# 模型，原生脚本另作语法检查。'
    else:
        kind = '冻结原生或扩展'
        tracks.append(current['V2 断言或差异编号'])
    r['3.0.0 分类'] = kind
    r['3.0.0 执行证据'] = ' / '.join(dict.fromkeys(tracks))
    r['3.0.0 边界'] = note
    if kind == '相关分项复核':
        assert n in spans, rid
    r['3.0.0 源码复核'] = ' / '.join(spans.get(n, []))
    counts[kind] += 1
assert counts['WPF 分项复测'] == 113 and counts['静态项专测'] + counts['相关分项复核'] == 178
assert counts['静态项专测'] == 161 and counts['相关分项复核'] == 17 and counts['既有分项重跑'] == 166
byid = {row['索引编号']:row for row in old}
for row in detail:
    for key in ('3.0.0 分类','3.0.0 执行证据','3.0.0 边界','3.0.0 源码复核'):
        row[key] = byid[row['索引编号']][key]
save(work / '复测索引.csv', old)
save(work / '逐项对照.csv', detail)
print(dict(counts))
