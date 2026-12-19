"""On-demand local inventory and exact, expiring cleanup previews."""
from collections import defaultdict
import datetime
import hashlib
import json
import math
import os
from pathlib import Path
import re
import secrets
import stat
import time

DAYS = (7, 30, 90, 180)
CATEGORIES = {
    'performance': '性能记录', 'jobs': '任务记录与日志', 'packages': '便携安装包',
    'snapshots': '快照与原始基线', 'recovery': '规则事务与恢复记录',
    'browser': '浏览器资料', 'other': '其他本地文件',
}
CLEANABLE = ('performance', 'jobs', 'packages')
ID = r'[a-f0-9]{32}'
PERF = re.compile(rf'performance/({ID})\.[0-9]+(\.steps)?\.jsonl')
LOG = re.compile(rf'gui/jobs/({ID})/(?:console|elevated)\.log')
PACKAGE = re.compile(rf'packages/({ID})/(clash-claude-network-\d+\.\d+\.\d+-windows\.zip)')
TERMINAL = ('success', 'failed', 'cancelled', 'interrupted', 'unverified')
ACTIONS = {'apply': '一键配置', 'supplement': '补充配置', 'restore': '恢复', 'snapshot': '快照',
           'update': '规则更新', 'reconfigure': '恢复并重新配置', 'audit': '网络验收',
           'discover': '订阅读取', 'other': '独立操作', 'drill-recover': '演练恢复'}
STAGES = {
    'client.discover': '读取订阅', 'client.select': '选择节点', 'client.core_discovery': '查找内核',
    'client.prepare': '准备配置', 'client.publish': '发布配置', 'config.build': '生成候选',
    'config.enhancement': '执行增强脚本', 'config.core_validation': '内核校验',
    'snapshot.backup': '快照备份', 'snapshot.seal': '快照封存', 'rules.prefetch': '预取规则',
    'rules.prepare': '准备规则', 'rules.publish': '发布规则', 'rules.update': '规则更新',
}
for phase, title in [('download', '下载'), ('parse', '解析')]:
    for source, label in [('domains', '国内域名'), ('ips', '国内 IP'),
                          ('privatedomains', '私有域名'), ('lancidrs', '局域网')]:
        STAGES[f'rules.{phase}.{source}'] = title + label


def _linked(info):
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def _category(name):
    first = name.partition('/')[0]
    if first in ('performance', 'packages', 'snapshots'):
        return first
    if name.startswith('gui/jobs/'):
        return 'jobs'
    if first == 'baseline':
        return 'snapshots'
    if first in ('rule-updates', 'reconfigure-runs', 'tun-drills', 'verification-runs', 'rule-preparations'):
        return 'recovery'
    if first == 'browser' or name.startswith('gui/browser-profile/'):
        return 'browser'
    return 'other'


def _walk(local, category=None):
    if _linked(local.lstat()) or local.absolute() != local.resolve(strict=True):
        raise ValueError('本地数据目录为链接，无法安全扫描。')
    root = local.resolve(strict=True)
    stack = [root]
    skipped = 0
    files = {}
    while stack:
        folder = stack.pop()
        try:
            if _linked(folder.lstat()) or folder.resolve(strict=True) != folder:
                skipped += 1
                continue
            with os.scandir(folder) as entries:
                for entry in entries:
                    try:
                        if category and folder == root and entry.name != ('gui' if category == 'jobs' else category):
                            continue
                        if category == 'jobs' and folder == root / 'gui' and entry.name != 'jobs':
                            continue
                        info = Path(entry.path).lstat()
                        if _linked(info):
                            skipped += 1
                        elif stat.S_ISDIR(info.st_mode):
                            stack.append(Path(entry.path))
                        elif stat.S_ISREG(info.st_mode) and info.st_nlink == 1:
                            files[Path(entry.path).relative_to(root).as_posix()] = info
                        else:
                            skipped += 1
                    except OSError:
                        skipped += 1
        except OSError:
            skipped += 1
    return files, skipped


def _safe(root, name):
    path = root / name
    if not path.is_relative_to(root) or '..' in path.parts or _linked(root.lstat()):
        raise ValueError('文件路径已改变。')
    parent = root
    for part in path.relative_to(root).parts:
        parent = parent / part
        info = parent.lstat()
        if _linked(info):
            raise ValueError('文件包含链接。')
    if path.resolve(strict=True) != path or not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise ValueError('文件类型已改变。')
    return path


def _performance(root, files):
    # Bound the work independently from the number of retained records.
    recent = sorted((name for name in files if PERF.fullmatch(name)),
                    key=lambda n: files[n].st_mtime_ns, reverse=True)
    groups = defaultdict(list)
    operations = set()
    invalid = samples = 0
    limited = len(recent) > 500
    for name in recent[:500]:
        run, steps = PERF.fullmatch(name).groups()
        if samples + invalid >= 20000:
            limited = True
            break
        try:
            with _safe(root, name).open('rb') as stream:
                data = stream.read(512 * 1024 + 1)
            if len(data) > 512 * 1024:
                invalid += 1
                continue
        except (OSError, ValueError):
            invalid += 1
            continue
        for line in data.splitlines():
            if samples + invalid >= 20000:
                limited = True
                break
            try:
                row = json.loads(line)
                if not isinstance(row, dict) or set(row) != {'action','stage','elapsed_ms','status'}:
                    raise ValueError()
                action, stage = row['action'], row['stage']
                elapsed, status = row['elapsed_ms'], row['status']
                if steps and re.fullmatch(r'step\.[1-9]\d{0,2}', stage):
                    title = '步骤 ' + stage[5:]
                elif not steps and stage in STAGES:
                    title = STAGES[stage]
                else:
                    raise ValueError()
                if (action not in ACTIONS or status not in ('passed', 'failed', 'cancelled')
                        or type(elapsed) not in (int, float) or not 0 <= elapsed <= 1e12):
                    raise ValueError()
            except (ValueError, KeyError, TypeError, RecursionError):
                invalid += 1
                continue
            operations.add(run)
            samples += 1
            groups[ACTIONS[action], title].append((elapsed, status))
    rows = []
    for (action, title), values in groups.items():
        times = sorted(value for value, _ in values)
        rows.append(dict(action=action, stage=title, count=len(times),
                         failed=sum(status == 'failed' for _, status in values),
                         cancelled=sum(status == 'cancelled' for _, status in values),
                         mean=round(sum(times) / len(times), 2), p95=times[math.ceil(len(times)*.95)-1]))
    rows.sort(key=lambda r: (-r['mean'], r['action'], r['stage']))
    return dict(samples=samples, operations=len(operations), invalid=invalid, limited=limited, rows=rows)


def inspect(local):
    local = Path(local)
    files, skipped = _walk(local)
    buckets = {k: dict(key=k, label=v, count=0, size=0, cleanable=k in CLEANABLE)
               for k, v in CATEGORIES.items()}
    for name, info in files.items():
        bucket = buckets[_category(name)]
        bucket['count'] += 1
        bucket['size'] += info.st_size
    return dict(total=sum(r['size'] for r in buckets.values()), categories=list(buckets.values()),
                skipped=skipped, performance=_performance(local.resolve(), files))


def _record(root, name):
    with _safe(root, name).open('rb') as stream:
        data = stream.read(65537)
    if len(data) > 65536:
        raise ValueError()
    row = json.loads(data.decode('utf-8-sig'))
    if not isinstance(row, dict):
        raise ValueError()
    return row


def _fingerprint(root, name):
    path = _safe(root, name)
    before = path.stat()
    with path.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    after = _safe(root, name).stat()
    if not os.path.samestat(before, after) or before.st_mtime_ns != after.st_mtime_ns:
        raise ValueError('文件变化，请重新预览。')
    return (name, after.st_size, after.st_mtime_ns, after.st_dev, after.st_ino, digest)


def _candidates(local, category, cutoff, packages):
    if category not in CLEANABLE:
        raise ValueError('不支持清理此类别。')
    files, skipped = _walk(local, category)
    root = local.resolve()
    candidates = []
    pattern = {'performance': PERF, 'jobs': LOG, 'packages': PACKAGE}[category]
    for name in sorted(files, key=lambda n: (files[n].st_mtime_ns, n)):
        match = pattern.fullmatch(name)
        if not match or files[name].st_mtime >= cutoff:
            continue
        group = [name]
        try:
            if category == 'performance':
                stats = _performance(root, {name: files[name]})
                if not stats['samples'] or stats['invalid'] or stats['limited']:
                    continue
            elif category == 'jobs':
                status_path = name.rsplit('/', 1)[0] + '/status.json'
                if status_path not in files or files[status_path].st_mtime >= cutoff:
                    continue
                status = _record(root, status_path)
                if status.get('state') not in TERMINAL:
                    continue
                if datetime.datetime.fromisoformat(status['finished']).timestamp() >= cutoff:
                    continue
            elif category == 'packages':
                token, filename = match.groups()
                if token in packages:
                    continue
                record = f'packages/{token}/result.json'
                group.extend([name + '.sha256', record])
                if any(part not in files or files[part].st_mtime >= cutoff for part in group):
                    continue
                result = _record(root, record)
                if result.get('id') != token or result.get('filename') != filename:
                    continue
                with _safe(root, name + '.sha256').open('rb') as stream:
                    if files[name + '.sha256'].st_size > 512 or stream.read(512).decode('ascii').strip() != result['sha256'] + '  ' + filename:
                        continue
            fingerprints = [_fingerprint(root, part) for part in group]
            if any(fp[2] / 1e9 >= cutoff for fp in fingerprints):
                continue
            if category == 'packages' and result.get('sha256') != fingerprints[0][-1]:
                continue
            candidates.extend(fingerprints)
        except (OSError, ValueError, KeyError, TypeError, OverflowError, RecursionError):
            skipped += 1
        if len(candidates) >= 198:
            break
    return candidates, skipped


class Maintenance:
    """Session-only previews; the client can never supply file names for deletion."""
    def __init__(self, local):
        self.local = Path(local)
        self.pending = None

    def preview(self, category, days, packages):
        self.pending = None
        if type(days) is not int or days not in DAYS:
            raise ValueError('请选择有效的保留天数。')
        cutoff = time.time() - days * 86400
        files, skipped = _candidates(self.local, category, cutoff, packages)
        token = secrets.token_hex(16)
        if files:
            self.pending = (token, time.monotonic() + 300, category, cutoff, files)
        return dict(token=token if files else '', skipped=skipped, size=sum(f[1] for f in files),
                    files=[dict(name=f[0], size=f[1]) for f in files], limited=len(files) >= 198)

    def clean(self, token, packages):
        pending, self.pending = self.pending, None
        if not pending or token != pending[0] or time.monotonic() > pending[1]:
            raise ValueError('预览已过期或已使用，请重新扫描。')
        _, _, category, cutoff, expected = pending
        files, _ = _candidates(self.local, category, cutoff, packages)
        if files != expected:
            raise ValueError('候选文件已变化，未清理。请重新预览。')
        root = self.local.resolve()
        count = size = 0
        for fp in files:
            name = fp[0]
            try:
                if _fingerprint(root, name) != fp:
                    break
                _safe(root, name).unlink()
            except (OSError, ValueError):
                break
            count += 1
            size += fp[1]
        return dict(count=count, size=size, incomplete=count != len(files))
