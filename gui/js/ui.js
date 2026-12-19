import { icon } from './icons.js';

export function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props || {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key === 'class') node.className = value;
    else if (key === 'text') node.textContent = value;
    else if (key === 'html') node.innerHTML = value;
    else if (key === 'dataset') Object.assign(node.dataset, value);
    else if (key === 'style') Object.assign(node.style, value);
    else if (key.startsWith('on') && typeof value === 'function') node.addEventListener(key.slice(2).toLowerCase(), value);
    else if (key === 'checked' || key === 'disabled' || key === 'selected' || key === 'open') node[key] = Boolean(value);
    else if (key === 'value') node.value = value;
    else if (key === 'htmlFor') node.htmlFor = value;
    else node.setAttribute(key, String(value));
  }
  append(node, children);
  return node;
}

export function append(node, children) {
  for (const child of children.flat(Infinity)) {
    if (child === undefined || child === null || child === false) continue;
    node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return node;
}

export function card(options = {}, ...body) {
  const header = options.title || options.actions
    ? el('div', { class: 'card-head' },
        el('div', { class: 'card-heading' },
          options.eyebrow ? el('span', { class: 'eyebrow', text: options.eyebrow }) : null,
          options.title ? el('h2', { class: options.help ? 'heading-with-help' : undefined },
            el('span', { text: options.title }), options.help ? helpTip(options.help, options.title + '说明') : null) : null,
          options.subtitle ? el('p', { class: 'card-subtitle', text: options.subtitle }) : null),
        options.actions ? el('div', { class: 'card-actions' }, options.actions) : null)
    : null;
  return el('section', { class: 'card ' + (options.class || '') }, header, el('div', { class: 'card-body' }, ...body));
}

const disclosureState = new Map();

export function disclosure(options = {}, ...body) {
  const key = options.key || options.title;
  const node = el('details', { class: 'card disclosure ' + (options.class || ''),
    open: disclosureState.has(key) ? disclosureState.get(key) : Boolean(options.open),
    ontoggle: () => disclosureState.set(key, node.open),
  },
  el('summary', { class: 'disclosure-heading' },
    el('span', { text: options.title }), icon('chevron', 16)),
  el('div', { class: 'card-body' }, ...body));
  return node;
}

let helpTipId = 0;

export function helpTip(text, label = '说明') {
  const id = 'help-tip-' + (++helpTipId);
  const trigger = el('button', { class: 'help-trigger', type: 'button',
    'aria-label': label, 'aria-describedby': id, text: '?' });
  const tip = el('span', { class: 'help-tooltip', id, role: 'tooltip', text });
  // Escape dismisses the tooltip without moving keyboard focus.
  const host = el('span', { class: 'help-tip',
    onkeydown: event => {
      if (event.key === 'Escape') host.classList.add('is-dismissed');
    },
    onmouseenter: () => host.classList.remove('is-dismissed'),
    onfocusin: () => host.classList.remove('is-dismissed'),
    onClick: () => host.classList.remove('is-dismissed'),
  }, trigger, tip);
  return host;
}

export function pageHeader(options = {}) {
  return el('header', { class: 'page-head' },
    el('div', {},
      options.eyebrow ? el('span', { class: 'eyebrow', text: options.eyebrow }) : null,
      el('h1', { text: options.title || '' }),
      options.description ? el('p', { class: 'page-description' }, options.description) : null),
    options.actions ? el('div', { class: 'page-actions' }, options.actions) : null);
}

export function button(label, options = {}) {
  const classes = ['btn'];
  if (options.variant) classes.push('btn-' + options.variant);
  if (options.size) classes.push('btn-' + options.size);
  if (options.loading) classes.push('is-loading');
  const node = el('button', {
    class: classes.join(' '),
    type: options.type || 'button',
    disabled: Boolean(options.disabled || options.loading),
    title: options.title || undefined,
    'aria-busy': options.loading ? 'true' : undefined,
    onclick: options.onClick,
  });
  if (options.loading) node.append(el('span', { class: 'spinner', 'aria-hidden': 'true' }));
  else if (options.icon) node.append(icon(options.icon, options.iconSize || 17));
  node.append(el('span', { text: label }));
  return node;
}

export function iconButton(name, label, onClick, options = {}) {
  const node = el('button', {
    class: 'icon-btn ' + (options.class || ''),
    type: 'button',
    title: label,
    'aria-label': label,
    disabled: Boolean(options.disabled),
    onclick: onClick,
  }, icon(name, options.size || 18));
  return node;
}

export function badge(text, type = 'neutral') {
  return el('span', { class: 'badge badge-' + type }, el('span', { class: 'badge-dot' }), text);
}

export function pill(text, type = 'neutral') {
  return el('span', { class: 'pill pill-' + type }, text);
}

export function field(label, control, hint) {
  return el('label', { class: 'field' },
    el('span', { class: 'field-label heading-with-help' }, el('span', { text: label }), hint ? helpTip(hint, label + '说明') : null),
    control);
}

export function select(options, value, onChange, attrs = {}) {
  const node = el('select', { class: 'input', ...attrs, onchange: (event) => onChange(event.target.value) });
  for (const item of options) {
    node.append(el('option', { value: item.value, text: item.label, selected: item.value === value }));
  }
  node.value = value;
  return node;
}

export function input(value, attrs = {}) {
  return el('input', { class: 'input', value: value ?? '', ...attrs });
}

export function checkbox(checked, label, onChange, attrs = {}) {
  const id = 'chk-' + Math.random().toString(36).slice(2);
  return el('label', { class: 'check-row', htmlFor: id },
    el('input', { id, type: 'checkbox', checked: Boolean(checked), onchange: (event) => onChange(event.target.checked), ...attrs }),
    el('span', { text: label }));
}

export function empty(title, description, action) {
  return el('div', { class: 'empty' },
    el('div', { class: 'empty-mark' }, icon('info', 22)),
    el('strong', { text: title }),
    description ? el('p', { text: description }) : null,
    action || null);
}

export function kv(rows) {
  return el('dl', { class: 'kv' }, rows.map(([name, value]) => el('div', { class: 'kv-row' },
    el('dt', { text: name }),
    el('dd', {}, value instanceof Node ? value : String(value ?? '—')))));
}

export function note(text, type = 'info') {
  const icons = { info: 'info', warn: 'alert', bad: 'alert', ok: 'check' };
  return el('div', { class: 'note note-' + type }, icon(icons[type] || 'info', 18), el('div', {}, text));
}

export function spacer() {
  return el('div', { class: 'spacer' });
}

export function formatBytes(value) {
  const bytes = Number(value) || 0;
  if (bytes < 1024) return bytes + ' B';
  const units = ['KB', 'MB', 'GB', 'TB'];
  let size = bytes / 1024;
  let index = 0;
  while (size >= 1024 && index < units.length - 1) { size /= 1024; index += 1; }
  return size.toFixed(size >= 10 ? 0 : 1) + ' ' + units[index];
}

export function formatTime(value) {
  if (!value) return '—';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return String(value);
  return date.toLocaleString('zh-CN', { hour12: false });
}

export function relativeTime(value) {
  if (!value) return '—';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return String(value);
  const diff = Date.now() - date.getTime();
  const minutes = Math.floor(diff / 60000);
  if (minutes < 1) return '刚刚';
  if (minutes < 60) return minutes + ' 分钟前';
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return hours + ' 小时前';
  const days = Math.floor(hours / 24);
  if (days < 30) return days + ' 天前';
  return formatTime(value);
}

export function statusText(value) {
  return { passed: '通过', failed: '失败', untested: '未测试', unknown: '未核验', success: '成功' }[value] || String(value || '未知');
}

export function statusTone(value) {
  if (value === 'passed' || value === 'success' || value === 'ok') return 'ok';
  if (value === 'failed' || value === 'error') return 'bad';
  if (value === 'untested' || value === 'unknown') return 'warn';
  return 'neutral';
}

export function verificationLabel(verification = {}) {
  const scope = { 'full-network': '完整网络验收', connectivity: '连通性检查', partial: '部分阶段检查' }[verification.coverage];
  if (!scope) return '旧版记录，范围待核对';
  return verification.success && !verification.dns_failed && verification.coverage === 'partial'
    ? '部分阶段通过'
    : scope + (verification.success && !verification.dns_failed ? '通过' : '未通过');
}

export function verificationTone(verification = {}) {
  if (!verification.available) return 'neutral';
  if (!verification.success || verification.dns_failed) return 'bad';
  return ['full-network', 'connectivity'].includes(verification.coverage) ? 'ok' : 'warn';
}

export function configurationTime(state) {
  return Date.parse(state.configuration_time ?? state.last_run?.configuration_time);
}

export function verificationMatches(state) {
  const verification = state.verification || {};
  return verification.configuration_matches_current === true ||
    (!Object.hasOwn(verification, 'configuration_matches_current') && verification.source_matches_current === true);
}

export function verificationRelation(state) {
  if (state.verification?.configuration_matches_current === false) return '与当前配置不匹配';
  const configuredAt = configurationTime(state);
  const verifiedAt = Date.parse(state.verification?.time);
  if (Number.isFinite(configuredAt) && Number.isFinite(verifiedAt) && verifiedAt < configuredAt) return '早于本次配置';
  return verificationMatches(state) && Number.isFinite(verifiedAt) &&
    (Number.isFinite(configuredAt) || state.verification?.configuration_matches_current === true)
    ? '对应当前配置' : '与当前配置的关联待核对';
}

export function recoveryLabel(operation = {}) {
  if (operation.pending_tun?.length) {
    return operation.pending_tun.some(row => row.kind) ? '故障演练待恢复' : 'TUN 演练待恢复';
  }
  if (operation.pending_firewall) return '防火墙待恢复';
  if (operation.pending_rule_update) return '规则更新待恢复';
  if (operation.settings_pending?.length) return '设置保存待恢复';
  if (operation.reconfigure_active) return '重新配置或恢复进行中';
  return '';
}

export function toast(message, type = 'info', timeout = 4200) {
  let host = document.getElementById('toasts');
  if (!host) {
    host = el('div', { id: 'toasts', class: 'toasts', 'aria-live': 'polite' });
    document.body.append(host);
  }
  let timer = null;
  let dismissed = false;
  const dismiss = () => {
    if (dismissed) return;
    dismissed = true;
    clearTimeout(timer);
    node.classList.add('leaving');
    setTimeout(() => node.remove(), 220);
  };
  const arm = (ms = timeout) => {
    clearTimeout(timer);
    if (!dismissed && ms > 0) timer = setTimeout(dismiss, ms);
  };
  const node = el('div', {
    class: 'toast toast-' + type,
    onmouseenter: () => clearTimeout(timer),
    onmouseleave: () => arm(1800),
  },
  icon(type === 'ok' ? 'check' : type === 'bad' ? 'alert' : type === 'warn' ? 'alert' : 'info', 18),
  el('span', { text: message }),
  el('button', { class: 'toast-close', type: 'button', 'aria-label': '关闭提示', onclick: dismiss }, icon('close', 13)));
  host.append(node);
  arm();
}

export function copyText(text, label = '已复制') {
  const done = () => toast(label, 'ok');
  if (navigator.clipboard && window.isSecureContext) {
    navigator.clipboard.writeText(text).then(done).catch(() => fallback());
  } else {
    fallback();
  }
  function fallback() {
    const area = el('textarea', { class: 'clipboard-fallback' });
    area.value = text;
    document.body.append(area);
    area.select();
    try { document.execCommand('copy'); done(); } catch { toast('复制失败，请手动选择文本。', 'warn'); }
    area.remove();
  }
}

function renderChangePreview(preview) {
  const panel = el('section', { class: 'change-review', 'aria-label': '本次配置对比' },
    el('strong', { class: 'change-counts', text: preview.summary }),
    el('p', { class: 'muted small', text: preview.readTime + ' · 按可比设置统计，实际写入前仍会校验。' }),
    el('p', { class: 'change-recovery', text: preview.recovery }));
  if (preview.warning) panel.append(note(preview.warning, 'warn'));
  for (const status of ['预计变更', '待核实', '一致']) {
    const items = preview.rows.filter(row => row.status === status);
    if (!items.length) continue;
    const table = el('table', { class: 'change-table', 'aria-label': status },
      el('thead', {}, el('tr', {}, ['设置', '当前', '目标'].map(text => el('th', { scope: 'col', text })))));
    for (const [group] of preview.groups) {
      const rows = items.filter(row => row.group === group);
      if (!rows.length) continue;
      table.append(el('tbody', {},
        el('tr', {}, el('th', { colSpan: 3, scope: 'rowgroup', text: group })),
        rows.map(row => el('tr', {},
          el('th', { scope: 'row', text: row.label }),
          el('td', { text: row.current }),
          el('td', { text: row.desired })))));
    }
    panel.append(el('details', { open: status === '预计变更', 'data-change': status },
      el('summary', { text: status + ' · ' + items.length + ' 项' }), table));
  }
  return panel;
}

export function confirmDialog(options = {}) {
  return new Promise((resolve) => {
    const dialog = el('dialog', { class: options.preview ? 'modal change-modal' : 'modal' });
    let settled = false;
    const finish = (value) => {
      if (settled) return;
      settled = true;
      dialog.close();
      setTimeout(() => dialog.remove(), 0);
      resolve(value);
    };
    const body = el('div', { class: 'modal-body' });
    if (options.description) body.append(el('p', { class: 'modal-description' }, options.description));
    if (options.preview) body.append(renderChangePreview(options.preview));
    if (options.items && options.items.length) {
      const impacts = el('ul', { class: 'impact-list' }, options.items.map((item) => el('li', {},
        el('strong', { text: item.title }),
        item.text ? el('span', { text: item.text }) : null)));
      body.append(options.preview ? el('details', { class: 'change-impacts' },
        el('summary', { text: '完整配置会执行的操作' }), impacts) : impacts);
    }
    if (options.note) body.append(note(options.note, options.noteType || 'warn'));
    let checker = null;
    if (options.requireCheck) {
      checker = checkbox(false, options.requireCheck, () => {
        confirm.disabled = !checker.querySelector('input').checked;
      });
      body.append(checker);
    }
    const confirm = el('button', {
      class: 'btn ' + (options.danger ? 'btn-danger' : 'btn-ink'),
      type: 'button',
      disabled: Boolean(options.requireCheck),
      onclick: () => finish(true),
    }, options.confirmText || '确认');
    const cancel = el('button', { class: 'btn btn-secondary', type: 'button', onclick: () => finish(false) }, options.cancelText || '取消');
    dialog.append(
      el('div', { class: 'modal-head' },
        el('div', {},
          el('h2', { text: options.title || '确认' }),
          options.subtitle ? el('p', { class: 'modal-subtitle', text: options.subtitle }) : null),
        iconButton('close', '关闭', () => finish(false))),
      body,
      el('div', { class: 'modal-foot' }, cancel, confirm));
    dialog.addEventListener('cancel', (event) => { event.preventDefault(); finish(false); });
    dialog.addEventListener('click', (event) => { if (event.target === dialog) finish(false); });
    document.body.append(dialog);
    dialog.showModal();
    (options.danger || options.requireCheck ? cancel : confirm).focus();
  });
}

export function logBlock(text, emptyText = '暂无日志。') {
  return el('pre', { class: 'log-block' }, text || emptyText);
}
