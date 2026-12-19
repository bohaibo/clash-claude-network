import { icon } from '../icons.js';
import * as ui from '../ui.js';

let saving = false;
let notice = '';
let noticeTone = 'ok';
let errorMessage = '';
let editor = null; // null | { mode: 'create' | 'edit', group: {...}, enableOnCreate: boolean }
let runningProcesses = null;
let loadingProcesses = false;
let processFilter = '';

function operationsBlocked(ctx) {
  return saving || ctx.busy || !ctx.state?.direct_bypass?.revision
    || Boolean(ctx.state.operation?.pending_rule_update)
    || Boolean(ctx.state.operation?.pending_tun?.length)
    || Boolean(ctx.state.operation?.settings_pending?.length);
}

function bypassState(ctx) {
  return ctx.state?.direct_bypass || { groups: [], active_count: 0, active_names: [], active_rule_count: 0, has_active: false };
}

function parseLines(text) {
  return String(text || '')
    .split(/[\r\n,;]+/)
    .map((item) => item.trim())
    .filter(Boolean);
}

function cloneGroups(groups) {
  return (groups || []).map((g) => ({
    ...g,
    ips: [...(g.ips || [])],
    domains: [...(g.domains || [])],
    processes: [...(g.processes || [])],
  }));
}

function rerender(ctx) {
  const host = document.getElementById('bypass-page');
  if (host) host.replaceWith(render(ctx));
}

async function submitBypass(ctx, payload, successFallback) {
  if (operationsBlocked(ctx)) return false;
  saving = true;
  errorMessage = '';
  notice = '';
  rerender(ctx);
  try {
    const retry = payload.action === 'retry_cleanup';
    const result = await ctx.api.post('/api/direct-bypass',
      { revision: bypassState(ctx).revision, ...payload }, { timeout: retry ? 30000 : 180000 });
    if (result.state) ctx.acceptState('direct_bypass', result.state);
    const parts = [];
    if (result.reloaded) parts.push('直连规则已重载');
    if (result.cleanup) {
      const c = result.cleanup;
      parts.push('已清理 ' + c.closed + ' 条旧连接');
      if (c.failed) parts.push(c.failed + ' 条清理失败');
      if (c.unavailable) parts.push('无法确认完整连接列表');
      if (c.timed_out) parts.push('清理超时');
      parts.push(result.dns_flushed ? '系统 DNS 缓存已刷新' : '系统 DNS 缓存刷新未确认');
    }
    notice = parts.length ? parts.join('，') + '。' : result.note || successFallback;
    noticeTone = result.state?.cleanup_pending || (!retry && !result.reloaded) ? 'warn' : 'ok';
    ui.toast(noticeTone === 'warn' ? notice : successFallback, noticeTone);
    ctx.refresh?.(true);
    return true;
  } catch (error) {
    errorMessage = error.message || '临时直连保存或应用失败。';
    return false;
  } finally {
    saving = false;
    rerender(ctx);
  }
}

async function toggleGroup(ctx, groupId, enabled) {
  const state = bypassState(ctx);
  const groups = cloneGroups(state.groups);
  const target = groups.find((g) => g.id === groupId);
  if (!target) return;
  target.enabled = Boolean(enabled);
  const label = target.name + (enabled ? ' 已开启直连' : ' 已关闭直连');
  await submitBypass(ctx, { action: 'apply', groups }, label);
}

async function disableAll(ctx) {
  await submitBypass(ctx, { action: 'disable_all' }, '已关闭全部临时直连');
}

async function deleteGroup(ctx, group) {
  const revision = bypassState(ctx).revision;
  const ok = await ctx.confirm({
    title: '删除直连分组？',
    description: '确认删除「' + group.name + '」？若该分组当前已开启，删除后将立即收回其直连规则。',
    confirmText: '删除分组',
    danger: true,
  });
  if (!ok) return;
  const groups = cloneGroups(bypassState(ctx).groups).filter((g) => g.id !== group.id);
  await submitBypass(ctx, { action: 'apply', groups, revision }, '已删除分组「' + group.name + '」');
}

function openCreateEditor(ctx) {
  errorMessage = '';
  editor = {
    revision: bypassState(ctx).revision,
    mode: 'create',
    enableOnCreate: true,
    group: {
      id: '',
      name: '',
      enabled: true,
      ipsText: '',
      domainsText: '',
      processesText: '',
      note: '',
    },
  };
  processFilter = '';
  rerender(ctx);
}

function openEditEditor(ctx, group) {
  errorMessage = '';
  editor = {
    revision: bypassState(ctx).revision,
    mode: 'edit',
    enableOnCreate: Boolean(group.enabled),
    group: {
      id: group.id,
      name: group.name,
      enabled: Boolean(group.enabled),
      ipsText: (group.ips || []).join('\n'),
      domainsText: (group.domains || []).join('\n'),
      processesText: (group.processes || []).join('\n'),
      note: group.note || '',
    },
  };
  processFilter = '';
  rerender(ctx);
}

async function loadRunningProcesses(ctx) {
  if (loadingProcesses) return;
  loadingProcesses = true;
  rerender(ctx);
  try {
    const result = await ctx.api.getRunningProcesses();
    runningProcesses = Array.isArray(result?.processes) ? result.processes : [];
  } catch (error) {
    ui.toast(error.message || '无法读取当前运行进程列表。', 'warn');
  } finally {
    loadingProcesses = false;
    rerender(ctx);
  }
}

async function saveEditor(ctx) {
  if (!editor || operationsBlocked(ctx)) return;
  const draft = editor.group;
  const name = draft.name.trim();
  const ips = parseLines(draft.ipsText);
  const domains = parseLines(draft.domainsText);
  const processes = parseLines(draft.processesText);
  if (!name) {
    errorMessage = '请填写分组名称。';
    rerender(ctx);
    return;
  }
  if (!ips.length && !domains.length && !processes.length) {
    errorMessage = '至少填写一条 IP / 网段、域名或程序进程名。';
    rerender(ctx);
    return;
  }
  const groups = cloneGroups(bypassState(ctx).groups);
  const nextGroup = {
    id: draft.id || '',
    name,
    enabled: editor.mode === 'create' ? Boolean(editor.enableOnCreate) : Boolean(draft.enabled),
    ips,
    domains,
    processes,
    note: draft.note.trim(),
  };
  if (editor.mode === 'edit') {
    const index = groups.findIndex((g) => g.id === draft.id);
    if (index >= 0) groups[index] = nextGroup;
    else groups.push(nextGroup);
  } else {
    groups.push(nextGroup);
  }
  const ok = await submitBypass(ctx, { action: 'apply', groups, revision: editor.revision },
    editor.mode === 'create' ? '已保存分组「' + name + '」' : '已更新分组「' + name + '」');
  if (ok) {
    editor = null;
    rerender(ctx);
  }
}

function summaryCard(ctx) {
  const state = bypassState(ctx);
  const blocked = operationsBlocked(ctx);
  if (!state.revision) {
    return ui.card({ title: '临时直连状态未知', actions: [
      ui.button('打开 .local', { variant: 'secondary', onClick: async () => {
        try { await ctx.api.post('/api/reveal'); } catch (error) { ui.toast(error.message, 'bad'); }
      } }),
    ] }, ui.note(state.error || '未取得清单，请刷新状态。', 'bad'));
  }
  const activeCount = state.active_count || 0;
  const ruleCount = state.active_rule_count || 0;
  return ui.card({
    title: '当前放行状态',
    subtitle: '开关显示本机保存的设置，实际生效情况取决于当前订阅和内核。完全不改动 Windows 严格防火墙，无需管理员权限或重启 Clash Verge。',
    actions: [
      activeCount > 0
        ? ui.badge('已开启 ' + activeCount + ' 组 · ' + ruleCount + ' 条规则', 'warn')
        : ui.badge('全部关闭', 'ok'),
      activeCount > 0
        ? ui.button('一键全部关闭', { variant: 'secondary', size: 'small', disabled: blocked, onClick: () => disableAll(ctx) })
        : null,
    ],
  },
  state.cleanup_pending ? ui.note('上次连接清理或 DNS 刷新未确认，旧连接可能仍在使用原路由。请在再次修改前重试。', 'warn') : null,
  state.cleanup_pending ? ui.button('重试清理', { disabled: blocked, onClick: () =>
    submitBypass(ctx, { action: 'retry_cleanup' }, '清理完成') }) : null,
  !ctx.state.configured
    ? ui.note('当前未运行本项目网络配置。你仍可预先管理分组，完成「一键配置」后已开启的分组会自动生效。', 'info')
    : null,
  activeCount > 0
    ? ui.note('已开启的分组：' + (state.active_names || []).join('、') + '。保护规则和 IPv6 阻断始终优先。手机配置不含这些分组。可在「多设备同步与导出」单独加密同步到其他 Windows 电脑。', 'warn')
    : ui.el('p', { class: 'muted small', text: '本机清单没有开启的分组。' }),
  saving ? ui.el('p', { class: 'muted small', role: 'status', text: '正在校验并热重载 Clash 配置…' }) : null,
  errorMessage ? ui.note(errorMessage, 'bad') : null,
  notice ? ui.note(notice, noticeTone) : null);
}

function tagRow(label, items) {
  if (!items || !items.length) return null;
  return ui.el('div', { class: 'bypass-tag-row' },
    ui.el('span', { class: 'bypass-tag-label', text: label }),
    ui.el('div', { class: 'bypass-tags' }, items.map((item) => ui.pill(item, 'neutral'))));
}

function groupCard(ctx, group) {
  const blocked = operationsBlocked(ctx);
  const enabled = Boolean(group.enabled);
  const switchBtn = ui.button(enabled ? '关闭直连' : '开启直连', {
    variant: enabled ? 'secondary' : 'ink',
    size: 'small',
    disabled: blocked,
    onClick: () => toggleGroup(ctx, group.id, !enabled),
  });
  return ui.el('article', { class: 'bypass-item' + (enabled ? ' is-active' : '') },
    ui.el('div', { class: 'bypass-item-head' },
      ui.el('div', { class: 'bypass-item-title' },
        ui.el('strong', { text: group.name }),
        enabled ? ui.badge('已开启直连', 'warn') : ui.badge('已关闭', 'neutral')),
      ui.el('div', { class: 'bypass-item-actions' },
        switchBtn,
        ui.button('编辑', { variant: 'ghost', size: 'small', disabled: blocked, onClick: () => openEditEditor(ctx, group) }),
          ui.button('删除', { variant: 'ghost', size: 'small', disabled: blocked, onClick: () => deleteGroup(ctx, group) }))),
    group.note ? ui.el('p', { class: 'muted small bypass-note', text: group.note }) : null,
    ui.el('div', { class: 'bypass-tag-rows' },
      tagRow('IP / 网段', group.ips),
      tagRow('域名（跳 Fake-IP + 国内 DNS）', group.domains),
      tagRow('进程直连', group.processes)));
}

function groupsCard(ctx) {
  const groups = bypassState(ctx).groups || [];
  return ui.card({
    title: '直连分组列表',
    subtitle: '在本机自定义 IP、域名与程序进程；可同时开启多组。',
    actions: ui.button('新建自定义分组', {
      variant: 'secondary', size: 'small', icon: 'plus',
      disabled: operationsBlocked(ctx),
      onClick: () => openCreateEditor(ctx),
    }),
  },
  groups.length
    ? ui.el('div', { class: 'bypass-list' }, groups.map((group) => groupCard(ctx, group)))
    : ui.empty('还没有直连分组', '点击右上角「新建自定义分组」添加需要临时放行的 IP、域名或程序。'));
}

function editorCard(ctx) {
  if (!editor) return null;
  const draft = editor.group;
  const blocked = operationsBlocked(ctx);
  const existingProcs = new Set(parseLines(draft.processesText).map((p) => p.toLowerCase()));
  const filteredProcs = (runningProcesses || []).filter((item) =>
    !processFilter.trim() || item.name.toLowerCase().includes(processFilter.trim().toLowerCase()));

  const nameInput = ui.input(draft.name, {
    placeholder: '例如：我的饥荒服务器 / 公司跳板机',
    disabled: blocked,
    oninput: (e) => { draft.name = e.target.value; },
  });
  const ipsArea = ui.el('textarea', {
    class: 'input bypass-textarea',
    rows: 3,
    placeholder: '每行一条 IPv4 或网段，例如：\n103.91.208.133\n203.0.113.0/24',
    disabled: blocked,
    oninput: (e) => { draft.ipsText = e.target.value; },
  });
  ipsArea.value = draft.ipsText;

  const domainsArea = ui.el('textarea', {
    class: 'input bypass-textarea',
    rows: 3,
    placeholder: '每行一条域名：精确域名写 example.com，包含子域写 +.example.com 或 *.example.com\n自动联动跳过 Fake-IP 并走国内 DoH',
    disabled: blocked,
    oninput: (e) => { draft.domainsText = e.target.value; },
  });
  domainsArea.value = draft.domainsText;

  const procsArea = ui.el('textarea', {
    class: 'input bypass-textarea',
    rows: 3,
    placeholder: '每行一个 Windows 进程文件名（不含路径），例如：\nExampleApp.exe',
    disabled: blocked,
    oninput: (e) => { draft.processesText = e.target.value; },
  });
  procsArea.value = draft.processesText;

  const noteInput = ui.input(draft.note, {
    placeholder: '可选备注，方便日后识别用途',
    disabled: blocked,
    oninput: (e) => { draft.note = e.target.value; },
  });

  const pickerPanel = runningProcesses !== null
    ? ui.el('div', { class: 'bypass-proc-picker' },
        ui.el('div', { class: 'bypass-proc-bar' },
          ui.input(processFilter, {
            placeholder: '搜索正在运行的 .exe 进程…',
            oninput: (e) => { processFilter = e.target.value; rerender(ctx); },
          }),
          ui.button('刷新进程', { variant: 'ghost', size: 'small', loading: loadingProcesses, onClick: () => loadRunningProcesses(ctx) })),
        filteredProcs.length
          ? ui.el('div', { class: 'bypass-proc-chips' }, filteredProcs.slice(0, 60).map((proc) => {
              const added = existingProcs.has(proc.name.toLowerCase());
              return ui.el('button', {
                type: 'button',
                class: 'bypass-proc-chip' + (added ? ' is-added' : '') + (proc.highlighted ? ' is-highlight' : ''),
                disabled: blocked,
                onclick: () => {
                  const list = parseLines(draft.processesText);
                  const idx = list.findIndex((x) => x.toLowerCase() === proc.name.toLowerCase());
                  if (idx >= 0) list.splice(idx, 1);
                  else list.push(proc.name);
                  draft.processesText = list.join('\n');
                  rerender(ctx);
                },
              }, ui.el('span', { text: proc.name }), added ? icon('check', 13) : icon('plus', 13));
            }))
          : ui.el('p', { class: 'muted small', text: '没有匹配的运行中进程。' }))
    : null;

  return ui.card({
    title: editor.mode === 'create' ? '新建自定义直连分组' : '编辑分组：' + draft.name,
    subtitle: '禁止添加 Claude 保护资产、浏览器/系统进程、IPv6 或大于 /16 的过宽网段。',
    actions: ui.button('取消', { variant: 'ghost', size: 'small', disabled: blocked, onClick: () => { editor = null; errorMessage = ''; rerender(ctx); } }),
  },
  ui.field('分组名称', nameInput),
  ui.field('IP / 网段（可选）', ipsArea, '仅支持 IPv4，单个 IP 自动按 /32 处理，网段前缀须 >= /16，自动排除 Fake-IP 段和 Claude 保护段。'),
  ui.field('域名 / 域名后缀（可选）', domainsArea, '写 +.example.com 或 *.example.com 匹配主域及全部子域；会自动加入规则直连、fake-ip-filter 和国内 DoH（保留 Type 64/65 过滤）。'),
  ui.el('div', { class: 'field' },
    ui.el('div', { class: 'bypass-proc-head' },
      ui.el('span', { class: 'field-label', text: '程序进程名（可选）' }),
      ui.button(runningProcesses === null ? '从本机正在运行的程序挑选' : '收起运行中程序', {
        variant: 'secondary', size: 'small', loading: loadingProcesses, disabled: blocked,
        onClick: () => {
          if (runningProcesses !== null) { runningProcesses = null; rerender(ctx); }
          else loadRunningProcesses(ctx);
        },
      })),
    procsArea,
    pickerPanel),
  ui.field('备注（可选）', noteInput),
  editor.mode === 'create'
    ? ui.checkbox(editor.enableOnCreate, '保存后立即开启直连', (checked) => { editor.enableOnCreate = checked; }, { disabled: blocked })
    : null,
  ui.el('div', { class: 'form-foot' },
    ui.button('保存并应用', { variant: 'ink', loading: saving, disabled: blocked, onClick: () => saveEditor(ctx) }),
    ui.button('取消', { variant: 'secondary', disabled: blocked, onClick: () => { editor = null; errorMessage = ''; rerender(ctx); } })));
}

export function render(ctx) {
  const root = document.createElement('div');
  root.id = 'bypass-page';
  root.className = 'stack';
  root.append(ui.pageHeader({
    title: '临时直连',
    description: '按需勾选隧道、远程控制软件或自定义 IP/域名直连；开启后保持至手动关闭。',
    actions: [
      ui.button('新建分组', { variant: 'ink', icon: 'plus', disabled: operationsBlocked(ctx), onClick: () => openCreateEditor(ctx) }),
      ui.button('刷新状态', { variant: 'secondary', icon: 'refresh', onClick: ctx.refreshManually }),
    ],
  }));
  root.append(summaryCard(ctx));
  if (!bypassState(ctx).revision) return root;
  if (editor) root.append(editorCard(ctx));
  root.append(groupsCard(ctx));
  return root;
}
