"""Read-only diagnosis. Only fixed labels and enumerated outcomes may leave this module."""
import datetime
import io
import json
import zipfile

from app_release import VERSION

STAGES = {
    'firewall-before': '演练前防火墙', 'node-outage': '节点故障保护',
    'tun-off': 'TUN 关闭保护', 'core-exit': '停核保护',
    'post-recovery': '恢复后复测', 'firewall-after': '演练后防火墙',
}
CHECKS = ('内核运行模式', '国内网站', '海外出口地区', 'DNS A/64/65', 'TUN DNS 接管',
          'IPv6 公网阻断', 'Git/GitHub', 'npm', 'UDP STUN', 'UDP 出口与节点路由')
DRIFT = ('海外域名优先', '海外 DNS 优先', '进程匹配', '配置生成版本', 'IPv6 全局禁用值')
REGION = ('国家/地区', '已保存区域格式', '系统时区')
LABELS = {'ok': '符合', 'unknown': '待核实', 'warn': '需关注', 'bad': '异常',
          'blocked': '待恢复', 'history': '历史通过', 'idle': '未配置'}
LIMIT = '仅汇总本机设置和历史记录。当前联网、实际浏览器行为、虚拟网络、Claude 服务与账号均未验证。'


def _dict(value):
    return value if isinstance(value, dict) else {}


def _outcomes(rows, names, key='title'):
    rows = rows if isinstance(rows, list) else []
    result = {}
    for name in names:
        matches = [r.get('status') for r in rows if _dict(r).get(key) == name]
        result[name] = next((status for status in ('passed', 'failed', 'untested')
                             if matches == [status]), 'unknown')
    return result


def _time(value):
    try:
        return datetime.datetime.fromisoformat(value).astimezone()
    except (TypeError, ValueError, OSError, OverflowError):
        return None


def inventory(root, plan):
    """Inspect only the recorded source. Do not discover, select or replace nodes."""
    import client
    import yaml

    result = {}
    try:
        result['rule_files'] = all((root / name).stat().st_size > 0 and (root / name).is_file()
                                   for name in ('geosite.dat', 'geoip.dat'))
    except FileNotFoundError:
        result['rule_files'] = False
    except OSError:
        pass
    uid, node = plan.get('subscription_uid'), plan.get('node')
    if not uid or not node:
        return result
    try:
        index = client.load(root / 'profiles.yaml')
        entries = [p for p in index['items'] if _dict(p).get('uid') == uid]
        if len(entries) != 1 or not entries[0].get('file'):
            result['recorded_node'] = False
            return result
        source = client.safe_file(root, 'profiles/' + entries[0]['file'])
        data = client.load(source)
        proxies = _dict(data).get('proxies')
        if isinstance(proxies, list):
            result['recorded_node'] = sum(_dict(p).get('name') == node for p in proxies) == 1
    except FileNotFoundError:
        result['recorded_node'] = False
    except (OSError, KeyError, TypeError, ValueError, RuntimeError, AssertionError, yaml.YAMLError):
        pass
    return result


def summarize(state):
    """Never copy source strings, identifiers, arbitrary keys, raw errors or arrays."""
    rows = []
    def add(code, title, status, detail, action=''):
        rows.append(dict(code=code, title=title, status=status, label=LABELS[status],
                         detail=detail, action=action))

    collection = _dict(state.get('collection'))
    def fresh(key):
        section = _dict(collection.get(key))
        stamp = _time(section.get('read_at'))
        return bool(stamp and section.get('stale') is False and not section.get('refreshing')
                    and not section.get('error')
                    and abs((datetime.datetime.now().astimezone() - stamp).total_seconds()) < 30)

    op = _dict(state.get('operation'))
    pending = False
    for field, label, action in (
        ('pending_tun', '故障演练恢复未确认，请先查看恢复记录。', 'logs'),
        ('pending_firewall', '防火墙回滚尚未确认，请检查恢复记录。', 'logs'),
        ('pending_rule_update', '存在未完成的发布事务，请恢复上次更新。', 'updates'),
        ('settings_pending', '上次设置保存中断，请恢复原设置。', 'snapshots'),
        ('reconfigure_active', '重新配置或恢复正在进行，请等待结束后刷新。', 'refresh'),
    ):
        if op.get(field):
            pending = True
            add(field, '恢复保护', 'blocked', label, action)
    if not pending:
        add('recovery', '恢复保护', 'ok' if op else 'unknown',
            '未发现待恢复事务。' if op else '未读取恢复状态。')

    configured = state.get('configured') is True
    plan = _dict(state.get('plan'))
    if not configured:
        if plan.get('exists') or state.get('configured_error'):
            add('configuration', '配置关联', 'bad', '未找到对应的项目配置。请检查订阅和节点后再配置。', 'overview')
        else:
            add('configuration', '配置关联', 'idle', '尚未应用项目配置。请先选择现有节点。', 'overview')

    baseline = state.get('baseline_status')
    if baseline == 'reuse' and state.get('baseline'):
        sealed = any(_dict(item).get('name') == state['baseline'] and item.get('sealed') is True
                     for item in state.get('snapshots') or [])
        if sealed:
            add('baseline', '首次基线', 'ok', '找到已封存的恢复点，未重新校验文件。')
        else:
            add('baseline', '首次基线', 'warn', '恢复点封存状态待核实，请检查快照。', 'snapshots')
    elif baseline == 'create' and not configured:
        add('baseline', '首次基线', 'idle', '首次配置时保存本机原值。')
    else:
        add('baseline', '首次基线', 'bad', '无法确认原始恢复点。请检查原记录，切勿用当前配置覆盖。', 'snapshots')

    bypass = _dict(state.get('direct_bypass'))
    if bypass.get('error') or type(bypass.get('has_active')) is not bool:
        add('bypass', '临时直连', 'unknown', '清单不可用，不能确认关闭状态。', 'bypass')
    elif bypass.get('cleanup_pending'):
        add('bypass', '临时直连', 'warn', '旧连接或 DNS 清理未确认，请重试清理。', 'bypass')
    elif bypass['has_active']:
        add('bypass', '临时直连', 'warn', '有已开启的分组，请核对是否仍需放行。', 'bypass')
    else:
        add('bypass', '临时直连', 'ok', '本机清单无开启分组。')

    now = _dict(_dict(state.get('preview')).get('current')) if fresh('preview') else {}
    names = DRIFT + REGION + ('启用的 IPv6 绑定数',)
    if plan.get('chain'):
        names += ('链式方向与节点 DNS',)
    checks = _outcomes(_dict(now.get('health')).get('checks'), names)
    if configured:
        service = _dict(state.get('service')) if fresh('service') else {}
        def check(code, title, value, passed, failed, action):
            if value is None:
                add(code, title, 'unknown', '缺少有效的本机数据，请刷新状态。', 'refresh')
            elif value:
                add(code, title, 'ok', passed)
            else:
                add(code, title, 'bad', failed, action)

        for code, title, good, bad in (
            ('rule_files', '本机规则库', '两个规则库文件均存在且非空，未核验内容。',
             '规则库缺失或为空。请在 Clash Verge 补齐 geosite.dat 和 geoip.dat 后刷新。'),
            ('recorded_node', '原订阅与精确节点', '记录的名称在原订阅内唯一匹配。',
             '原订阅、节点缺失或重名，请在一键配置中重新核对精确节点。'),
        ):
            value = now.get(code)
            check(code, title, value if type(value) is bool else None, good, bad,
                  'overview' if code == 'recorded_node' else 'refresh')

        running = service.get('service')
        check('service', 'Clash 服务', None if running in (None, 'Unknown') else running == 'Running',
              '服务正在运行。', '未观察到服务运行。请在 Clash Verge 检查服务模式。', 'refresh')
        core = service.get('core_running')
        check('core', '内核进程', core if type(core) is bool else None,
              '检测到内核进程，未测试转发。', '未检测到内核进程。请检查 Clash Verge 后刷新。', 'refresh')

        def flags(*fields):
            values = [now.get(key) for key in fields]
            if any(v in ('关闭', '部分开启', '未完整开启', '未发现开启') for v in values):
                return False
            return True if all(v == '开启' for v in values) else None

        check('tun', 'TUN 与严格路由', flags('tun_simple', 'strict_route_simple'),
              '配置文件中均已开启。', 'TUN 或严格路由关闭，请检查配置。', 'overview')
        check('dns', 'DNS 接管与过滤', flags('dns_protection', 'dns_filter_simple'),
              '配置包含接管和 64/65 过滤。', 'DNS 或 TUN 保护设置不完整，请重新配置。', 'overview')
        check('firewall', '防火墙默认出站', flags('firewall_state'),
              '三个配置文件均阻断默认出站，详细规则需复核。', '默认出站阻断不完整，请检查并补充配置。', 'supplement')
        for code, title, fields, action in (
            ('rules', '分流、版本与全局 IPv6', DRIFT + (('链式方向与节点 DNS',) if plan.get('chain') else ()), 'overview'),
            ('ipv6', 'IPv6 网卡绑定', ('启用的 IPv6 绑定数',), 'supplement'),
            ('region', '地区、格式与时区', REGION, 'supplement'),
        ):
            failed = [key for key in fields if checks[key] == 'failed']
            verdict = False if failed else True if all(checks[key] == 'passed' for key in fields) else None
            check(code, title, verdict, '本机设置与目标一致。', '、'.join(failed) + '不一致，请' +
                  ('重新配置。' if action == 'overview' else '补充配置。'), action)
        browsers = _dict(now.get('webrtc')).get('browsers') or []
        rtc = [_dict(item).get('configuration_state') for item in browsers
               if _dict(item).get('browser') in ('Chrome', 'Edge', 'Firefox')]
        complete = {name for name in ('Chrome', 'Edge', 'Firefox')
                    if any(_dict(item).get('browser') == name and item.get('configuration_state') == '已配置'
                           for item in browsers)}
        check('webrtc', 'WebRTC 受管设置',
              False if any(v in ('待应用策略', '待配置自动安装') for v in rtc)
              else True if {'Chrome', 'Edge', 'Firefox'} <= complete else None,
              '受管设置已记录，浏览器行为未验证。', '部分策略或扩展安排缺失，请补充配置。', 'supplement')

        update = _dict(state.get('update'))
        last = _dict(update.get('last'))
        if not fresh('update'):
            add('updates', '规则更新', 'unknown', '更新状态待刷新。', 'refresh')
        elif last.get('large_delta_review_required'):
            add('updates', '规则更新', 'warn', '规则变化较大，请审核本次候选。', 'updates')
        elif last.get('time') and (last.get('skipped') or last.get('success') is False):
            add('updates', '规则更新', 'warn', '上次更新跳过或失败，请查看更新记录。', 'updates')
        elif update.get('mode') == 'scheduled' and _dict(update.get('task')).get('installed') is False:
            add('updates', '规则更新', 'warn', '定时更新已选择，但未找到计划任务。', 'updates')
        elif not last.get('time') or last.get('recovery_only') or last.get('success') is not True:
            add('updates', '规则更新', 'unknown', '缺少规则检查结果，请查看更新页。', 'updates')
        else:
            add('updates', '规则更新', 'ok', '上次更新成功，未联网检查最新版本。')

    audit = _dict(state.get('verification'))
    stages = _outcomes(audit.get('stages'), STAGES, 'id')
    tests = _outcomes(audit.get('checks'), CHECKS)
    stamp = _time(audit.get('time'))
    applied = _time(state.get('configuration_time'))
    matches = bool(configured and audit.get('available') and stamp and stamp <= datetime.datetime.now().astimezone()
                   and (not applied or stamp >= applied) and audit.get('configuration_matches_current') is True
                   and audit.get('source_matches_current') is True)
    failures = [STAGES[key] for key, value in stages.items() if value == 'failed']
    failures.extend(key for key, value in tests.items() if value == 'failed')
    if not configured:
        add('audit', '历史验收', 'idle', '配置完成后可进行完整网络验收。')
    elif not matches:
        add('audit', '历史验收', 'unknown', '无可关联的验收记录，可进行完整网络验收。', 'audit')
    elif failures or audit.get('success') is False or audit.get('dns_failed') is True:
        add('audit', '历史验收', 'bad', '上次未通过' + ('（' + '、'.join(failures) + '）' if failures else '') + '，请检查日志。', 'logs')
    elif audit.get('coverage') == 'full-network' and audit.get('success') is True and all(v == 'passed' for v in stages.values()):
        if datetime.datetime.now().astimezone() - stamp > datetime.timedelta(days=1):
            add('audit', '历史验收', 'warn', '六阶段验收曾通过，记录已超过 24 小时，建议重新验收。', 'audit')
        else:
            add('audit', '历史验收', 'history', '对应本次配置的六阶段验收曾通过，当前网络未验证。')
    else:
        add('audit', '历史验收', 'unknown', '记录仅覆盖部分阶段，可进行完整网络验收。', 'audit')

    if configured and _dict(state.get('last_run')).get('success') is False and _dict(state.get('last_run')).get('action'):
        add('last_job', '最近任务', 'warn', '最近一次操作未成功，请先检查对应日志。', 'logs')

    priority = ('blocked', 'bad', 'idle', 'warn', 'unknown', 'history', 'ok')
    rows.sort(key=lambda item: priority.index(item['status']))
    return dict(rows=rows, configuration=checks, stages=stages, tests=tests, related=matches, limit=LIMIT)


def diagnostic_zip(state):
    # Recompute from fixed inputs. Never serialize a cached UI payload or read logs.
    summary = summarize(state)
    record = dict(schema=1, version=VERSION, **summary)
    lines = ['网络诊断摘要  v' + VERSION, LIMIT, '']
    lines.extend(f"【{item['label']}】{item['title']}  {item['detail']}" for item in summary['rows'])
    lines += ['', '历史验收阶段（' + ('对应当前配置' if summary['related'] else '关联未确认') + '）']
    labels = {'passed': '通过', 'failed': '未通过', 'unknown': '未核实', 'untested': '未测试'}
    lines.extend(title + '  ' + labels[summary['stages'][key]] for key, title in STAGES.items())
    output = io.BytesIO()
    with zipfile.ZipFile(output, 'w', zipfile.ZIP_DEFLATED) as package:
        package.writestr('summary.txt', '\r\n'.join(lines).encode('utf-8-sig'))
        package.writestr('diagnostics.json', json.dumps(record, ensure_ascii=False, indent=2).encode())
    return output.getvalue()
