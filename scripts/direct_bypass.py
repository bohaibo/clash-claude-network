"""Local-only temporary direct bypass rules (IP/domain/process) with strict safety checks.

Rules stay out of mobile profiles. Explicit Windows sync encrypts a separate copy.
Runtime rules are injected strictly AFTER Claude protection and BEFORE
GEOSITE,geolocation-!cn so Claude traffic and IPv6 blocking invariants stay intact.
"""
from checks import require
from atomic_files import replace_file
import hashlib, time
import copy, datetime, ipaddress, json, os, re, subprocess, uuid
from pathlib import Path, PureWindowsPath

PROJECT = Path(__file__).resolve().parent.parent
LOCAL = PROJECT / '.local'
STATE_FILE = 'direct-bypass.json'
MAX_GROUPS = 30
MAX_IPS_PER_GROUP = 50
MAX_DOMAINS_PER_GROUP = 50
MAX_PROCESSES_PER_GROUP = 30
MAX_ACTIVE_RULES = 200

BLOCKED_PROCESSES = frozenset({
    # Browsers: never let an entire browser bypass the pinned proxy.
    'chrome.exe', 'msedge.exe', 'firefox.exe', 'brave.exe', 'opera.exe',
    'vivaldi.exe', 'arc.exe', 'iexplore.exe', 'chromium.exe', 'waterfox.exe',
    'librewolf.exe', 'zen.exe', 'tor.exe',
    # Clash core & service.
    'verge-mihomo.exe', 'mihomo.exe', 'clash-verge.exe', 'clash-verge-service.exe',
    # Core Windows services, shells, and verification tools.
    'svchost.exe', 'lsass.exe', 'services.exe', 'wininit.exe', 'csrss.exe',
    'smss.exe', 'system', 'explorer.exe', 'cmd.exe', 'powershell.exe', 'pwsh.exe',
    'python.exe', 'pythonw.exe', 'node.exe', 'curl.exe', 'git.exe', 'npm.exe',
})

HIGHLIGHT_PROCESS_PREFIXES = (
    'todesk', 'sunlogin',
    'rustdesk', 'parsec', 'anydesk', 'teamviewer', 'tailscale', 'zerotier',
    'dontstarve',
)

DOMAIN_LABEL_RE = re.compile(r'^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$')
PROCESS_RE = re.compile(r'^[A-Za-z0-9][A-Za-z0-9._ -]{0,120}\.exe$', re.I)
GROUP_ID_RE = re.compile(r'^[a-z0-9][a-z0-9_-]{0,47}$')

class BypassError(ValueError):
    """User-facing validation or state error for temporary direct bypasses."""


def _now():
    return datetime.datetime.now().astimezone()


def _claude_policy():
    policy = json.loads((PROJECT / 'assets/claude-policy.json').read_text(encoding='utf-8'))
    protected_domains = tuple(
        d.lower() for d in (
            list(policy.get('claude', []))
            + list(policy.get('extraSuffix', []))
            + list(policy.get('extraExact', []))
            + ['servd-anthropic-website.b-cdn.net', 'challenges.cloudflare.com']
        )
    )
    protected_cidrs = tuple(ipaddress.IPv4Network(c, strict=False) for c in policy.get('claudeIpv4', []))
    protected_processes = frozenset(p.lower() for p in policy.get('claudeProcesses', []))
    return protected_domains, protected_cidrs, protected_processes


def normalize_ip_entry(raw, *, policy=None):
    from client import FAKE

    if not isinstance(raw, str):
        raise BypassError('IP 或网段必须是文本。')
    text = raw.strip()
    if not text:
        raise BypassError('IP 或网段不能为空。')
    if ':' in text:
        raise BypassError('不允许放行 IPv6 地址（本软件固定阻断公网 IPv6）。')
    try:
        net = ipaddress.IPv4Network(text if '/' in text else text + '/32', strict=False)
    except ValueError:
        raise BypassError(f'无效的 IPv4 地址或网段：{text}') from None
    if net.prefixlen < 16:
        raise BypassError(f'网段范围过大（前缀须 >= /16）：{net}')
    if net.overlaps(FAKE):
        raise BypassError(f'不能放行与 Fake-IP 保留段（{FAKE}）重叠的地址：{net}')
    if net.overlaps(ipaddress.IPv4Network('0.0.0.0/8')) or net == ipaddress.IPv4Network('255.255.255.255/32'):
        raise BypassError(f'不允许放行保留地址：{net}')
    _, protected_cidrs, _ = policy or _claude_policy()
    for protected in protected_cidrs:
        if net.overlaps(protected):
            raise BypassError(f'不能放行与 Claude 保护段重叠的地址：{net}')
    return str(net)


def normalize_domain_entry(raw, *, policy=None):
    if not isinstance(raw, str):
        raise BypassError('域名必须是文本。')
    text = raw.strip().lower()
    if not text:
        raise BypassError('域名不能为空。')
    is_suffix = False
    if text.startswith('+.'):
        is_suffix = True
        host = text[2:]
    elif text.startswith('*.'):
        is_suffix = True
        host = text[2:]
    elif text.startswith('.'):
        is_suffix = True
        host = text[1:]
    else:
        host = text
    host = host.rstrip('.')
    if not host or len(host) > 253 or '.' not in host:
        raise BypassError(f'域名须包含二级及以上完整域名（禁止顶级域或通配符）：{raw.strip()}')
    labels = host.split('.')
    if any(not DOMAIN_LABEL_RE.fullmatch(label) for label in labels):
        raise BypassError(f'域名格式无效：{raw.strip()}')
    try:
        ipaddress.ip_address(host)
    except ValueError:
        pass
    else:
        raise BypassError(f'IP 地址请填写到 IP 栏而不是域名栏：{raw.strip()}')
    protected_domains, _, _ = policy or _claude_policy()
    for protected in protected_domains:
        if host == protected or host.endswith('.' + protected):
            raise BypassError(f'不能放行受保护的域名或子域：{raw.strip()}')
        if is_suffix and protected.endswith('.' + host):
            raise BypassError(f'后缀域名覆盖了受保护域名，已拒绝：{raw.strip()}')
    return ('+.' + host) if is_suffix else host


def normalize_process_entry(raw, *, policy=None):
    if not isinstance(raw, str):
        raise BypassError('进程名必须是文本。')
    text = raw.strip()
    if not text:
        raise BypassError('进程名不能为空。')
    if '/' in text or '\\' in text or ':' in text:
        raise BypassError(f'进程名只需填文件名（例如 ExampleApp.exe），不要包含路径：{text}')
    if not PROCESS_RE.fullmatch(text):
        raise BypassError(f'无效的 Windows 进程名（须以 .exe 结尾）：{text}')
    lower = text.lower()
    _, _, protected_processes = policy or _claude_policy()
    if lower in protected_processes:
        raise BypassError(f'不能放行 Claude 保护进程：{text}')
    if lower in BLOCKED_PROCESSES:
        raise BypassError(f'出于防泄漏保护，禁止放行浏览器、核心或系统进程：{text}')
    return text


def validate_group(group, *, policy=None):
    if not isinstance(group, dict):
        raise BypassError('直连分组格式无效。')
    pol = policy or _claude_policy()
    gid = str(group.get('id') or '').strip().lower()
    if not gid:
        gid = 'custom-' + uuid.uuid4().hex[:10]
    if not GROUP_ID_RE.fullmatch(gid):
        raise BypassError('分组标识无效。')
    name = str(group.get('name') or '').strip()
    if not name or len(name) > 60 or any(ord(c) < 32 for c in name):
        raise BypassError('分组名称不能为空，且长度不超过 60 个字符。')
    note = str(group.get('note') or '').strip()
    if len(note) > 240 or any(ord(c) < 32 and c != '\n' for c in note):
        raise BypassError('备注长度不能超过 240 个字符。')
    raw_ips = group.get('ips') or []
    raw_domains = group.get('domains') or []
    raw_processes = group.get('processes') or []
    if not (isinstance(raw_ips, list) and isinstance(raw_domains, list) and isinstance(raw_processes, list)):
        raise BypassError('IP、域名和进程列表格式无效。')
    ips = list(dict.fromkeys(normalize_ip_entry(x, policy=pol) for x in raw_ips if str(x).strip()))
    domains = list(dict.fromkeys(normalize_domain_entry(x, policy=pol) for x in raw_domains if str(x).strip()))
    processes = []
    seen_proc = set()
    for x in raw_processes:
        if not str(x).strip():
            continue
        norm = normalize_process_entry(x, policy=pol)
        if norm.lower() not in seen_proc:
            seen_proc.add(norm.lower())
            processes.append(norm)
    if len(ips) > MAX_IPS_PER_GROUP:
        raise BypassError(f'单个分组最多 {MAX_IPS_PER_GROUP} 条 IP/网段。')
    if len(domains) > MAX_DOMAINS_PER_GROUP:
        raise BypassError(f'单个分组最多 {MAX_DOMAINS_PER_GROUP} 条域名。')
    if len(processes) > MAX_PROCESSES_PER_GROUP:
        raise BypassError(f'单个分组最多 {MAX_PROCESSES_PER_GROUP} 个进程名。')
    if not (ips or domains or processes):
        raise BypassError(f'分组「{name}」至少需要填写一条 IP、域名或进程名。')
    enabled = bool(group.get('enabled'))
    return {
        'id': gid,
        'name': name,
        'enabled': enabled,
        'ips': ips,
        'domains': domains,
        'processes': processes,
        'note': note,
    }


def default_state():
    return {
        'version': 1,
        'updated_at': '',
        'groups': [],
    }


def state_path(local=LOCAL):
    return Path(local) / STATE_FILE


def load_state(local=LOCAL):
    """Only a missing file represents a new installation."""
    try:
        data = state_path(local).read_bytes()
    except FileNotFoundError:
        return default_state()
    return decode_state(data)


def decode_state(data):
    """Use identical validation for local and decrypted group lists."""
    try:
        raw = json.loads(data.decode('utf-8-sig'))
        if (not isinstance(raw, dict) or type(raw.get('version')) is not int or raw['version'] != 1
                or not isinstance(raw.get('groups'), list) or len(raw['groups']) > MAX_GROUPS
                or not isinstance(raw.get('updated_at', ''), str)):
            raise ValueError()
        policy = _claude_policy()
        groups = []
        seen = set()
        for entry in raw['groups']:
            if (not isinstance(entry, dict) or not isinstance(entry.get('id'), str)
                    or not entry['id'].strip() or not isinstance(entry.get('name'), str)
                    or type(entry.get('enabled')) is not bool
                    or any(not isinstance(entry.get(k, []), list)
                           or any(not isinstance(v, str) for v in entry.get(k, []))
                           for k in ('ips', 'domains', 'processes'))):
                raise ValueError()
            group = validate_group(entry, policy=policy)
            if group['id'] in seen:
                raise ValueError()
            seen.add(group['id'])
            groups.append(group)
        build_temp_direct_payload(groups)
        return dict(version=1, updated_at=raw.get('updated_at', ''), groups=groups)
    except ValueError:
        raise BypassError('临时直连文件异常，已保留原文件。请修复后刷新。') from None


def state_revision(state):
    return hashlib.sha256(json.dumps(state, sort_keys=True).encode()).hexdigest()


def checked_state(local, revision):
    state = load_state(local)
    if revision != state_revision(state):
        raise RuntimeError('临时直连清单已变化，请刷新后重新打开编辑器。')
    return state


def save_state(state, local=LOCAL):
    path = state_path(local)
    path.parent.mkdir(parents=True, exist_ok=True)
    payload = copy.deepcopy(state)
    payload['version'] = 1
    payload['updated_at'] = _now().isoformat()
    temp = path.with_name(path.name + '.' + uuid.uuid4().hex + '.tmp')
    try:
        temp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding='utf-8')
        replace_file(temp, path)
    finally:
        temp.unlink(missing_ok=True)
    return payload


def deactivate_all(local=LOCAL):
    """Turn off all enabled switches while preserving saved custom groups (e.g. on restore)."""
    path = state_path(local)
    if not path.is_file():
        return False
    state = load_state(local)
    changed = False
    for group in state['groups']:
        if group['enabled']:
            group['enabled'] = False
            changed = True
    if changed:
        save_state(state, local)
    return changed


def build_temp_direct_payload(groups):
    """Compile enabled groups into the structured tempDirect payload for secure-main.js."""
    rules = []
    fake_ip_filter = []
    dns_policy_domains = []
    skip_sniff_domains = []
    active_groups = []
    for group in groups:
        if not group.get('enabled'):
            continue
        active_groups.append(group['id'])
        for cidr in group.get('ips', []):
            rules.append(f'IP-CIDR,{cidr},DIRECT,no-resolve')
        for domain in group.get('domains', []):
            if domain.startswith('+.'):
                host = domain[2:]
                rules.append(f'DOMAIN-SUFFIX,{host},DIRECT')
                fake_ip_filter.append(domain)
                dns_policy_domains.append('+.' + host)
                skip_sniff_domains.append('+.' + host)
            else:
                rules.append(f'DOMAIN,{domain},DIRECT')
                fake_ip_filter.append(domain)
                dns_policy_domains.append(domain)
                skip_sniff_domains.append(domain)
        for proc in group.get('processes', []):
            rules.append(f'PROCESS-NAME,{proc},DIRECT')
    rules = list(dict.fromkeys(rules))
    if len(rules) > MAX_ACTIVE_RULES:
        raise BypassError(f'同时启用的临时直连规则数超过上限（最多 {MAX_ACTIVE_RULES} 条）。')
    if not rules:
        return None
    return {
        'groups': active_groups,
        'rules': rules,
        'fakeIpFilter': list(dict.fromkeys(fake_ip_filter)),
        'dnsPolicyDomains': list(dict.fromkeys(dns_policy_domains)),
        'skipSniffDomains': list(dict.fromkeys(skip_sniff_domains)),
    }


def active_temp_direct(local=LOCAL):
    """Return the active tempDirect payload for client.build(), or None when nothing is active."""
    state = load_state(local)
    return build_temp_direct_payload(state['groups'])


def validate_temp_direct_rule(rule, *, policy=None):
    """Audit a single rule placed in the temporary direct section of Mihomo config."""
    require(isinstance(rule, str), 'Invalid temporary direct rule')
    parts = rule.split(',')
    require(len(parts) in (3, 4) and parts[2] == 'DIRECT', 'Temporary direct section only allows DIRECT rules')
    kind, target = parts[0], parts[1]
    pol = policy or _claude_policy()
    if kind == 'IP-CIDR':
        require(len(parts) == 4 and parts[3] == 'no-resolve', 'Temporary direct IP-CIDR must use no-resolve')
        try:
            normalize_ip_entry(target, policy=pol)
        except BypassError as exc:
            raise AssertionError(str(exc)) from None
    elif kind == 'DOMAIN':
        require(len(parts) == 3, 'Invalid temporary direct DOMAIN rule')
        try:
            norm = normalize_domain_entry(target, policy=pol)
            require(not norm.startswith('+.'), 'DOMAIN rule cannot carry suffix prefix')
        except BypassError as exc:
            raise AssertionError(str(exc)) from None
    elif kind == 'DOMAIN-SUFFIX':
        require(len(parts) == 3, 'Invalid temporary direct DOMAIN-SUFFIX rule')
        try:
            normalize_domain_entry('+.' + target, policy=pol)
        except BypassError as exc:
            raise AssertionError(str(exc)) from None
    elif kind == 'PROCESS-NAME':
        require(len(parts) == 3, 'Invalid temporary direct PROCESS-NAME rule')
        try:
            normalize_process_entry(target, policy=pol)
        except BypassError as exc:
            raise AssertionError(str(exc)) from None
    else:
        raise AssertionError('Unsupported rule type in temporary direct section: ' + kind)


def assert_live_rules(config_rules, live_rules, group):
    """Confirm Mihomo actually replaced the temporary section in the active profile."""
    start = config_rules.index('DOMAIN,challenges.cloudflare.com,' + group)
    end = config_rules.index('GEOSITE,geolocation-!cn,' + group)
    expected = []
    for rule in config_rules[start + 1:end]:
        parts = rule.split(',')
        if parts[2] == 'DIRECT':
            expected.append((parts[0].replace('-', '').lower(), parts[1].lower()))
    values = live_rules['rules']
    start = next((i for i, rule in enumerate(values)
                  if rule.get('payload') == 'challenges.cloudflare.com' and rule.get('proxy') == group), None)
    end = next((i for i, rule in enumerate(values)
                if rule.get('payload') == 'geolocation-!cn' and rule.get('proxy') == group), None)
    require(start is not None and end is not None and start < end, '内核未确认临时直连的规则区间。')
    actual = [(rule['type'].replace('-', '').lower(), rule['payload'].lower())
              for rule in values[start + 1:end] if rule.get('proxy') == 'DIRECT']
    require(actual == expected, '内核加载的临时直连规则与本次配置不一致。')


def summarize_state(local=LOCAL):
    state = load_state(local)
    active = [g for g in state['groups'] if g['enabled']]
    payload = build_temp_direct_payload(state['groups'])
    return {
        'version': state['version'],
        'revision': state_revision(state),
        'updated_at': state['updated_at'],
        'groups': state['groups'],
        'active_count': len(active),
        'active_names': [g['name'] for g in active],
        'active_rule_count': len(payload['rules']) if payload else 0,
        'has_active': bool(active),
    }


def _extract_targets(payload):
    ips, exact_domains, suffix_domains, processes = [], set(), set(), set()
    if not payload:
        return ips, exact_domains, suffix_domains, processes
    for rule in payload.get('rules', []):
        parts = rule.split(',')
        if len(parts) < 3:
            continue
        kind, val = parts[0], parts[1]
        if kind == 'IP-CIDR':
            try:
                ips.append(ipaddress.IPv4Network(val, strict=False))
            except ValueError:
                pass
        elif kind == 'DOMAIN':
            exact_domains.add(val.lower())
        elif kind == 'DOMAIN-SUFFIX':
            suffix_domains.add(val.lower())
        elif kind == 'PROCESS-NAME':
            processes.add(val.lower())
    return ips, exact_domains, suffix_domains, processes


def _connection_matches(conn, targets):
    ips, exact_domains, suffix_domains, processes = targets
    meta = conn.get('metadata') if isinstance(conn, dict) else None
    if not isinstance(meta, dict):
        return False
    proc = PureWindowsPath(str(meta.get('process') or meta.get('processPath') or '')).name.lower()
    if proc and proc in processes:
        return True
    host = str(meta.get('host') or '').lower().rstrip('.')
    if host:
        if host in exact_domains:
            return True
        if any(host == suffix or host.endswith('.' + suffix) for suffix in suffix_domains):
            return True
    dest_ip = str(meta.get('destinationIP') or '').strip()
    if dest_ip:
        try:
            addr = ipaddress.IPv4Address(dest_ip)
            if any(addr in net for net in ips):
                return True
        except ValueError:
            pass
    return False


def flush_matching_connections(root, old_payload, new_payload, *, api_fn=None):
    """Close only live Mihomo connections impacted by added/removed temporary bypass targets."""
    from client import api as default_api
    call_api = api_fn or default_api
    old_rules = set((old_payload or {}).get('rules', []))
    new_rules = set((new_payload or {}).get('rules', []))
    targets = _extract_targets({'rules': old_rules ^ new_rules})
    result = dict(closed=0, failed=0, complete=True, timed_out=False, unavailable=False)
    if not any(targets):
        return result
    deadline = time.monotonic() + 12
    try:
        snapshot = call_api(root, 'GET', '/connections', timeout=8.0)
        connections = snapshot.get('connections')
        if not isinstance(connections, list):
            raise ValueError()
    except Exception:
        return dict(result, complete=False, unavailable=True)
    for conn in connections:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return dict(result, complete=False, timed_out=True)
        if not isinstance(conn, dict) or not isinstance(conn.get('metadata'), dict) or not conn.get('id'):
            result['complete'] = False
            result['unavailable'] = True
            continue
        if not _connection_matches(conn, targets):
            continue
        try:
            call_api(root, 'DELETE', '/connections/' + conn['id'], timeout=min(5.0, remaining))
            result['closed'] += 1
        except Exception:
            result['complete'] = False
            result['failed'] += 1
    return result


def flush_windows_dns():
    """Flush Windows DNS client cache so stale Fake-IP entries are cleared immediately."""
    if os.name != 'nt':
        return False
    flags = getattr(subprocess, 'CREATE_NO_WINDOW', 0)
    try:
        result = subprocess.run(
            ['ipconfig', '/flushdns'],
            capture_output=True,
            timeout=5,
            creationflags=flags,
        )
        return result.returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False


def list_running_processes(local=LOCAL):
    """Read-only enumeration of currently running Windows .exe names safe for bypass selection."""
    state = load_state(local)
    known = {p.lower() for g in state['groups'] for p in g.get('processes', [])}
    _, _, protected_processes = _claude_policy()
    if os.name != 'nt':
        return []
    flags = getattr(subprocess, 'CREATE_NO_WINDOW', 0)
    try:
        result = subprocess.run(
            ['tasklist', '/FO', 'CSV', '/NH'],
            capture_output=True,
            text=True,
            encoding='mbcs',
            errors='ignore',
            timeout=5,
            creationflags=flags,
        )
        if result.returncode != 0:
            return []
    except (OSError, subprocess.SubprocessError):
        return []
    names = {}
    for line in result.stdout.splitlines():
        line = line.strip()
        if not line.startswith('"'):
            continue
        first = line.split('","', 1)[0].strip('"')
        if not PROCESS_RE.fullmatch(first):
            continue
        lower = first.lower()
        if lower in BLOCKED_PROCESSES or lower in protected_processes:
            continue
        names.setdefault(lower, first)

    def sort_key(item):
        lower, display = item
        highlighted = any(lower.startswith(prefix) for prefix in HIGHLIGHT_PROCESS_PREFIXES)
        return (0 if highlighted else 1, 0 if lower in known else 1, lower)

    return [
        {'name': display, 'configured': lower in known,
         'highlighted': any(lower.startswith(p) for p in HIGHLIGHT_PROCESS_PREFIXES)}
        for lower, display in sorted(names.items(), key=sort_key)
    ]


def _companion_contexts_for_bypass(root, profiles, plan, local=LOCAL):
    """Collect project-owned companion profiles using their already-embedded reviewed rule data."""
    import managed_chain
    from client import safe_file, parse_project_wrapper
    contexts = []
    registry = managed_chain.records(root, Path(local))
    for item in profiles.get('items', []):
        if item.get('uid') == plan['subscription_uid'] or item.get('type') not in ('remote', 'local'):
            continue
        record = registry.get(item['uid']) if item.get('type') == 'local' else None
        if item.get('type') == 'local' and (not record or record.get('legacy')):
            continue
        sid = (item.get('option') or {}).get('script')
        if not str(sid).startswith('PortableClaude'):
            continue
        script = next((s for s in profiles['items'] if s.get('uid') == sid and s.get('type') == 'script'), None)
        require(script is not None, 'Configured companion script missing')
        before = safe_file(root, 'profiles/' + script['file']).read_bytes()
        _, _, previous, node = parse_project_wrapper(before.decode('utf-8-sig'))
        if record:
            require(node == record['node'], 'Managed chain script node changed')
            managed_chain.check_source(root, record)
        contexts.append({
            'item': item,
            'record': record,
            'node': node,
            'script_file': script['file'],
            'script_before': before,
            'previous': previous,
        })
    return contexts


def _extract_rule_data(previous):
    from update import assert_reviewed_policy

    assert_reviewed_policy(previous)
    return {
        'domains': list(previous['domains']),
        'ips': list(previous['ips']),
        'privateDomains': list(previous['privateDomains']),
        'lanCidrs': list(previous.get('lanSourceCidrs', previous['lanCidrs'])),
        'ruleSources': copy.deepcopy(previous.get('ruleSources', {})),
    }


def cleanup_result(root, old_payload, new_payload):
    cleanup = flush_matching_connections(root, old_payload, new_payload)
    return dict(cleanup=cleanup, closed_connections=cleanup['closed'], dns_flushed=flush_windows_dns())


def apply_state_to_live(new_state, *, revision, local=LOCAL):
    """Validate, persist, rebuild with Mihomo -t check, hot-reload via pipe, and flush caches."""
    from operation_lock import operation_lock

    with operation_lock(local):
        current = checked_state(local, revision)
        if new_state is None:
            new_state = current
            for group in current['groups']:
                group['enabled'] = False
        return _apply_locked(new_state, local, revision)


def _apply_locked(new_state, local, revision):
    import client as c
    import update as u
    import chain_profile
    import managed_chain
    from safe_yaml import dumps as yaml_dumps

    pol = _claude_policy()
    groups = [validate_group(g, policy=pol) for g in new_state['groups']]
    if len(groups) > MAX_GROUPS:
        raise BypassError(f'最多保存 {MAX_GROUPS} 个直连分组。')
    ids = [g['id'] for g in groups]
    if len(set(ids)) != len(ids):
        raise BypassError('存在重复的分组标识。')
    new_payload = build_temp_direct_payload(groups)
    clean_state = {
        'version': 1,
        'updated_at': _now().isoformat(),
        'groups': groups,
    }

    plan_path = Path(local) / 'plan.json'
    if not plan_path.is_file():
        save_state(clean_state, local)
        return {
            'success': True,
            'reloaded': False,
            'applied_to_clash': False,
            'closed_connections': 0,
            'dns_flushed': False,
            'note': '已保存临时直连清单；当前尚未完成网络配置，配置后将自动生效。',
            'state': summarize_state(local),
        }
    plan = json.loads(plan_path.read_text(encoding='utf-8-sig'))
    root = c.root_path(plan['root'])
    profiles = c.load(root / 'profiles.yaml')
    selected = next((x for x in profiles.get('items', []) if x.get('uid') == plan['subscription_uid']), None)
    if selected is None or (selected.get('option') or {}).get('script') != plan['script_uid']:
        raise BypassError('Clash 订阅关联已变化，请先在「一键配置」重新配置后再调整临时直连。')
    entry = next((x for x in profiles.get('items', []) if x.get('uid') == plan['script_uid']), None)
    require(entry is not None and entry.get('file') == plan['script_file'], '配置脚本已移除或关联文件已改变；请重新配置。')

    inputs = u.update_inputs(root, profiles, selected)
    script_path = c.safe_file(root, 'profiles/' + plan['script_file'])
    old_script = script_path.read_text(encoding='utf-8')
    old_runtime = (root / 'clash-verge.yaml').read_bytes()
    _, _, previous, wrapped_node = c.parse_project_wrapper(old_script)
    require(wrapped_node == plan['node'], 'Project script node changed; reconfiguration required')
    old_payload = previous.get('tempDirect')

    rule_data = _extract_rule_data(previous)
    sources_path = Path(local) / 'sources.json'
    metadata = (
        json.loads(sources_path.read_text(encoding='utf-8-sig'))
        if sources_path.is_file()
        else rule_data['ruleSources']
    )

    record = None
    managed = None
    if plan.get('chain'):
        record = managed_chain.registered(root, profiles, plan['subscription_uid'], Path(local))
        require(record is not None, 'Managed chain registration missing')
        managed_chain.check_source(root, record)

    item = c.select(root, plan['node'], plan['subscription_uid'], profiles)
    if record:
        original = managed_chain.source(root, profiles, record)
        wrapper, text, candidate, _ = c.build(
            root, item, plan['node'], rule_data, original=original, temp_direct=new_payload,
        )
        source_text = yaml_dumps(original, allow_unicode=True, sort_keys=False)
        managed = {
            'record': managed_chain.refreshed(record, source_text, root, profiles),
            'text': source_text,
            'before': c.safe_file(root, 'profiles/' + record['file']).read_bytes(),
        }
    else:
        wrapper, text, candidate, _ = c.build(
            root, item, plan['node'], rule_data, temp_direct=new_payload,
        )

    chain = None if record else chain_profile.prepare_update(Path(local), root, profiles, plan, candidate)
    if chain:
        chain_profile.validate_native(chain['config'], c.actual_core(), root, Path(local) / 'chain-validation')

    companion_ctxs = _companion_contexts_for_bypass(root, profiles, plan, local)
    companions = []
    for ctx in companion_ctxs:
        comp_item = ctx['item']
        comp_rec = ctx['record']
        comp_data = _extract_rule_data(ctx['previous'])
        if comp_rec:
            comp_orig = managed_chain.source(root, profiles, comp_rec)
            comp_wrap, comp_text, _, _ = c.build(
                root, comp_item, ctx['node'], comp_data, original=comp_orig, temp_direct=new_payload,
            )
        else:
            c.select(root, ctx['node'], comp_item['uid'], profiles)
            comp_wrap, comp_text, _, _ = c.build(
                root, comp_item, ctx['node'], comp_data, temp_direct=new_payload,
            )
        comp_entry = {
            'uid': comp_item['uid'],
            'node': ctx['node'],
            'script_file': ctx['script_file'],
            'script': comp_wrap,
            'runtime': comp_text,
            'before': {ctx['script_file']: ctx['script_before']},
        }
        if comp_rec:
            comp_src = yaml_dumps(comp_orig, allow_unicode=True, sort_keys=False)
            comp_entry.update(
                source_file=comp_rec['file'],
                source=comp_src,
                record=managed_chain.refreshed(comp_rec, comp_src, root, profiles),
            )
            comp_entry['before'][comp_rec['file']] = c.safe_file(root, 'profiles/' + comp_rec['file']).read_bytes()
        companions.append(comp_entry)

    c.assert_preparation_inputs(root, inputs)
    require(
        c.load(root / 'profiles.yaml') == profiles
        and script_path.read_text(encoding='utf-8') == old_script
        and (root / 'clash-verge.yaml').read_bytes() == old_runtime,
        'Client configuration changed during update',
    )

    checked_state(local, revision)
    active = u.publish(plan, profiles, wrapper, text, metadata, chain, managed, companions,
                       direct_state=clean_state)
    result = dict(success=True, reloaded=active, applied_to_clash=True,
                  closed_connections=0, dns_flushed=False, state=summarize_state(local))
    if active:
        result.update(cleanup_result(root, old_payload, new_payload))
        if not result['cleanup']['complete'] or not result['dns_flushed']:
            result['_retry'] = ((root, None, None) if result['cleanup']['complete']
                                else (root, old_payload, new_payload))
    else:
        result['note'] = '已更新项目配置脚本，切换回本项目订阅后生效。'
    return result
