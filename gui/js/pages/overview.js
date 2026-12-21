import { icon } from '../icons.js';
import * as ui from '../ui.js';
import { mobileExportCard, refreshMobileExportCard } from './network.js';

const IMPACT = [
  { title: 'Clash 分流', text: '为所选订阅绑定固定节点与分流规则，保留原有订阅和节点。' },
  { title: '严格防火墙', text: '仅放行代理内核和局域网等必要连接；内核停止时会断网保护。' },
  { title: '关闭 IPv6', text: '关闭系统与网卡 IPv6，重启 Windows 后完全生效。' },
  { title: '定位、地区与时区', text: '关闭自动定位、自动时区与自动校时，按所选地区设置国家、区域格式和时区。' },
  { title: '清理旧代理', text: '清除系统、环境变量及 Git/npm/Docker 的旧代理设置，统一由 TUN 接管。' },
  { title: '浏览器 WebRTC', text: '为 Chrome、Edge、Firefox 配置 WebRTC 防护策略，并自动安排安装扩展。' },
];

const REGIONS = [
  ['SG', '新加坡 SG'], ['US', '美国 US'], ['JP', '日本 JP'], ['GB', '英国 GB'],
  ['DE', '德国 DE'], ['FR', '法国 FR'], ['NL', '荷兰 NL'], ['CA', '加拿大 CA'],
  ['AU', '澳大利亚 AU'], ['KR', '韩国 KR'], ['HK', '中国香港 HK'], ['TW', '中国台湾 TW'],
  ['IN', '印度 IN'], ['TH', '泰国 TH'], ['VN', '越南 VN'], ['MY', '马来西亚 MY'],
  ['ID', '印度尼西亚 ID'], ['PH', '菲律宾 PH'], ['NZ', '新西兰 NZ'], ['BR', '巴西 BR'],
  ['AR', '阿根廷 AR'], ['MX', '墨西哥 MX'], ['CL', '智利 CL'], ['ZA', '南非 ZA'],
  ['AE', '阿联酋 AE'], ['SA', '沙特 SA'], ['IL', '以色列 IL'], ['TR', '土耳其 TR'],
  ['RU', '俄罗斯 RU'], ['UA', '乌克兰 UA'], ['PL', '波兰 PL'], ['IT', '意大利 IT'],
  ['ES', '西班牙 ES'], ['PT', '葡萄牙 PT'], ['IE', '爱尔兰 IE'], ['SE', '瑞典 SE'],
  ['CH', '瑞士 CH'], ['FI', '芬兰 FI'], ['NO', '挪威 NO'], ['DK', '丹麦 DK'],
  ['AT', '奥地利 AT'], ['BE', '比利时 BE'], ['CZ', '捷克 CZ'], ['HU', '匈牙利 HU'],
  ['RO', '罗马尼亚 RO'], ['GR', '希腊 GR'], ['RS', '塞尔维亚 RS'], ['KZ', '哈萨克斯坦 KZ'],
  ['EG', '埃及 EG'], ['NG', '尼日利亚 NG'], ['KE', '肯尼亚 KE'], ['MA', '摩洛哥 MA'],
  ['MO', '中国澳门 MO'],
];

const form = {
  mode: '',
  frontSubscription: '',
  frontNode: '',
  frontGroup: false,
  chainName: '',
  nameEdited: false,
  staticProtocol: 'socks5',
  staticIp: '',
  staticPort: '',
  staticUser: '',
  staticPassword: '',
  staticSaved: '',
  gistUrl: '',
  gistSaved: '',
  gistToken: '',
  gistSummary: null,
  gistError: '',
  gistReplaceUid: '',
  gistRegionSource: '',
  gistLoading: false,
  node: '',
  subscription: '',
  region: '',
  search: '',
  frontSearch: '',
  exitSearch: '',
  initialized: false,
  regionAuto: null,
  regionManual: false,
};
const modeDrafts = { single: null, chain: null, static: null, staticDirect: null, gistImport: null };
const draftFields = ['node','subscription','region','regionAuto','regionManual','search',
  'frontSubscription','frontNode','frontGroup','chainName','nameEdited','frontSearch','exitSearch',
  'staticProtocol','staticIp','staticPort','staticUser','staticPassword','staticSaved',
  'gistUrl','gistSaved','gistToken','gistSummary','gistError','gistReplaceUid','gistRegionSource'];
const captureDraft = () => Object.fromEntries(draftFields.map(key => [key,form[key]]));
const emptyDraft = captureDraft();

let nodesState = { loading: false, error: '', data: null, selectionNotice: '' };
let rootNode = null;
let choicesHost = null;
let listHost = null;
let impactHost = null;

function operationsBlocked(ctx, settingsRecovery = false) { return ctx.busy || Boolean(ctx.state.operation?.pending_rule_update) || Boolean(ctx.state.operation?.pending_tun?.length) || (!settingsRecovery && Boolean(ctx.state.operation?.settings_pending?.length)); }

export function render(ctx) {
  const state = ctx.state;
  const plan = state.plan || {};
  if (!form.initialized) {
    if (plan.node) {
      const lastMode = !plan.chain ? 'single' : plan.chain.gist_import ? 'gistImport' :
        plan.chain.direct ? 'staticDirect' : plan.chain.static_exit ? 'static' : 'chain';
      if (plan.chain?.gist_import) loadGistSelection(ctx, plan.chain, plan.subscription, plan.region);
      else if (plan.chain) loadChainSelection(ctx,plan.chain,plan.subscription);
      else Object.assign(form,{subscription:plan.subscription || '',node:plan.node});
      form.region = plan.region || '';
      form.regionManual = Boolean(form.region);
      modeDrafts[lastMode] = captureDraft();
      Object.assign(form,emptyDraft);
    }
    if (!state.configured) form.mode = 'single';
    form.initialized = true;
  }

  rootNode = document.createElement('div');
  rootNode.className = 'stack setup-page';
  impactHost = document.createElement('div');
  const status = ui.disclosure({title:'配置、规则与验收记录', key:'setup-status', class:'setup-status'}, statusGrid(ctx));
  const health = healthLink(ctx);
  status.hidden = health.hidden = !state.configured && !ui.recoveryLabel(state.operation);
  rootNode.append(setupCard(ctx), impactHost, health, status,
    ui.disclosure({title:'多设备同步与导出', key:'setup-mobile'}, mobileExportCard(ctx)));
  return rootNode;
}

export function refreshStatus(ctx) {
  if (!rootNode?.isConnected) return;
  const state = ctx.state;
  const configured = Boolean(state.configured);
  const setupTitle = rootNode.querySelector('#setup-card-title');
  if (setupTitle) setupTitle.textContent = configured ? '当前配置' : '设置网络';
  const bandHost = rootNode.querySelector('#current-band-host');
  if (bandHost) {
    const band = buildCurrentBand(state);
    bandHost.replaceChildren(...(band ? [band] : []));
  }
  const actionsHost = rootNode.querySelector('#setup-card-actions');
  if (actionsHost) {
    const reapplyBtn = buildReapplyButton(ctx);
    actionsHost.replaceChildren(...(reapplyBtn ? [reapplyBtn] : []));
  }
  rootNode.querySelector('.tiles')?.replaceWith(statusGrid(ctx));
  const health = healthLink(ctx);
  const status = rootNode.querySelector('.setup-status');
  health.hidden = !configured && !ui.recoveryLabel(state.operation);
  if (status) status.hidden = health.hidden;
  rootNode.querySelector('.health-link')?.replaceWith(health);
  renderImpact(ctx);
  updateStartButton(ctx);
  refreshMobileExportCard(ctx);
}

function buildReapplyButton(ctx) {
  const state = ctx.state;
  const plan = state.plan || {};
  if (!state.configured) return null;
  const btn = ui.button('按当前记录重新配置', {
    variant: 'secondary',
    icon: 'refresh',
    disabled: operationsBlocked(ctx) || !plan.node,
    onClick: () => quickReapply(ctx),
  });
  btn.id = 'quick-reapply';
  return btn;
}

function buildCurrentBand(state) {
  const plan = state.plan || {};
  if (!state.configured) return null;
  return ui.el('div', { class: 'current-band' },
    ui.el('div', {}, ui.el('strong', { text: plan.node || '—' })),
    plan.chain ? ui.el('p',{class:'muted small',text:proxyRoute(plan.chain)+' · 完整防护状态请查看网络环境。'}) : null,
    ui.el('div', { class: 'current-meta' },
      ui.pill('订阅 ' + (plan.subscription ? plan.subscription.slice(0, 8) : '—'), 'neutral'),
      ui.pill('出口 ' + (plan.region || 'SG'), 'neutral'),
      ui.helpTip('恢复点：' + (plan.snapshot || '尚未记录'), '当前恢复点')));
}

function healthLink(ctx) {
  const rows = ctx.state.network_health?.rows || [];
  const issues = rows.filter(row => ['bad','blocked','warn','unknown'].includes(row.status));
  const first = issues[0];
  const text = !rows.length ? '等待本机检查' : first
    ? first.title + ' · ' + first.detail : ctx.state.configured ? '本机检查未发现异常，实际联网需另行验收。' : '尚未配置';
  return ui.el('button', {type:'button', class:'health-link', onclick:()=>ctx.navigate('network')},
    ui.el('strong', {text:'网络健康总览'}),
    issues.length ? ui.badge(issues.length + ' 项待查看', ['blocked','bad'].includes(first.status) ? 'bad' : 'warn') : null,
    ui.el('span', {class:'health-link-detail', text}),
    ui.el('span', {class:'health-link-action'}, '查看诊断', icon('chevron',14)));
}

function statusGrid(ctx) {
  const state = ctx.state;
  const verification = state.verification || {};
  const awaitingVerification = state.last_run?.network_tested === false &&
    (!verification.available || (Date.parse(verification.time) || 0) < (ui.configurationTime(state) || Infinity));
  const verificationAge = (Date.now() - Date.parse(verification.time)) / 3600000;
  const configurationAt = ui.configurationTime(state);
  const verifiedFresh = verification.available && verification.success && !awaitingVerification &&
    (Number.isFinite(configurationAt) ? Date.parse(verification.time) >= configurationAt : verification.configuration_matches_current === true) &&
    ui.verificationMatches(state) && verificationAge >= 0 && verificationAge <= 24;
  const update = state.update || {};
  const recovery = ui.recoveryLabel(state.operation);
  const scopedPass = ['full-network', 'connectivity'].includes(verification.coverage);
  const tiles = [
    {
      label: '网络配置',
      value: recovery || (!state.configured ? '未配置' : state.last_run?.success === false ? '上次操作未完成' : '已配置'),
      tone: recovery ? 'bad' : !state.configured ? 'warn' : state.last_run?.success === false ? 'bad' : awaitingVerification ? 'warn' : verification.dns_failed ? 'bad' : verifiedFresh && scopedPass ? 'ok' : 'warn',
      detail: state.configured ? ('节点 ' + (state.plan.node || '—') + (awaitingVerification ? ' · 网络未验收' : verification.available ? ' · 上次验收 ' + ui.relativeTime(verification.time) : ' · 尚未验收')) : '首次配置会先保存原始快照',
      action: state.configured ? () => ctx.navigate('network') : () => document.getElementById('configuration-mode')?.focus(),
    },
    {
      label: '规则更新',
      value: update.mode === 'scheduled' ? ((Number(update.days || 1) === 1 ? '每天 ' : '每 ' + update.days + ' 天 ') + (update.time || '13:00')) : '手动',
      tone: update.last?.success ? 'ok' : update.last?.time ? 'warn' : 'neutral',
      detail: update.last?.time ? ('上次 ' + ui.relativeTime(update.last.time)) : '尚未更新',
      action: () => ctx.navigate('updates'),
    },
    {
      label: '上次验收',
      value: verification.available ? ui.verificationLabel(verification) : '待检查',
      tone: ui.verificationTone(verification),
      detail: verification.available ? ui.relativeTime(verification.time) + ' · ' + ui.verificationRelation(state) : '在网络环境按需点击检查',
      action: () => ctx.navigate('logs'),
    },
  ];
  return ui.el('div', { class: 'tiles' }, tiles.map((tile) => ui.el('button', {
    class: 'tile', type: 'button', onclick: tile.action || undefined,
  },
  ui.el('span', { class: 'tile-label' }, tile.label, ui.el('span', { class: 'status-dot ' + tile.tone }),
    tile.action ? ui.el('span', { class: 'tile-chevron', 'aria-hidden': 'true' }, icon('chevron', 13)) : null),
  ui.el('strong', { class: 'tile-value', text: tile.value }),
  ui.el('span', { class: 'tile-detail', text: tile.detail }))));
}

function setupCard(ctx) {
  const state = ctx.state;
  const configured = Boolean(state.configured);
  choicesHost = document.createElement('div');
  choicesHost.className = 'choice-area';

  const actionsHost = ui.el('div', { id: 'setup-card-actions' }, buildReapplyButton(ctx));
  const bandHost = ui.el('div', { id: 'current-band-host', class: 'current-band-host' }, buildCurrentBand(state));

  const modes = ui.field('配置方式', ui.select([
    ...(configured ? [{value:'',label:'更换节点或配置方式…'}] : []),
    {value:'single',label:'使用订阅中的一个节点'},
    {value:'chain',label:'串联两个节点（链式代理）'},
    {value:'static',label:'先连订阅节点，再连静态 IP'},
    {value:'staticDirect',label:'直接使用静态 IP'},
    {value:'gistImport',label:'粘贴 Secret Gist 链接导入'},
  ], form.mode, value => switchMode(ctx,value), {id:'configuration-mode'}));
  const card = ui.card({
    title: configured ? '当前配置' : '设置网络',
    help: '每份配置固定一个海外出口。配置会请求管理员权限。',
    actions: actionsHost,
  }, bandHost, modes, choicesHost);
  const titleSpan = card.querySelector?.('.heading-with-help span');
  if (titleSpan) titleSpan.id = 'setup-card-title';

  if (form.mode && !nodesState.loading) loadChoices(ctx);
  else renderChoices(ctx);
  return card;
}

function previewIsStale(state) {
  const meta = state.collection?.preview;
  const stamp = Date.parse(state.preview?.read_at);
  return Boolean(meta?.error || meta?.stale || meta?.refreshing ||
    !Number.isFinite(stamp) || Math.abs(Date.now() - stamp) >= 30000);
}

function changePreview(state, region, node) {
  const preview = state.preview || {};
  const stale = previewIsStale(state);
  const now = stale ? {} : preview.current || {};
  const target = preview.regions?.[region] || {};
  const unknown = '未能确认';
  const pending = '选择节点后确定';
  const proxy = value => {
    if (!value || /读取失败|未能读取|未验证/.test(value)) return unknown;
    if (/已设置|已配置静态/.test(value)) return '开启';
    return /未设置|未配置代理|未发现代理字段|无 WinHTTP 默认代理/.test(value) ? '关闭' : unknown;
  };
  const country = code => code ? (preview.regions?.[code]?.label || code) + ' (' + code + ')' : unknown;
  function row(label, current, desired, description) {
    current ||= unknown;
    desired ||= unknown;
    const status = desired === pending ? '待选择'
      : [current, desired].some(v => v === unknown || v === '未显式设置' || v === '部分关闭或未能确认' || v === '正在读取')
        ? '待核实' : current === desired ? '一致' : '预计变更';
    return { label, current, desired, status, description };
  }
  const rtc = ['Chrome', 'Edge', 'Firefox'].flatMap(browser => {
    const info = now.webrtc?.browsers?.find(item => item.browser === browser);
    const policy = info?.policy_configured;
    const extension = info?.extension_requested || info?.installation?.state === 'installed' ? '已配置'
      : info?.extension_requested === false ? '待配置自动安装' : unknown;
    return [
      row(browser + ' WebRTC 策略', policy === true ? '已配置' : policy === false ? '未完整配置' : unknown,
        '已配置', browser === 'Firefox' ? '锁定关闭 WebRTC' : '限制非代理 UDP'),
      ...(browser === 'Firefox' ? [] : [row(browser + ' WebRTC 扩展', extension, '已配置',
        '自动安排安装，已有扩展复用。安装记录：' + (info?.installation?.label || '尚未读取'))]),
      {...row(browser + ' WebRTC 配置', info?.configuration_state, '已配置'), aggregate: true},
    ];
  });
  const groups = [
    ['网络与分流', [
      row('国外连接节点', now.fixed_node, node || pending),
      row('网站连接方式', now.routing_simple, '按规则分流'),
      row('TUN 接管', now.tun_simple, '开启'),
      row('严格路由', now.strict_route_simple, '开启'),
      row('DNS 解析', now.dns_simple, '开启'),
      row('DNS 64/65 过滤', now.dns_filter_simple, '开启'),
      row('DNS 防泄露', now.dns_protection, '开启', '对照 DNS 和 TUN 设置，实际网络需另行验收'),
      row('IPv6 网络', now.ipv6_state, '关闭'),
      row('网卡 IPv6 绑定', Number.isInteger(now.ipv6_enabled_bindings) ? now.ipv6_enabled_bindings + ' 个启用' : unknown, '0 个启用'),
      row('防火墙默认出站阻断', now.firewall_state, '开启', '仅对照三个配置文件的默认出站策略，详细规则由防火墙复核检查'),
    ]],
    ['系统与地区', [
      row('国家或地区', country(now.country_code), node ? country(region) : pending),
      row('区域格式（日期和数字）', now.culture, node ? target.culture : pending),
      row('时区', now.timezone, node ? target.timezone_id : pending),
      row('系统定位', now.location_state, '关闭'),
      row('自动设置时区', now.auto_timezone_state, '关闭'),
      row('自动校准时间', now.auto_time_state, '关闭'),
    ]],
    ['代理设置', [
      row('Windows 手动代理', now.proxy_state, '关闭'),
      row('代理地址与自动配置脚本', now.proxy_entries, '未设置'),
      ...[['Windows 后台服务', 'winhttp'], ['环境变量', 'environment'], ['Git', 'git'], ['npm', 'npm'], ['Docker', 'docker']]
        .map(([name, key]) => row(name + '代理', proxy(now[key]), '关闭')),
    ]],
    ['浏览器保护', rtc, 'Chrome 和 Edge 安排扩展安装，Firefox 使用原生禁用策略。实际浏览器行为未验证。'],
  ];
  const rows = groups.flatMap(([group, items]) => items.filter(item => !item.aggregate).map(item => ({...item, group})));
  const count = status => rows.filter(item => item.status === status).length;
  const summary = ['预计变更', '一致', '待核实', '待选择'].filter(status => count(status))
    .map(status => status + ' ' + count(status) + ' 项').join(' · ');
  const readTime = !preview.read_at ? '尚未读取本地状态' : stale ? '本地状态已过期或读取失败'
    : '读取于 ' + new Date(preview.read_at).toLocaleTimeString('zh-CN', {hour12:false});
  const recovery = state.baseline_status === 'reuse' && state.baseline
    ? '沿用本机首次恢复点 ' + state.baseline + '，保留原始基线。'
    : state.baseline_status === 'create' ? '首次配置将在修改前保存本机原始基线。'
    : '首次恢复点待核实。执行时将检查恢复记录，原始基线不会被覆盖。';
  const bypass = state.direct_bypass;
  const warning = bypass?.error || bypass?.cleanup_pending ? '临时直连状态异常或清理未确认，请先核对。'
    : bypass?.has_active ? '本次配置将保留已开启的 ' + bypass.active_count + ' 个临时直连分组。' : '';
  return { groups, rows, summary, readTime, recovery, warning };
}

function renderImpact(ctx) {
  if (!impactHost) return;
  impactHost.hidden = !form.mode;
  if (!form.mode) return;
  const selected = form.mode === 'single' ? Boolean(form.node && (currentSubscription(ctx)?.nodes || []).includes(form.node))
    : form.mode === 'gistImport' ? gistImportReady() : chainReady();
  impactHost.hidden = !selected || nodesState.loading || Boolean(nodesState.error);
  if (impactHost.hidden) return;
  const node = form.mode === 'single' ? form.node : form.mode === 'gistImport' && !form.gistToken
    ? savedGistProfile()?.chain?.name : form.chainName.trim();
  const { groups, summary, readTime } = changePreview(ctx.state, form.region, selected ? node : '');
  const valueBadge = (value) => {
    const text = String(value || '未能确认');
    const tone = text === '开启' ? 'on' : text === '关闭' ? 'off'
      : /未能确认|尚未|未发现|未完整|部分/.test(text) ? 'unknown'
      : text === '选择节点后确定' ? 'pending' : 'text';
    return ui.el('span', { class: 'config-value config-value-' + tone, text });
  };
  impactHost.replaceChildren(ui.disclosure({ title: '配置变更预览 · ' + summary, key: 'setup-impact',
    class: 'config-preview-card' },
    ui.el('p', { class: 'muted small', text: readTime + ' · 地区可手动调整，确认前请核对目标值。' }),
    ui.el('div', { class: 'config-legend', 'aria-label': '状态颜色说明' },
      valueBadge('开启'), valueBadge('关闭'), valueBadge('未能确认')),
    ui.el('table', { class: 'config-table', 'aria-label': '当前状态与配置后的对照' },
      ui.el('thead', {}, ui.el('tr', {},
        ui.el('th', { scope: 'col', text: '配置项目' }),
        ui.el('th', { scope: 'col', text: '当前状态' }),
        ui.el('th', { scope: 'col', class: 'config-target-heading', text: '配置目标' }),
        ui.el('th', { scope: 'col', text: '对比结果' }))),
      groups.map(([title, items, description]) => ui.el('tbody', {},
        ui.el('tr', { class: 'config-group' }, ui.el('th', { colSpan: 4, scope: 'rowgroup' },
          ui.el('span', { text: title }), description ? ui.helpTip(description, title + '说明') : null)),
        items.map(({label, current, desired, description, status}) => ui.el('tr', { class: 'config-item', 'data-change': status },
          ui.el('th', { scope: 'row' }, ui.el('span', { class: 'heading-with-help' }, ui.el('span', { text: label }), description ? ui.helpTip(description, label + '说明') : null)),
          ui.el('td', { 'data-label': '当前' }, valueBadge(current)),
          ui.el('td', { 'data-label': '配置目标', class: 'config-target' }, valueBadge(desired)),
          ui.el('td', { 'data-label': '对比结果' },
            ui.el('span', { class: 'change-label', text: status })))))))));
}

async function loadChoices(ctx) {
  if (!choicesHost) return;
  if (nodesState.loading) return;
  nodesState.loading = true;
  renderChoices(ctx);
  try {
    const data = await ctx.loadNodes(true);
    const firstLoad = !nodesState.data;
    nodesState.data = data;
    nodesState.error = '';
    const previousSubscription=form.subscription;
    const rows = (data.subscriptions || []).filter(row => !row.chain);
    for (const [mode, draft] of Object.entries(modeDrafts)) {
      if (draft) reconcileSubscriptions(draft, rows, mode);
    }
    nodesState.selectionNotice = reconcileSubscriptions(form, rows) ? '原订阅已不可用，请重新选择订阅和节点。' : '';
    if (form.mode==='single') {
      const planned=rows.find(row=>row.uid===data.plan_subscription);
      if (!form.subscription) form.subscription=planned?.uid || rows.find(row=>row.uid===data.active_uid)?.uid || rows[0]?.uid || '';
      if (ctx.state.configured && !previousSubscription && !form.node && planned && planned.uid===form.subscription && planned.nodes.includes(data.plan_node)) {
        form.node=data.plan_node;
        if (data.plan_region) { form.region=data.plan_region;form.regionManual=true; }
      }
    }
    if (firstLoad && form.mode === 'chain' && !form.chainName && data.chain_defaults) loadChainSelection(ctx,data.chain_defaults);
  } catch (error) {
    nodesState.error = error.message || '读取订阅失败。';
  } finally {
    nodesState.loading = false;
    renderChoices(ctx);
  }
}

function reconcileSubscriptions(draft, rows, mode = form.mode) {
  if (mode === 'gistImport' || mode === 'staticDirect') return false;
  let changed = false;
  for (const [subscription, node] of [['subscription','node'], ['frontSubscription','frontNode']]) {
    if (draft[subscription] && !rows.some(row => row.uid === draft[subscription])) {
      draft[subscription]='';
      draft[node]='';
      if (node === 'node') draft.regionManual = false;
      changed=true;
    }
  }
  if (mode !== 'static' && !draft.subscription) {
    draft.node='';
    draft.regionAuto=null;
    if (!draft.regionManual) draft.region='';
  }
  return changed;
}

function hasFrontChoice(rows) {
  const row = rows.find(r => r.uid === form.frontSubscription);
  return (form.frontGroup ? row?.front_groups : row?.nodes)?.includes(form.frontNode);
}
function regionOptions() {
  return [{value:'',label:'请选择出口地区'}, ...REGIONS.map(([value,label])=>({value,label}))];
}

function currentSubscription(ctx) {
  const subscriptions = (nodesState.data?.subscriptions || []).filter(row=>!row.chain);
  return subscriptions.find((row) => row.uid === form.subscription) || subscriptions[0] || null;
}

function loadChainSelection(ctx, saved, uid) {
  form.subscription=saved.exit_subscription || '';form.node=saved.exit_node || '';
  form.frontSubscription=saved.front_subscription || '';form.frontNode=saved.front_node || '';form.chainName=saved.name;
  form.nameEdited = false;
  form.frontSearch = '';
  form.exitSearch = '';
  form.frontGroup=saved.front_group === true;
  form.staticSaved=saved.static_exit ? uid : '';
  form.regionManual=false;form.regionAuto=null;
  if (saved.static_exit) {
    form.region = uid === nodesState.data?.plan_subscription ? nodesState.data?.plan_region || '' : '';
  } else applyRegionHint(ctx,form.node);
}

function loadGistSelection(ctx, saved, uid, region = '') {
  form.gistSaved = uid || '';
  form.chainName = saved.name || '';
  form.gistToken = '';
  form.gistSummary = null;
  form.gistError = '';
  form.gistReplaceUid = '';
  form.gistRegionSource = '';
  form.regionAuto = null;
  form.regionManual = false;

  if (region) {
    form.region = region;
    form.regionManual = true;
  } else if (uid === nodesState.data?.plan_subscription && nodesState.data?.plan_region) {
    form.region = nodesState.data.plan_region;
    form.regionManual = true;
  } else {
    const hint = nodesState.data?.regions?.[uid]?.[saved.name];
    form.regionAuto = hint?.code ? hint : null;
    form.region = form.regionAuto?.code || '';
  }
}

function switchMode(ctx, value) {
  if (value===form.mode) return;
  if (form.mode) modeDrafts[form.mode]=captureDraft();
  form.mode=value;
  cancelGistPreview();

  nodesState.selectionNotice='';
  Object.assign(form,modeDrafts[value] || emptyDraft);
  if (!modeDrafts[value] && value === 'chain' && nodesState.data?.chain_defaults) {
    loadChainSelection(ctx,nodesState.data.chain_defaults);
  }
  if (value && !nodesState.data && !nodesState.loading) loadChoices(ctx);
  else renderChoices(ctx);
}

function step(number, title) {
  return ui.el('h3', {class:'setup-step'}, ui.el('span', {text:String(number)}), title);
}

function reviewFooter(ctx, ready) {
  const start = ui.button(stateText(ctx), {variant:'ink', icon:'play',
    disabled:!form.region || !ready || operationsBlocked(ctx), onClick:()=>beginApply(ctx)});
  start.id = 'start-apply';
  return ui.el('div', {class:'choice-foot'},
    ui.el('span', {id:'apply-readiness-hint', class:'readiness-hint', 'aria-live':'polite',
      text:readinessHint(ctx, ready)}), start);
}

function renderChoices(ctx) {
  if (!choicesHost) return;
  if (!form.mode) {
    choicesHost.replaceChildren();
    renderImpact(ctx);
    return;
  }
  if (impactHost && (nodesState.loading || nodesState.error)) impactHost.hidden = true;
  if (nodesState.loading) {
    choicesHost.replaceChildren(ui.el('div', { class:'loading-inline', role:'status' },
      ui.el('span', { class:'spinner' }), '正在读取 Clash 配置…'));
    return;
  }
  if (nodesState.error) {
    choicesHost.replaceChildren(ui.note(nodesState.error,'bad'),reloadButton(ctx));
    return;
  }
  const data = nodesState.data;
  const subscriptions = (data?.subscriptions || []).filter(row=>!row.chain);
  if (reconcileSubscriptions(form, subscriptions)) nodesState.selectionNotice='原订阅已不可用，请重新选择订阅和节点。';
  if (form.mode === 'gistImport' && form.gistSaved && !savedGistProfile()) {
    Object.assign(form, emptyDraft);
    form.gistError = '原导入配置已不存在，请重新粘贴链接。';
  }
  if (isStaticMode() && form.staticSaved && !savedStatic()) {
    Object.assign(form, emptyDraft);
    nodesState.selectionNotice = '原静态代理已不存在，请重新填写。';
  }
  if (form.mode!=='single') {
    if (!supportsMode(ctx)) {
      choicesHost.replaceChildren(ui.note('软件后台仍是旧版本。请关闭所有管理窗口后，重新运行「一键网络.cmd」。','warn'));
      return;
    }
    if (form.mode === 'gistImport') { renderGistImportChoices(ctx); return; }
    renderChainChoices(ctx);return;
  }
  if (form.node && !form.regionAuto && !form.regionManual) applyRegionHint(ctx, form.node);
  if (!subscriptions.length) {
    const shortcut = (label, mode) => ui.button(label, {variant:'secondary', onClick:()=>{
      const control = document.getElementById('configuration-mode');
      control.value = mode;
      switchMode(ctx,mode);
      control.focus();
    }});
    choicesHost.replaceChildren(ui.note('还没有订阅。请在 Clash Verge 导入订阅后重新读取，或直接使用下面的其他方式。','info'),
      ui.el('div',{class:'page-actions'},reloadButton(ctx),
        ctx.state.capabilities?.static_direct ? shortcut('使用静态 IP','staticDirect') : null,
        ctx.state.capabilities?.gist_import ? shortcut('粘贴 Gist 链接','gistImport') : null));

    return;
  }
  const current = currentSubscription(ctx);
  if (!current) return;
  if (!form.subscription || !subscriptions.some((row) => row.uid === form.subscription)) {
    form.subscription = current.uid;
  }
  const nodeNames = current.nodes || [];
  const selectedInside = form.node && nodeNames.includes(form.node);
  const planNodeMissing = data?.plan_node && !(data.subscriptions || []).some((row) => row.nodes.includes(data.plan_node));
  const count = ui.el('span', {class: 'muted', 'aria-live': 'polite'});
  const subSelect = ui.select(
    subscriptions.map((row) => ({ value: row.uid, label: row.name + '（' + row.nodes.length + ' 个节点）' })),
    form.subscription,
    (value) => {
      form.subscription = value;
      nodesState.selectionNotice = '';
      form.node = '';
      form.search = '';
      form.regionManual = false;

      applyRegionHint(ctx, form.node);
      renderChoices(ctx);
    },
    { 'aria-label': '选择订阅' },
  );

  const search = ui.input(form.search, {
    type: 'search',
    placeholder: '搜索节点名称…',
    'aria-label': '搜索节点',
    oninput: (event) => { form.search = event.target.value; renderNodeList(ctx, count); },
  });

  listHost = document.createElement('div');
  listHost.className = 'node-list';
  listHost.setAttribute('role', 'radiogroup');
  listHost.setAttribute('aria-label', '选择精确节点');
  const region = selectedInside ? ui.field(form.regionAuto ? '出口地区（按节点名称预填，可修改）' : '出口地区',
    ui.select(regionOptions(), form.region, value => {
      form.region = value;
      form.regionAuto = null;
      form.regionManual = true;
      renderChoices(ctx);
      choicesHost.querySelector('#exit-region')?.focus();
    }, {id:'exit-region'})) : null;

  const ready = Boolean(selectedInside && form.region && !operationsBlocked(ctx));
  const start = ui.button(stateText(ctx), {
    variant: 'ink',
    icon: 'play',
    disabled: !ready,
    onClick: () => beginApply(ctx),
  });
  start.id = 'start-apply';

  const toolbar = ui.el('div', { class: 'choice-toolbar' }, search, count, reloadButton(ctx));
  const hint = !selectedInside && planNodeMissing
    ? ui.note('上次使用的节点已不在当前订阅中。请重新选择；本项目不会自动替换节点。', 'warn')
    : null;

  const missingHint = !hint && form.node && !selectedInside
    ? ui.note('原节点已失效，请在第 1 步重新选择。', 'warn')
    : null;
  const picker = ui.el('div', {class:'setup-picker'},
    step('1', '选择一个海外节点'),
    subscriptions.length > 1 ? ui.field('订阅', subSelect) : ui.el('p', {class:'muted', text:current.name}),
    nodesState.selectionNotice ? ui.note(nodesState.selectionNotice, 'warn') : hint,
    toolbar, listHost);
  const review = ui.el('div', {class:'setup-review'},
    step('2', '核对节点和地区'),
    selectedInside ? ui.el('strong', {class:'setup-node', text:form.node}) : missingHint,
    region,
    ui.el('span', {id:'apply-readiness-hint', class:'readiness-hint', 'aria-live':'polite',
      text:readinessHint(ctx, ready, selectedInside)}),
    start);
  choicesHost.replaceChildren(ui.el('div', {class:'setup-columns'}, picker, review));
  renderNodeList(ctx, count);
  renderImpact(ctx);
  updateStartButton(ctx);
}

function reloadButton(ctx) {
  return ui.button('重新读取订阅', {variant: 'secondary', size: 'small', icon: 'refresh', onClick: () => loadChoices(ctx)});
}

function matchNodes(nodes, search) {
  const query = search.trim().toLowerCase();
  return query ? nodes.filter(name => name.toLowerCase().includes(query)) : nodes;
}

function renderNodeList(ctx, count) {
  if (!listHost) return;
  const current = currentSubscription(ctx);
  const all = current?.nodes || [];
  const query = form.search.trim();
  const names = matchNodes(all, query);
  count.textContent = names.length + ' / ' + all.length + ' 个节点';
  if (!names.length) {
    listHost.replaceChildren(ui.el('p', { class: 'muted pad', text: query ? '没有匹配的节点。' : '这个订阅没有可直接选择的节点。' }));
    return;
  }
  const visible = names.slice(0, 800);
  const tabNode = visible.includes(form.node) ? form.node : visible[0];
  listHost.replaceChildren(...visible.map((name, index) => ui.el('button', {
    class: 'node-row' + (name === form.node ? ' selected' : ''),
    type: 'button', role: 'radio', 'aria-checked': String(name === form.node),
    tabindex: name === tabNode ? 0 : -1,
    title: name,
    onclick: () => selectNode(ctx, name),
    onkeydown: (event) => {
      let next;
      if (event.key === 'ArrowDown' || event.key === 'ArrowRight') next = (index + 1) % visible.length;
      else if (event.key === 'ArrowUp' || event.key === 'ArrowLeft') next = (index + visible.length - 1) % visible.length;
      else if (event.key === 'Home') next = 0;
      else if (event.key === 'End') next = visible.length - 1;
      else return;
      event.preventDefault();
      selectNode(ctx, visible[next]);
    },
  }, ui.el('span', { class: 'node-name', text: name }), name === form.node ? icon('check', 16) : icon('chevron', 14))));
  if (names.length > 800) {
    listHost.append(ui.el('p', { class: 'muted pad', text: '仅显示前 800 个节点，请用搜索缩小范围。' }));
  }
}

function selectNode(ctx, name) {
  nodesState.selectionNotice = '';
  const scroll = listHost.scrollTop;
  if (name !== form.node) form.regionManual = false;
  form.node = name;

  applyRegionHint(ctx, name);
  renderChoices(ctx);
  listHost.scrollTop = scroll;
  const selected = listHost.querySelector('[aria-checked="true"]');
  selected?.focus({preventScroll: true});
  selected?.scrollIntoView({block: 'nearest'});
}

function applyRegionHint(ctx, name) {
  if (form.regionManual) return;
  const hint = name ? nodesState.data?.regions?.[form.subscription]?.[name] : null;
  form.regionAuto = hint?.code ? hint : null;
  form.region = form.regionAuto?.code || '';
}

function readinessHint(ctx, ready, inside) {
  if (operationsBlocked(ctx)) return '当前有进行中或待恢复的操作';
  if (form.mode === 'single') {
    if (!form.node || !inside) return '请先在第 1 步选择节点。';
    if (!form.region) return '请选择节点所在的国家或地区。';
    return '下一步可以查看改动，确认后才会生效。';
  }
  if (form.mode === 'gistImport') {
    if (form.gistLoading) return '正在读取并校验 Secret Gist…';
    if (!form.gistToken && !savedGistProfile()) return '请粘贴 Secret Gist 链接并点击读取校验';
    if (form.gistToken) {
      if (!form.chainName.trim()) return '请填写配置名称';
      if (chainNameConflict()) return '该配置名称已被已有配置使用，请换一个名称';
    }
    if (!form.region) return '请选择节点所在的国家或地区。';
    if (!ready) return '请先读取有效的 Secret Gist 配置';
    return '核对出口后，下一步查看改动。';
  }
  const rows = (nodesState.data?.subscriptions || []).filter(r => !r.chain);
  if (form.mode !== 'staticDirect' && !hasFrontChoice(rows)) {
    return isStaticMode() && form.staticSaved ? '原前置节点已不可用，请切换「新建配置」重新设置' : '请先选择前置节点。';
  }
  if (isStaticMode() && !form.staticSaved) {
    const error = staticEndpointError();
    if (error) return error;
  } else if (form.mode === 'chain') {
    if (!rows.some(r => r.uid === form.subscription && r.nodes.includes(form.node))) return '请选择最终出口节点。';
    if (form.subscription === form.frontSubscription && form.node === form.frontNode) return '前置与后置不能选择同一节点';
  }
  if (!form.chainName.trim()) return '请填写配置名称';
  if (chainNameConflict()) return '该配置名称已被已有配置使用，请换一个名称，或在「已保存配置」中选择它';
  if (!form.region) return isStaticMode() ? '请选择代理商提供的 IP 所在地区。' : '请确认出口节点所在地区。';
  if (!ready) return '请补全上方配置项';
  return '核对出口后，下一步查看改动。';
}

function updateStartButton(ctx) {
  if (typeof document === 'undefined') return;
  const button = document.getElementById('start-apply');
  if (!button) return;
  const current = currentSubscription(ctx);
  const inside = Boolean(current && (current.nodes || []).includes(form.node));
  const ready = form.mode === 'single' ? Boolean(form.node && inside) : form.mode === 'gistImport' ? gistImportReady() : chainReady();
  const enabled = Boolean(form.region && ready && !operationsBlocked(ctx));
  button.disabled = !enabled;
  button.title = form.mode === 'single' && form.node && !inside ? '所选节点不在当前订阅中，请重新选择。' : '';
  const hint = document.getElementById('apply-readiness-hint');
  if (hint) {
    hint.textContent = readinessHint(ctx, ready, inside);
    hint.className = 'readiness-hint' + (enabled ? ' is-ready' : '');
  }
}

function stateText(ctx) {
  if (form.mode === 'gistImport' && form.gistReplaceUid) return '预览更新';
  return '下一步 · 查看改动';
}

function isStaticMode() {
  return form.mode === 'static' || form.mode === 'staticDirect';
}

function supportsMode(ctx) {
  if (form.mode === 'gistImport') return ctx.state.capabilities?.gist_import;
  if (form.mode === 'staticDirect') return ctx.state.capabilities?.static_direct;
  return form.mode === 'static' ? ctx.state.capabilities?.static_exit : ctx.state.capabilities?.managed_chain;
}

function proxyRoute(selection) {
  const exit = selection.static_exit?.ip || selection.exit_node || selection.name;
  return ['电脑', selection.direct ? '' : selection.front_node, exit, '目标网站'].filter(Boolean).join(' → ');
}

function savedStatic() {
  return nodesState.data?.subscriptions?.find(row => row.uid === form.staticSaved && !row.chain?.gist_import && row.chain?.static_exit &&
    Boolean(row.chain.direct) === (form.mode === 'staticDirect'));
}

function savedGistProfile() {
  return (nodesState.data?.subscriptions || []).find(row => row.uid === form.gistSaved && row.chain?.gist_import);
}

function gistImportReady() {
  if (form.gistLoading) return false;
  if (form.gistToken) {
    return Boolean(form.gistSummary && form.chainName.trim() && !chainNameConflict());
  }
  return Boolean(savedGistProfile());
}

// Match managed_chain.static_exit and Python 3.13 ipaddress for manual entries.
function publicIPv4(ip) {
  const parts = ip.split('.');
  if (parts.length !== 4 || !parts.every(p => /^(0|[1-9]\d{0,2})$/.test(p) && Number(p) < 256)) return false;
  const [a,b,c,d] = parts.map(Number);
  if (a === 192 && b === 0 && c === 0) return d === 9 || d === 10;
  return !(
    a === 0 || a === 10 || a === 127 || a >= 224 ||
    (a === 100 && b >= 64 && b <= 127) ||
    (a === 169 && b === 254) ||
    (a === 172 && b >= 16 && b <= 31) ||
    (a === 192 && (b === 168 || (b === 0 && c === 2))) ||
    (a === 198 && (b === 18 || b === 19 || (b === 51 && c === 100))) ||
    (a === 203 && b === 0 && c === 113)
  );
}

function staticEndpointError() {
  const {ip, port, protocol, username, password} = staticEndpoint();
  if (!publicIPv4(ip)) return '请填写有效的公网 IPv4 地址，不能使用内网或保留地址。';
  if (!/^[0-9]{1,5}$/.test(form.staticPort) || port < 1 || port > 65535) return '请填写有效端口（1–65535）';
  if (!['socks5','http','https'].includes(protocol)) return '请选择代理协议。';
  if (Boolean(username) !== Boolean(password)) return '代理用户名和密码需同时填写或同时留空';
  if (protocol !== 'socks5' && username.includes(':')) return 'HTTP 和 HTTPS 代理用户名不能包含冒号。';
  for (const [label, value] of [['用户名', username], ['密码', password]]) {
    if (/[\x00-\x1f\x7f\ud800-\udfff]/u.test(value)) return '代理' + label + '含有无效字符。';
    if (value.length > 255 || new TextEncoder().encode(value).length > 255) return '代理' + label + '不能超过 255 个 UTF-8 字节。';
  }
  return '';
}

function staticEndpoint() {
  return {protocol:form.staticProtocol,ip:form.staticIp.trim(),port:Number(form.staticPort),
    username:form.staticUser,password:form.staticPassword};
}

let gistRequest = null;

function cancelGistPreview() {
  gistRequest?.abort();
  gistRequest = null;
  form.gistLoading = false;
}

async function fetchGistPreview(ctx, { savedUid = '', privateOptions = {}, review = false } = {}) {
  if (form.gistLoading || operationsBlocked(ctx)) return;
  const url = form.gistUrl.trim();
  if (!savedUid && !url) {
    form.gistError = '请先粘贴 GitHub Secret Gist 链接。';
    renderChoices(ctx);
    return;
  }
  const request = new AbortController();
  const withGroups = Boolean(privateOptions.private_password || privateOptions.use_saved_private);
  let verified = false;
  gistRequest = request;
  form.gistLoading = true;
  form.gistError = '';
  renderChoices(ctx);
  try {
    const result = await ctx.api.post('/api/gist-import/preview',
      { ...(savedUid ? { saved_uid: savedUid } : { gist_url: url }), ...privateOptions },
      { timeout: withGroups ? 120000 : 60000, signal: request.signal });
    if (request !== gistRequest) return;
    if (withGroups && !result.summary?.private_groups)
      throw new Error('未确认私人配置，请关闭软件并用新版重新打开。');
    if (result.private_saved === false) ui.toast('未能记住密码，下次需重新输入。', 'warn');
    if (result.private_saved && savedUid && savedGistProfile()) savedGistProfile().chain.private_saved = true;
    form.gistToken = result.token;
    form.gistSummary = result.summary;
    verified = true;
    form.gistReplaceUid = result.replace_uid || savedUid || '';
    const existingName = savedUid ? savedGistProfile()?.chain?.name : '';
    form.chainName = existingName || result.summary?.default_name || '';

    const hint = result.summary?.region_hint;
    if (hint?.code) {
      form.region = hint.code;
      form.gistRegionSource = hint.source || 'name';
      form.regionAuto = hint.source === 'gist' ? null : hint;
      form.regionManual = false;
    } else {
      form.region = '';
      form.regionManual = false;
      form.regionAuto = null;
      form.gistRegionSource = '';
      form.regionAuto = null;
    }
  } catch (error) {
    if (request === gistRequest) form.gistError = error.message || '读取 Secret Gist 失败。';
  } finally {
    if (request === gistRequest) {
      gistRequest = null;
      form.gistLoading = false;
      renderChoices(ctx);
    }
  }
  if (review && verified && withGroups && form.mode === 'gistImport' && form.region && gistImportReady() &&
      (!ctx.page || ctx.page() === 'overview')) await beginApply(ctx);
}

let reviewing = false;

async function confirmApply(ctx, region, node, options, quick = false) {
  if (reviewing) return false;
  reviewing = true;
  const draft = {...form};
  const recorded = ctx.state.plan;
  const reviewedNodes = nodesState.data;
  const unchanged = () => quick
    ? ['node', 'subscription', 'region'].every(key => recorded?.[key] === ctx.state.plan?.[key])
    : reviewedNodes === nodesState.data && Object.keys(draft).every(key => draft[key] === form[key]);
  try {
    if (ctx.refreshManually && previewIsStale(ctx.state)) {
      ui.toast('正在读取本机设置，准备变更预览…', 'info');
      await ctx.refreshManually();
    }
    if ((!quick && nodesState.loading) || operationsBlocked(ctx) || !unchanged() || (ctx.page && ctx.page() !== 'overview')) return false;
    const preview = changePreview(ctx.state, region, node);
    if (!quick && draft.mode === 'gistImport' && draft.gistSummary?.private_groups)
      preview.warning = [preview.warning, privateSummary(draft.gistSummary.private_groups)].filter(Boolean).join(' ');
    const ok = await ctx.confirm({...options, title: '配置变更预览', preview,
      description: (options.staticExit ? '海外 TCP 使用静态 IP，海外 UDP 将被阻断。' : '') + '将更新分流和防火墙，关闭 IPv6、定位和自动校时，调整 Windows 地区、格式和时区，清理旧代理并设置浏览器 WebRTC 防护。',
      note: '请先保存工作。授权管理员权限后，重启 Clash 和自动验收时会短暂断网。严格防火墙会限制其他出站连接。节点故障时保留国内直连，内核停止时阻断公网。'});
    if (!ok) return false;
    if ((!quick && nodesState.loading) || !unchanged() || operationsBlocked(ctx)) {
      ui.toast('配置选择或操作状态已改变，请重新预览。', 'warn');
      return false;
    }
    return true;
  } finally {
    reviewing = false;
  }
}

async function beginApply(ctx) {
  if (!form.mode || nodesState.loading || nodesState.error || operationsBlocked(ctx)) return;
  if (form.mode !== 'single' && !supportsMode(ctx)) {
    ui.toast('请先退出并重新打开软件，加载链式代理功能。','warn');return;
  }
  if (!form.region) return;
  const staticMode = isStaticMode();
  const saved = staticMode ? savedStatic() : null;
  const region = form.region;
  let node = form.node;
  let subscription = form.subscription;
  let chain = null;
  if (form.mode === 'gistImport') {
    if (!gistImportReady()) return;
    if (form.gistToken) {
      const name = form.chainName.trim();
      const replaceUid = form.gistReplaceUid || '';
      const summary = form.gistSummary || {};
      const routeText = proxyRoute({
        name: summary.exit_label || name,
        direct: !summary.front_label,
        front_node: summary.front_label,
        static_exit: summary.udp_blocked ? { ip: summary.exit_label } : null,
      });
      const ok = await confirmApply(ctx, region, name, {
        staticExit: summary.udp_blocked,
        subtitle: name + ' · ' + routeText + ' · 最终出口 ' + region,
        items: IMPACT,
        noteType: 'warn',
        confirmText: '确认配置',
        requireCheck: '我已保存工作，确认开始配置。',
      });
      if (!ok) return;
      ctx.startJob({
        action: 'apply',
        node: name,
        subscription: replaceUid,
        region,
        gist_import: {
          token: form.gistToken,
          name,
          ...(replaceUid ? { replace_uid: replaceUid } : {}),
        },
        confirm: 'APPLY',
      });
      return;
    }
    const savedGist = savedGistProfile();
    if (!savedGist) return;
    const ok = await confirmApply(ctx, region, savedGist.chain.name, {
      staticExit: Boolean(savedGist.chain.static_exit),
      subtitle: savedGist.chain.name + ' · ' + proxyRoute(savedGist.chain) + ' · 最终出口 ' + region,
      items: IMPACT,
      noteType: 'warn',
      confirmText: '确认配置',
      requireCheck: '我已保存工作，确认开始配置。',
    });
    if (!ok) return;
    ctx.startJob({
      action: 'apply',
      node: savedGist.chain.name,
      subscription: savedGist.uid,
      region,
      confirm: 'APPLY',
    });
    return;
  }
  if (form.mode === 'single') {
    const selected = currentSubscription(ctx);
    if (selected?.uid !== subscription || !selected.nodes.includes(node)) return;
  } else {
    if (!chainReady()) return;
    chain = {name:form.chainName.trim()};
    const direct = form.mode === 'staticDirect';
    if (direct) chain.direct = true;
    else {
      Object.assign(chain,{front_subscription:form.frontSubscription,front_node:form.frontNode});
      if (form.frontGroup) chain.front_group = true;
    }
    if (staticMode) {
      if (saved) [subscription,node] = [saved.uid,saved.chain.name];
      else if (direct) [subscription,node] = ['',chain.name];
      else [subscription,node] = [form.frontSubscription,form.frontNode];
      chain.static_exit = saved ? saved.chain.static_exit : staticEndpoint();
    } else Object.assign(chain,{exit_subscription:subscription,exit_node:node});
  }
  const source = currentSubscription(ctx)?.name;
  const ok = await confirmApply(ctx, region, chain?.name || node, {
    staticExit: staticMode,
    subtitle: (chain ? chain.name+' · '+proxyRoute(chain) : [source,node].filter(Boolean).join(' / ')) +
      (chain?.static_exit ? ' · ' + (chain.static_exit.protocol || '').toUpperCase() + ' 端口 ' + (chain.static_exit.port || '—') : '') +
      ' · 出口 ' + (REGIONS.find(([code]) => code === region)?.[1] || region),
    items: IMPACT,
    noteType: 'warn',
    confirmText: '确认配置',
    requireCheck: '我已保存工作，确认开始配置。',
  });
  if (!ok) return;
  ctx.startJob({
    action: 'apply',
    node,
    subscription,
    region,
    ...(chain && !saved ? {chain} : {}),
    confirm: 'APPLY',
  });
}

function chainNameConflict() {
  const name = form.chainName.trim();
  if (!name) return false;
  const savedAll = (nodesState.data?.subscriptions || []).filter(row => row.chain);
  const matching = savedAll.filter(row => row.chain.name === name);
  if (!matching.length) return false;
  if (form.mode === 'gistImport') {
    if (form.gistReplaceUid) return matching.some(row => row.uid !== form.gistReplaceUid);
    if (form.gistSaved && !form.gistToken) {
      const picked = savedGistProfile();
      return !(picked && picked.chain.name === name);
    }
    return true;
  }
  if (isStaticMode()) {
    const picked = savedStatic();
    return !(picked && picked.chain.name === name);
  }
  return !matching.some(row => !row.chain.static_exit && !row.chain.direct && !row.chain.gist_import &&
    row.chain.front_subscription === form.frontSubscription &&
    row.chain.front_node === form.frontNode &&
    Boolean(row.chain.front_group) === form.frontGroup &&
    row.chain.exit_subscription === form.subscription &&
    row.chain.exit_node === form.node);
}

function chainReady() {
  const rows=(nodesState.data?.subscriptions || []).filter(r=>!r.chain);
  if (!form.chainName.trim() || chainNameConflict()) return false;
  if (form.mode !== 'staticDirect' && !hasFrontChoice(rows)) return false;
  if (isStaticMode()) {
    if (form.staticSaved) return Boolean(savedStatic());
    return !staticEndpointError();
  }
  return rows.some(r=>r.uid===form.subscription && r.nodes.includes(form.node)) &&
    !(form.subscription===form.frontSubscription && form.node===form.frontNode);
}

function privateSummary(info) {
  return '临时直连新增 ' + info.added + ' 组，更新 ' + info.updated + ' 组，合并后开启 ' +
    info.enabled + ' 组。' + (info.switches ? '沿用源电脑开关。' : '保留已有开关，新分组默认关闭。');
}

function renderGistImportChoices(ctx) {
  const saved = (nodesState.data?.subscriptions || []).filter(row => row.chain?.gist_import);
  const picked = savedGistProfile();
  const setField = (key, value) => {
    form[key] = value;
    renderImpact(ctx);
    updateStartButton(ctx);
  };
  const savedPicker = ui.field('导入来源', ui.select([
    { value: '', label: '新建：从 Secret Gist 导入' },
    ...saved.map(row => ({
      value: row.uid,
      label: row.chain.name + (row.chain.gist_hint ? '（' + row.chain.gist_hint + '）' : ''),
    })),
  ], picked?.uid || '', value => {
    cancelGistPreview();
    const row = saved.find(item => item.uid === value);
    if (row) loadGistSelection(ctx, row.chain, row.uid);
    else {
      form.gistSaved = '';
      form.gistToken = '';
      form.gistSummary = null;
      form.gistError = '';
      form.gistReplaceUid = '';
      form.gistRegionSource = '';
      form.chainName = '';
      form.region = '';
      form.regionAuto = null;
      form.regionManual = false;
    }
    renderChoices(ctx);
  }));

  const urlInput = !picked ? ui.input(form.gistUrl, {
    disabled: form.gistLoading,
    type: 'url',
    autocomplete: 'off',
    placeholder: '粘贴另一台电脑复制的链接',
    'aria-label': 'Secret Gist 链接',
    oninput: event => {
      form.gistUrl = event.target.value;
      fetchBtn.disabled = !form.gistUrl.trim() || operationsBlocked(ctx);
    },
  }) : null;
  let switches = false;
  let remember = false;
  const password = ui.input('', {type: 'password', autocomplete: 'off', disabled: form.gistLoading,
    placeholder: '输入源电脑设置的同步密码', oninput: () => {
      const review = choicesHost.querySelector('.setup-review');
      if (review) review.hidden = Boolean(password.value);
    }});
  const readGist = () => {
    if ((switches || remember) && !password.value) {
      ui.toast('请先填写私人配置同步密码。', 'warn');
      return;
    }
    if (!picked && !form.gistUrl.trim()) {
      ui.toast('请先粘贴 GitHub Secret Gist 链接。', 'warn');
      return;
    }
    const privateOptions = password.value ? {private_password: password.value, restore_switches: switches,
      remember_private: remember} : {};
    password.value = '';
    return fetchGistPreview(ctx, {savedUid: picked?.uid || '', privateOptions, review: true});
  };
  const fetchBtn = !picked ? ui.button(form.gistLoading ? '正在读取…' : '读取并校验配置', {
    variant: 'ink',
    loading: form.gistLoading,
    disabled: !form.gistUrl.trim() || form.gistLoading || operationsBlocked(ctx),
    onClick: readGist,
  }) : null;
  if (fetchBtn) fetchBtn.id = 'fetch-gist-import';

  const refetchBtn = picked && picked.chain.has_saved_gist ? ui.button(form.gistLoading ? '正在拉取…' : '从原 Secret Gist 重新拉取最新节点', {
    variant: 'secondary',
    size: 'small',
    loading: form.gistLoading,
    disabled: form.gistLoading || operationsBlocked(ctx),
    onClick: readGist,
  }) : null;
  if (refetchBtn) refetchBtn.id = 'refetch-gist-import';
  const fastImport = picked?.chain.private_saved && refetchBtn && !form.gistSummary ?
    ui.el('div', {class: 'choice-foot-left'},
      ui.button('一键导入订阅和私人配置', {variant:'ink', disabled:form.gistLoading || operationsBlocked(ctx),
        onClick: () => fetchGistPreview(ctx, {savedUid:picked.uid, privateOptions:{use_saved_private:true}, review:true})}),
      ui.button('忘记导入密码', {variant:'ghost', disabled:form.gistLoading || operationsBlocked(ctx),
        onClick: async () => {
          try {
            await ctx.api.post('/api/forget-private', {saved_uid:picked.uid});
            picked.chain.private_saved = false;
            renderChoices(ctx);
            ui.toast('已移除本机导入密码。', 'ok');
          } catch (error) { ui.toast(error.message, 'warn'); }
        }})) : null;

  const privateFields = (!picked || refetchBtn) && !form.gistSummary ? ui.el('div', {class: 'stack'},
    ui.field('Windows 私人配置同步密码（可选）', password,
      '填写密码后点击读取或重新拉取，直接进入合并预览。本机独有分组保留。'),
    ui.checkbox(false, '用 Windows 记住密码和开关选择，下次一键导入', value => { remember = value; },
      {disabled: form.gistLoading}),
    ui.checkbox(false, '同时恢复源电脑的直连开关（新分组默认关闭）', value => { switches = value; },
      {disabled: form.gistLoading})) : null;
  const summary = form.gistSummary;
  const activeRoute = summary ? proxyRoute({
    name: summary.exit_label || summary.default_name,
    direct: !summary.front_label,
    front_node: summary.front_label,
    static_exit: summary.udp_blocked ? { ip: summary.exit_label } : null,
  }) : picked ? proxyRoute(picked.chain) : '';

  const regionSelect = (summary || picked) ? ui.field('最终出口地区', ui.select(regionOptions(), form.region, value => {
    form.region = value;
    form.regionManual = Boolean(value);
    form.regionAuto = null;
    form.gistRegionSource = '';
    if (regionBadge) regionBadge.hidden = true;
    renderImpact(ctx);
    updateStartButton(ctx);
  }, { 'aria-label': '最终出口地区' }), '将按所选地区设置系统国家、区域格式和时区；完整网络验收会核对实际出口。') : null;

  const regionBadge = form.regionManual ? ui.pill('手动选择', 'neutral')
    : form.gistRegionSource === 'gist' ? ui.pill('来自 Gist 记录 ' + form.region, 'ok')
    : form.regionAuto ? ui.pill('自动识别 ' + form.regionAuto.code, 'ok') : null;

  const nameInput = summary ? ui.field('配置名称', ui.input(form.chainName, {
    placeholder: '请输入配置名称',
    'aria-label': '导入配置名称',
    oninput: event => setField('chainName', event.target.value),
  })) : null;

  const restart = () => {
    if (picked) loadGistSelection(ctx, picked.chain, picked.uid);
    else {
      form.gistToken = ''; form.gistSummary = null; form.gistReplaceUid = '';
      form.region = ''; form.regionAuto = null; form.regionManual = false;
      form.gistRegionSource = ''; form.chainName = '';
    }
    renderChoices(ctx);
  };
  const source = !summary && ui.el('div', {class:'setup-picker'},
    step(1, picked ? '使用已保存的配置或拉取更新' : '粘贴 Secret Gist 链接'),
    !picked ? ui.field('链接', urlInput, '支持 Gist 页面地址或 android-clash-meta.yaml 的 Raw 地址。') : null,
    fastImport,
    privateFields ? ui.disclosure({title:fastImport ? '更换密码或只更新节点' : '同时导入私人配置（可选）',
      key:'gist-private-options'}, privateFields, fastImport ? refetchBtn : null) : null,
    !picked ? fetchBtn : fastImport ? null : refetchBtn ||
      ui.note('没有保存原链接。要更新节点，请选择新建导入并粘贴链接。','neutral'));
  choicesHost.replaceChildren(...[
    saved.length ? savedPicker : null,
    source,
    summary ? ui.el('div',{class:'chain-toolbar'},step(1,'已读取配置'),
      ui.button('重新选择导入内容',{variant:'secondary',onClick:restart})) : null,
    form.gistLoading ? ui.el('div', { class: 'choice-foot-left' },
      ui.el('span', { role: 'status', text: '正在读取并校验配置，每个文件最多等待 45 秒。' }),
      ui.button('取消等待', { variant: 'secondary', onClick: () => {
        cancelGistPreview();
        renderChoices(ctx);
      } })) : null,
    form.gistError ? ui.note(form.gistError, 'bad') : null,
    summary?.private_groups ? ui.note(privateSummary(summary.private_groups) +
      ' 导入分组包括 ' + summary.private_groups.names.join('、'), 'warn') : null,
    (summary || picked) && !form.gistLoading ? ui.el('div',{class:'setup-review'},
      step(2, summary ? '核对导入的节点和地区' : '核对本机保存的节点和地区'),
      ui.el('div',{class:'choice-foot-left'},
        ui.el('strong',{text:summary?.topology_label || picked?.chain.name}), regionBadge,
        (summary ? summary.udp_blocked : picked?.chain.static_exit) ? ui.pill('海外 UDP 阻断','warn') : null),
      activeRoute ? ui.el('p', {class:'route-preview', text:activeRoute}) : null,
      ui.el('div', {class:'choice-grid'}, nameInput, regionSelect),
      reviewFooter(ctx, gistImportReady())) : null,
  ].filter(Boolean));
  renderImpact(ctx);
  updateStartButton(ctx);
}

function renderChainChoices(ctx) {
  const staticMode = isStaticMode();
  const direct = form.mode === 'staticDirect';
  const rows=(nodesState.data?.subscriptions || []).filter(r=>!r.chain);
  const getSub=uid=>rows.find(r=>r.uid===uid);
  if (rows.length === 1 && !form.staticSaved) {
    if (!direct && !form.frontSubscription && !form.frontNode) form.frontSubscription = rows[0].uid;
    if (!staticMode && !form.subscription && !form.node) form.subscription = rows[0].uid;
  }
  if (!form.nameEdited && !form.staticSaved && (!form.chainName || chainNameConflict())) {
    const base = direct ? '静态出口' : staticMode ? '静态链式' : '双节点';
    const used = new Set((nodesState.data?.subscriptions || []).flatMap(row =>
      [row.name, row.chain?.name, ...(row.nodes || []), ...(row.front_groups || [])]));
    let index = 1;
    while (used.has(base + ' ' + index)) index++;
    form.chainName = base + ' ' + index;
  }
  const name=ui.input(form.chainName,{placeholder:'输入配置名称', 'aria-label':'配置名称',
    oninput:event=>{form.nameEdited=true;setField('chainName',event.target.value);}});
  const subOptions=[{value:'',label:'请选择原订阅'},...rows.map(r=>({value:r.uid,label:r.name}))];
  const picker=(label,side)=>{
    const front=side==='front';const uid=front?form.frontSubscription:form.subscription;
    const node=front?form.frontNode:form.node;
    const searchKey=front?'frontSearch':'exitSearch';
    const row=getSub(uid);
    const groups=front ? row?.front_groups || [] : [];
    const all=[...(row?.nodes || []),...groups];
    const available=front && node ? hasFrontChoice(rows) : all.includes(node);
    const count=ui.el('span',{class:'muted small','aria-live':'polite'});
    const control=ui.select([],node,value=>{
      if(front){form.frontNode=value;form.frontGroup=groups.includes(value);}else{if(value!==form.node)form.regionManual=false;form.node=value;applyRegionHint(ctx,value);}
      renderChoices(ctx);
      choicesHost.querySelector?.('#hop-'+side)?.focus();
    }, {id:'hop-'+side,'aria-label':label+'节点'});
    function updateChoices() {
      const results=matchNodes(all,form[searchKey]);
      count.textContent=results.length+' / '+all.length+' 项';
      const names=results.slice(0,800);
      if(all.includes(node) && !names.includes(node)) names.unshift(node);
      control.replaceChildren(
        ui.el('option',{value:'',text:!uid?'先选择订阅':results.length?(groups.length?'请选择节点或自动组':'请选择精确节点'):'没有匹配项'}),
        ...names.map(name=>ui.el('option',{value:name,text:groups.includes(name)?name+'（自动组）':name})));
      control.value=available?node:'';
      control.disabled=!names.length;
      if(results.length>800)count.textContent+=' · 请进一步缩小搜索范围';
    }
    const search=ui.input(form[searchKey],{type:'search',placeholder:'搜索节点名称…',
      'aria-label':'搜索'+label+'节点',disabled:!all.length,
      oninput:event=>{form[searchKey]=event.target.value;updateChoices();}});
    updateChoices();
    return ui.el('div',{class:'setup-picker hop-picker'},
      step(front ? 1 : 2, front ? '选择前置节点' : '选择最终出口节点'),
      rows.length === 1 && row ? ui.el('p',{class:'muted',text:row.name}) : ui.field('订阅',ui.select(subOptions,uid,value=>{
        if(front){form.frontSubscription=value;form.frontNode='';form.frontGroup=false;}else{form.subscription=value;form.node='';form.regionManual=false;applyRegionHint(ctx,'');}
        form[searchKey]='';
        renderChoices(ctx);
        choicesHost.querySelector?.('#hop-'+side)?.focus();
      })),
      ui.el('div',{class:'field'},all.length ? search : null,ui.field(front ? '前置节点' : '出口节点',control),
        all.length ? count : row ? ui.note('该订阅没有可选节点，请更换订阅。','warn') : null,
        node && !available ? ui.note('原选项已不可用，请重新选择。','warn') : null));
  };
  const setField = (key,value) => {
    form[key]=value;
    if (key === 'staticIp') preview.textContent = route();
    renderImpact(ctx);
    updateStartButton(ctx);
  };
  const saved=(nodesState.data?.subscriptions || []).filter(row=>row.chain && !row.chain.gist_import &&
    Boolean(row.chain.static_exit) === staticMode && Boolean(row.chain.direct) === direct);
  const selected=staticMode ? savedStatic() : saved.find(row=>row.chain.name===form.chainName &&
    row.chain.front_subscription===form.frontSubscription && row.chain.front_node===form.frontNode &&
    Boolean(row.chain.front_group)===form.frontGroup &&
    row.chain.exit_subscription===form.subscription && row.chain.exit_node===form.node);
  const savedPicker=ui.field('已保存配置',ui.select([{value:'',label:'新建配置'},...saved.map(row=>({value:row.uid,label:row.chain.name}))],selected?.uid || '',value=>{
    const row=saved.find(row=>row.uid===value);
    if(row)loadChainSelection(ctx,row.chain,row.uid);
    else {
      form.nameEdited=false;form.chainName='';form.frontSubscription='';form.frontNode='';form.frontGroup=false;
      form.subscription='';form.node='';form.region='';form.regionAuto=null;form.regionManual=false;
      form.frontSearch='';form.exitSearch='';
      form.staticSaved='';form.staticIp='';form.staticPort='';form.staticUser='';form.staticPassword='';
    }
    renderChoices(ctx);
  }));
  const field=(label,key,attrs={})=>ui.field(label,ui.input(form[key],{
    ...attrs,oninput:event=>setField(key,event.target.value),
  }));
  const pasteEndpoint = event => {
    const text = event.clipboardData?.getData('text/plain')?.trim() || '';
    const match = /^(?:(socks5|https?):\/\/)?(\d{1,3}(?:\.\d{1,3}){3}):(\d{1,5})$/i.exec(text);
    if (!match) {
      if (text.includes(':') || text.includes('@')) {
        event.preventDefault();
        ui.toast('请只粘贴 IP:端口，账号和密码请分开填写。','warn');
      }
      return;
    }
    event.preventDefault();
    if (match[1]) form.staticProtocol = match[1].toLowerCase();
    form.staticIp = match[2];
    form.staticPort = match[3];
    renderChoices(ctx);
    choicesHost.querySelector('#static-address')?.focus();
  };
  const endpoint = staticMode && !selected ? ui.el('div',{class:'setup-picker hop-picker'},
    step(direct ? 1 : 2, '填写静态代理'),
    field('公网静态 IPv4','staticIp',{id:'static-address',placeholder:'支持粘贴 IP:端口',onpaste:pasteEndpoint,autocomplete:'off'}),
    ui.el('div',{class:'choice-grid'},
      ui.field('协议',ui.select([{value:'socks5',label:'SOCKS5'},{value:'http',label:'HTTP'},
        {value:'https',label:'HTTPS'}],form.staticProtocol,value=>setField('staticProtocol',value))),
      field('端口','staticPort',{inputmode:'numeric',maxlength:5,placeholder:'例如 1080'})),
    ui.disclosure({title:'需要账号和密码？',key:'static-login-'+form.mode,open:Boolean(form.staticUser || form.staticPassword)},
      field('代理用户名','staticUser',{autocomplete:'off'}),
      field('代理密码','staticPassword',{type:'password',autocomplete:'new-password'}))
  ) : null;
  const showPickers = !staticMode || !selected;
  const route = () => proxyRoute({front_node:direct ? '' : form.frontNode || '前置节点',
    exit_node:staticMode ? selected?.chain.static_exit.ip || (/^[\d.]+$/.test(form.staticIp.trim()) && form.staticIp.trim()) || '静态 IP' : form.node || '出口节点'});
  const preview = ui.el('p',{class:'route-preview',text:route()});
  const region = ui.field(staticMode ? '静态 IP 所在地区' : '最终出口地区',
    ui.select(regionOptions(),form.region,value=>{
      form.region=value;form.regionManual=true;form.regionAuto=null;
      renderChoices(ctx);
      choicesHost.querySelector('#chain-region')?.focus();
    },{id:'chain-region'}));
  const review = ui.el('div',{class:'setup-review'},
    step(showPickers ? (direct ? 2 : 3) : 1, showPickers ? '核对出口和名称' : '核对出口地区'),
    preview,
    ui.el('div',{class:'choice-grid'},region,showPickers ? ui.field('配置名称（可修改）',name) : null),
    staticMode ? ui.el('span',{class:'muted small',text:'海外 TCP 使用静态 IP，海外 UDP 将被阻断。'}) : null,
    reviewFooter(ctx,chainReady()));
  choicesHost.replaceChildren(...[
    saved.length || !direct ? ui.el('div',{class:'chain-toolbar'},saved.length ? savedPicker : null,
      !direct ? reloadButton(ctx) : null) : null,
    nodesState.selectionNotice ? ui.note(nodesState.selectionNotice,'warn') : null,
    staticMode && !direct && selected && !hasFrontChoice(rows)
      ? ui.note('原前置节点已失效，请选择「新建配置」重新设置。','warn') : null,
    !direct && !rows.length ? ui.note('请先在 Clash Verge 导入订阅，再点「重新读取订阅」。','warn') : null,
    showPickers ? ui.el('div',{class:'choice-grid hop-grid'},
      direct ? endpoint : picker('前置（第一跳）','front'),
      direct ? review : staticMode ? endpoint : picker('后置 / 最终出口（第二跳）','exit')) : null,
    direct && showPickers ? null : review,
  ].filter(Boolean));
  renderImpact(ctx);
  updateStartButton(ctx);
}

async function quickReapply(ctx) {
  if (operationsBlocked(ctx)) return;
  const plan = ctx.state.plan || {};
  if (!plan.node) return;
  const ok = await confirmApply(ctx, plan.region || 'SG', plan.node, {
    staticExit: Boolean(plan.chain?.static_exit),
    subtitle: plan.node + ' · 出口 ' + (plan.region || 'SG'),
    items: IMPACT,
    confirmText: '重新配置',
    requireCheck: '确认重新配置。',
  }, true);
  if (!ok) return;
  ctx.startJob({
    action: 'apply',
    node: plan.node,
    subscription: plan.subscription || '',
    region: plan.region || 'SG',
    confirm: 'APPLY',
  });
}
