"""Local GUI reports and bounded log readers. No HTTP handlers or live probes."""
import datetime
import json
import os
import re
from pathlib import Path

import gui_settings
import mobile_export


def read_json(path, default=None):
    path = Path(path)
    if not path.is_file():
        return default
    try:
        return json.loads(path.read_text(encoding='utf-8-sig'))
    except (OSError, ValueError):
        return default


def parse_time(value):
    if not isinstance(value, str):
        return None
    try:
        return datetime.datetime.fromisoformat(value)
    except ValueError:
        return None


def read_events(path, limit=400):
    path = Path(path)
    if not path.is_file():
        return []
    try:
        text = tail_text(path, limit=800000, lines=max(limit * 4, 1600))
    except OSError:
        return []
    events = []
    for line in text.splitlines():
        line = line.strip().lstrip('\ufeff')
        if not line:
            continue
        try:
            value = json.loads(line)
        except ValueError:
            continue
        if isinstance(value, dict):
            events.append(value)
    return events[-limit:]


def tail_text(path, limit=24000, lines=140):
    path = Path(path)
    if not path.is_file():
        return ''
    try:
        with path.open('rb') as stream:
            stream.seek(0, os.SEEK_END)
            size = stream.tell()
            stream.seek(max(0, size - (limit * 4 + 4)))
            data = stream.read(limit * 4 + 4).decode('utf-8', errors='replace')
    except OSError:
        return ''
    values = data.splitlines()[-lines:]
    text = '\n'.join(values)
    return text[-limit:]


def job_console(folder, limit=30000, lines=200):
    output = '\n'.join(filter(None, (
        tail_text(folder / 'console.log', limit, lines),
        tail_text(folder / 'elevated.log', limit, lines),
    )))
    return '\n'.join(output.splitlines()[-lines:])[-limit:]


def update_summary(local, task):
    try:
        settings = gui_settings.load(local)
    except (ValueError, OSError) as exc:
        settings = {'version': 1, 'update': {'mode': 'scheduled', 'time': '13:00'}}
        settings['error'] = str(exc)
    last = read_json(local / 'update-result.json', {})
    if not isinstance(last, dict):
        last = {}
    if last.get('note') == 'Review .local reports; invalid source changes are not published.' and not last.get('reason'):
        last['reason'] = '上次规则更新失败；旧版记录未保存具体失败原因，请重新更新以获取详细报告。'
    def rule_counts(changes):
        return {key: {field: value for field, value in row.items()
                      if field in ('before', 'after', 'added', 'removed', 'ipv4_added', 'ipv4_removed')
                      and type(value) is int and value >= 0}
                for key, row in changes.items()
                if key in ('domains', 'ips', 'privateDomains', 'lanCidrs') and isinstance(row, dict)}

    review_id = last.get('review_id', '')
    reviews = last.get('reviews')
    review_ready = bool(last.get('large_delta_review_required')
                        and isinstance(review_id, str) and re.fullmatch(r'[a-f0-9]{64}', review_id)
                        and isinstance(reviews, list) and reviews and all(isinstance(row, dict) for row in reviews))
    clean_last = {
        'success': bool(last.get('success')),
        'skipped': bool(last.get('skipped')),
        'reason': str(last.get('reason') or last.get('note') or ''),
        'error': str(last.get('error') or ''),
        'time': str(last.get('time') or ''),
        'unchanged': bool(last.get('unchanged')),
        'migrated': bool(last.get('migrated')),
        'chain_profile_updated': bool(last.get('chain_profile_updated')),
        'chain_traffic_updated': bool(last.get('chain_traffic_updated')),
        'recovery_only': bool(last.get('recovery_only')),
        'recovery_required': bool(last.get('recovery_required')),
        'large_delta_review_required': review_ready,
        'large_delta_approved': bool(last.get('large_delta_approved')),
        'review_id': review_id if review_ready else '',
        'reviews': [rule_counts(row) for row in reviews] if review_ready else [],
        'mobile_gist_sync': last.get('mobile_gist_sync') if isinstance(last.get('mobile_gist_sync'), dict) else {},
        'source': 'Loyalsoldier/clash-rules' if last.get('source') == 'Loyalsoldier/clash-rules' else '',
        'changes': rule_counts(last['changes']) if isinstance(last.get('changes'), dict) else {},
    }
    stale = True
    moment = parse_time(clean_last.get('time'))
    if clean_last.get('success') and not clean_last.get('skipped') and not clean_last.get('recovery_only') and moment is not None:
        stale = (datetime.datetime.now().astimezone() - moment).total_seconds() > 24 * 3600
    elif not clean_last.get('time'):
        stale = True
    else:
        stale = True
    try:
        mobile_gist_auto_sync = mobile_export.gist_auto_sync(local)
    except (OSError, ValueError):
        mobile_gist_auto_sync = None
    return {
        'settings': settings,
        'task': task,
        'last': clean_last,
        'stale': stale,
        'mode': settings.get('update', {}).get('mode', 'scheduled'),
        'time': settings.get('update', {}).get('time', '13:00'),
        'days': settings.get('update', {}).get('days', 1),
        'mobile_gist_auto_sync': mobile_gist_auto_sync,
    }

def verification_summary(local):
    report = read_json(local / 'verification.json', {})
    if not isinstance(report, dict) or not report:
        return {'available': False}
    stages = report.get('stages') if isinstance(report.get('stages'), dict) else {}
    stage_rows = []
    for name, title in (('firewall-before', '演练前完整防火墙复核'), ('node-outage', '节点故障保护'), ('tun-off', '关闭 TUN、内核保持运行'), ('core-exit', '停核保护'), ('post-recovery', '恢复后复测'), ('firewall-after', '演练后完整防火墙复核')):
        entry = stages.get(name) if isinstance(stages.get(name), dict) else {}
        passed = entry.get('success') is True and (not name.startswith('firewall-') or entry.get('full_verified') is True)
        stage_rows.append({'id': name, 'title': title, 'tested': bool(entry), 'success': passed,
                           'status': 'passed' if passed else 'unverified' if not entry or entry.get('status') == 'unverified' else 'failed'})
    egress = report.get('egress') if isinstance(report.get('egress'), dict) else {}
    checks = []
    checks.append({'title': '内核运行模式', 'status': 'passed' if report.get('runtime_mode') == 'rule' else 'unknown'})
    checks.append({'title': '国内网站', 'status': 'passed' if report.get('domestic') else 'unknown'})
    checks.append({'title': '海外出口地区', 'status': 'passed' if egress.get('country') else 'unknown'})
    dns = report.get('dns') if isinstance(report.get('dns'), list) else []
    dns_status = 'passed' if dns and all(x.get('passed') for x in dns) else 'failed' if dns else 'unknown'
    checks.append({'title': 'DNS A/64/65', 'status': dns_status})
    checks.append({'title': 'TUN DNS 接管', 'status': 'passed' if report.get('fake_ip_hijack') else 'unknown'})
    checks.append({'title': 'IPv6 公网阻断', 'status': 'passed' if report.get('ipv6_public_blocked') else 'unknown'})
    for key, title in (('git', 'Git/GitHub'), ('npm', 'npm'), ('stun', 'UDP STUN')):
        value = report.get(key) if isinstance(report.get(key), dict) else {}
        status = value.get('status')
        if status == 'not-tested':
            status = 'untested'
        checks.append({'title': title, 'status': status or 'unknown'})
    udp = report.get('udp_egress') if isinstance(report.get('udp_egress'), dict) else {}
    checks.append({'title': 'UDP 出口与节点路由', 'status': 'passed' if udp.get('verified') else 'failed' if udp else 'unknown'})
    from config_health import source_digest, configuration_revision
    tested_revision = report.get('configuration_revision')
    current_revision = configuration_revision(local) if tested_revision else None
    from verification_reports import coverage_for
    return {
        'available': True,
        'source_matches_current': report.get('source_digest') == source_digest(),
        'configuration_matches_current': tested_revision == current_revision if current_revision else None,
        'coverage': coverage_for(stages) if stages else 'legacy',
        'evidence_kind': 'historical-network-test',
        'current_verified': False,
        'success': bool(report.get('success')),
        'time': str(report.get('time') or ''),
        'run_id': str(report.get('run_id') or ''),
        'egress': {'country': str(egress.get('country') or ''), 'city': str(egress.get('city') or '')},
        'dns_failed': dns_status == 'failed',
        'dns_status': dns_status,
        'stages': stage_rows,
        'checks': checks,
        'not_tested': [str(x) for x in report.get('not_tested', []) if isinstance(x, str)],
        'limitations': [
            '未测试浏览器 WebRTC、浏览器指纹、Claude 网页与账号可用性。',
            '未测试 Docker 容器、WSL 和虚拟机内部出口。',
            '通过检测只代表当时观测到的结果，不保证未来所有应用或线路。',
        ],
    }

def reconfigure_runs(local):
    root = local / 'reconfigure-runs'
    rows = []
    if not root.is_dir():
        return rows
    for folder in sorted(root.iterdir(), key=lambda p: p.name, reverse=True)[:8]:
        if not folder.is_dir():
            continue
        status = read_json(folder / 'status.json', {})
        if not isinstance(status, dict):
            continue
        rows.append({
            'id': folder.name[:8],
            'stage': str(status.get('stage') or ''),
            'success': bool(status.get('success')),
            'error': str(status.get('error') or ''),
            'record_warning': str(status.get('record_warning') or ''),
            'time': datetime.datetime.fromtimestamp(folder.stat().st_mtime).astimezone().isoformat(timespec='seconds'),
            'recovered': (folder / 'recovery-result.json').is_file(),
        })
    return rows
