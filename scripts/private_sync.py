"""Windows-only direct groups. Secrets pass through anonymous pipes, never argv."""
import json
import ctypes
import hashlib
import uuid
from atomic_files import replace_file
from pathlib import Path
import subprocess
import threading

import direct_bypass as bypass

FILE = 'windows-private-config.enc'
NODE = Path(__file__).resolve().parents[1] / '.runtime' / 'node' / 'node.exe'
LIMIT = 2_000_000
_slot = threading.BoundedSemaphore(1)


class SyncError(ValueError):
    pass


class _Blob(ctypes.Structure):
    _fields_ = [('size', ctypes.c_uint32), ('data', ctypes.c_void_p)]


def _dpapi(data, context, *, decrypt=False):
    # User-scoped DPAPI, no prompts. Bind each blob to its purpose and Gist.
    crypt = ctypes.WinDLL('crypt32', use_last_error=True)
    convert = crypt.CryptUnprotectData if decrypt else crypt.CryptProtectData
    pointer = ctypes.POINTER(_Blob)
    convert.argtypes = [pointer, ctypes.c_void_p, pointer, ctypes.c_void_p, ctypes.c_void_p,
                        ctypes.c_uint32, pointer]
    free = ctypes.WinDLL('kernel32').LocalFree
    free.argtypes = [ctypes.c_void_p]
    free.restype = ctypes.c_void_p
    buf = ctypes.create_string_buffer(data)
    salt = ctypes.create_string_buffer(context)
    source = _Blob(len(data), ctypes.addressof(buf))
    entropy = _Blob(len(context), ctypes.addressof(salt))
    out = _Blob()
    try:
        if not convert(ctypes.byref(source), None, ctypes.byref(entropy), None, None, 1, ctypes.byref(out)):
            raise OSError('Windows protection unavailable')
        return ctypes.string_at(out.data, out.size)
    finally:
        ctypes.memset(buf, 0, len(data))
        if out.data:
            ctypes.memset(out.data, 0, out.size)
            free(out.data)


def vault(local, url, scope='import'):
    key = hashlib.sha256(('ccn-v1|' + scope + '|' + url.casefold()).encode()).hexdigest()
    return Path(local) / 'sync-credentials' / (key + '.dpapi')


def remember(path, password, **choices):
    temp = path.with_suffix('.' + uuid.uuid4().hex + '.tmp')
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        raw = json.dumps(dict(choices, password=password)).encode()
        temp.write_bytes(_dpapi(raw, path.stem.encode()))
        replace_file(temp, path)
        return True
    except OSError:
        return False
    finally:
        temp.unlink(missing_ok=True)


def recall(path):
    try:
        data = json.loads(_dpapi(path.read_bytes(), path.stem.encode(), decrypt=True))
        if isinstance(data, dict) and isinstance(data.get('password'), str):
            return data
    except (OSError, ValueError):
        pass
    raise SyncError('当前 Windows 用户无法读取已保存的密码，请重新输入。')


def _run(action, password, data):
    if not isinstance(password, str) or not 12 <= len(password.strip()) <= 256 or len(password) > 256:
        raise SyncError('请使用 12 至 256 个字符的独立同步密码。')
    if not _slot.acquire(blocking=False):
        raise SyncError('正在处理另一份私人配置，请稍后重试。')
    try:
        request = json.dumps([action, password, data], ensure_ascii=False).encode()
        result = subprocess.run([str(NODE), str(Path(__file__).with_name('private_sync.js'))],
                                input=request, capture_output=True, timeout=20,
                                creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        if result.returncode or not result.stdout or len(result.stdout) > LIMIT:
            raise SyncError('同步密码不正确或私人配置已损坏。' if action == 'open'
                            else '私人配置加密失败或文件过大，未上传。')
        return result.stdout
    except (OSError, subprocess.SubprocessError, UnicodeError):
        raise SyncError('无法处理私人配置，请检查软件自带的 Node 运行环境和密码。') from None
    finally:
        _slot.release()


def seal(local, password, revision):
    state = bypass.load_state(local)
    if revision != bypass.state_revision(state):
        raise SyncError('临时直连分组已变化，请刷新页面后重新同步。')
    if not state['groups']:
        raise SyncError('当前没有可同步的临时直连分组。')
    return _run('seal', password, {'version': 1, 'groups': state['groups']}).decode('ascii')


def preview(local, raw, password, switches):
    if type(switches) is not bool or not raw or len(raw) > LIMIT or not raw.isascii():
        raise SyncError('私人配置格式或大小异常。')
    try:
        remote = bypass.decode_state(_run('open', password, raw.decode('ascii').strip()))
    except (bypass.BypassError, RecursionError):
        raise SyncError('私人配置未通过直连规则校验，未导入。') from None
    current = bypass.load_state(local)
    groups = {g['id']: g for g in current['groups']}
    replaced = 0
    for group in remote['groups']:
        old = groups.get(group['id'])
        if old:
            replaced += 1
        if not switches:
            group['enabled'] = old['enabled'] if old else False
        groups[group['id']] = group
    if not remote['groups'] or len(groups) > bypass.MAX_GROUPS:
        raise SyncError('私人配置为空或合并后分组过多。')
    merged = list(groups.values())
    bypass.build_temp_direct_payload(merged)
    return {'revision': bypass.state_revision(current), 'groups': merged}, {
        'added': len(remote['groups']) - replaced, 'updated': replaced,
        'enabled': sum(g['enabled'] for g in merged), 'switches': switches,
        'names': [g['name'] for g in remote['groups']]}


def checked(local, pending):
    bypass.checked_state(local, pending['revision'])
    data = {'version': 1, 'groups': pending['groups']}
    return bypass.decode_state(json.dumps(data).encode())
