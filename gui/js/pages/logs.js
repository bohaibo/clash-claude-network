import { icon } from '../icons.js';
import * as ui from '../ui.js';

export function render(ctx) {
  const state = ctx.state;
  const root = document.createElement('div');
  root.className = 'stack';
  root.append(ui.pageHeader({
    title: '日志与验证',
    actions: [
      ui.button('打开记录文件夹', { variant: 'ghost', icon: 'folder', onClick: () => reveal(ctx) }),
    ],
  }));
  const tun = state.operation?.pending_tun || [];
  if (tun.length) root.append(ui.card({title: tun.some(row => row.kind) ? '故障演练待恢复' : 'TUN 演练待恢复'},
    ui.note('演练恢复尚未完成，其他操作已暂时暂停。请等待自动恢复，或查看下方目录记录。', 'bad'),
    ...tun.map(row => ui.el('section', {}, ui.kv([['记录', row.id], ['阶段', ({'node-outage': '节点故障', 'core-exit': '停核'})[row.kind] || 'TUN 关闭'], ['状态', row.status === 'failed' ? '已报告恢复失败' : row.status === 'interrupted' ? '看护已停止，恢复尚未确认' : '恢复尚未确认'], ['本地目录', '.local/tun-drills/' + row.id]]),
      ui.el('div', {class: 'page-actions'},
        ui.button('打开本次记录', {variant: 'secondary', onClick: () => reveal(ctx, row.id)}),
        row.status === 'failed' && row.retryable === false && !row.kind ? ui.el('span', {class: 'muted small', text: '该记录缺少原活动配置，无法安全重试。'}) : null,
        (row.retryable ?? row.status === 'failed') ? ui.button('重试本次恢复', {variant: 'ink', disabled: ctx.busy,
          onClick: () => retryDrill(ctx, row.id)}) : null)))));
  root.append(lastRunCard(ctx));
  if (state.verification?.available || state.last_run?.action) root.append(verificationCard(ctx));
  const inline = document.createElement('div');
  inline.id = 'log-inline';
  inline.dataset.preserveKey = 'open-log';
  inline.className = 'log-inline';
  inline.tabIndex = -1;
  root.append(logListCard(ctx, inline));
  if (state.reconfigure_runs?.length) root.append(reconfigureCard(ctx));
  root.append(ui.disclosure({title:'存储清理与性能记录',key:'logs-storage'}, maintenanceCard(ctx)));
  return root;
}

const storage = { data: null, preview: null, days: 30, category: 'performance', action: '',
  busy: false, message: '', tone: 'info' };

function refreshStorage(ctx) {
  const host = document.getElementById('local-maintenance');
  if (host) host.replaceWith(maintenanceCard(ctx));
}

function cleanupBlocked(ctx) {
  const op = ctx.state.operation || {};
  return Boolean(ctx.busy || op.job || op.settings_busy || ui.recoveryLabel(op));
}

async function maintain(ctx, action) {
  if (storage.busy || (action === 'clean' && cleanupBlocked(ctx))) return;
  const preview = storage.preview;
  if (action === 'clean' && !preview?.token) return;
  storage.busy = true;
  storage.message = '';
  refreshStorage(ctx);
  try {
    if (action === 'clean') {
      const ok = await ctx.confirm({
        title: '永久删除预览中的文件？',
        description: '仅清理本次列出的 ' + preview.files.length + ' 个文件，共 ' + ui.formatBytes(preview.size) + '。删除后无法从回收站还原。',
        note: '已保留首次基线、全部快照、恢复事务和配置文件。若候选内容改变，需重新预览。',
        danger: true, confirmText: '确认永久删除', requireCheck: '我已检查文件清单，确认删除。',
      });
      if (!ok || cleanupBlocked(ctx)) return;
    }
    storage.preview = null;
    const request = payload => ctx.api.post('/api/maintenance', payload, {timeout: 120000});
    if (action === 'preview') {
      storage.preview = await request({action, category:storage.category, days:storage.days});
    } else {
      if (action === 'clean') {
        const result = await request({action, token:preview.token, confirm:'CLEAN'});
        storage.message = '已删除 ' + result.count + ' 个文件，共 ' + ui.formatBytes(result.size) +
          (result.incomplete ? '。部分文件变化或被占用，已停止，请重新预览。' : '。');
        storage.tone = result.incomplete ? 'warn' : 'ok';
        storage.data = null;
        ctx.refresh?.();
      }
      storage.data = await request({action:'inspect'});
      if (!storage.data.performance.rows.some(row => row.action === storage.action)) storage.action = '';
    }
  } catch (error) {
    storage.message += error.message || '本地维护未完成，请重新扫描。';
    storage.tone = 'bad';
  } finally {
    storage.busy = false;
    refreshStorage(ctx);
  }
}

function timingPanel(ctx, perf) {
  const actions = [...new Set(perf.rows.map(row => row.action))];
  const rows = perf.rows.filter(row => !storage.action || row.action === storage.action);
  const time = ms => ms < 1000 ? Number(ms.toFixed(1)) + ' ms' : (ms / 1000).toFixed(2) + ' 秒';
  const max = rows[0]?.mean || 1;
  return ui.el('section', {class:'storage-section'},
    ui.el('div', {class:'storage-heading'},
      ui.el('h3', {text:'性能统计'}),
      actions.length ? ui.select([{value:'',label:'全部操作'}, ...actions.map(value=>({value,label:value}))],
        storage.action, value=>{storage.action=value;refreshStorage(ctx);},
        {'aria-label':'按操作筛选性能统计',disabled:storage.busy}) : null),
    ui.el('p', {class:'muted small', text:'样本覆盖 ' + perf.operations + ' 个操作编号、' + perf.samples +
      ' 条阶段记录。按平均耗时排序，P95 表示 95% 的样本耗时不超过该值。并行和嵌套阶段不能相加。'}),
    perf.invalid || perf.limited ? ui.note('已跳过 ' + perf.invalid + ' 条无效记录或不可读文件。统计最多读取最近 500 个文件和 20,000 条记录。','warn') : null,
    rows.length ? ui.el('div', {class:'timing-scroll',tabindex:'0'},
      ui.el('table', {class:'timing-table','aria-label':'本机阶段耗时和失败率'},
        ui.el('thead', {},ui.el('tr',{},['操作与阶段','样本','平均耗时','P95','失败率','取消'].map(text=>ui.el('th',{scope:'col',text})))),
        ui.el('tbody', {},rows.map(row=>ui.el('tr',{},
          ui.el('th',{scope:'row'},ui.el('span',{text:row.stage}),ui.el('small',{text:row.action})),
          ui.el('td',{text:String(row.count)}),
          ui.el('td',{},time(row.mean),ui.el('div',{class:'timing-track'},
            ui.el('div',{style:{width:(100*row.mean/max)+'%'}}))),
          ui.el('td',{text:time(row.p95)}),
          ui.el('td',{class:row.failed ? 'bad-text' : '',text:(100*row.failed/row.count).toFixed(1)+'%'}),
          ui.el('td',{text:String(row.cancelled)})))))) :
      ui.el('p',{class:'muted',text:'暂无可用的耗时记录。正常执行操作后可重新扫描。'}));
}

function maintenanceCard(ctx) {
  const {data, preview, busy} = storage;
  const reset = changes => {
    Object.assign(storage, changes, {preview:null, message:''});
    refreshStorage(ctx);
  };
  const card = ui.card({title:'本地存储与性能', subtitle:'按需扫描 .local 目录，不会自动删除文件。',
    actions:ui.button(busy ? '处理中…' : data ? '重新扫描' : '扫描本地存储',
      {variant:'secondary',icon:'refresh',disabled:busy,onClick:()=>maintain(ctx,'inspect')})},
    storage.message ? ui.note(storage.message,storage.tone) : null,
    data ? [
      ui.el('div',{class:'storage-heading'},ui.el('h3',{text:'文件总量 · '+ui.formatBytes(data.total)}),
        ui.el('span',{class:'muted small',text:'跳过链接、不可读等项目 '+data.skipped+' 个'})),
      ui.el('div',{class:'storage-grid'},data.categories.map(item=>ui.el('div',{class:'storage-row'},
        ui.el('span',{text:item.label}),ui.el('strong',{text:ui.formatBytes(item.size)}),
        ui.el('span',{class:'muted small',text:item.count+' 个文件'+(item.cleanable?'':' · 仅统计')})))),
      ui.el('section',{class:'storage-section'},
        ui.el('h3',{text:'按时间清理'}),
        ui.el('div',{class:'storage-controls'},
          ui.field('清理类别',ui.select(data.categories.filter(item=>item.cleanable).map(item=>({
            value:item.key,label:item.key==='jobs'?'已结束任务的控制台日志':item.label
          })),storage.category,category=>reset({category}),{disabled:busy})),
          ui.field('保留最近',ui.select([7,30,90,180].map(n=>({value:String(n),label:n+' 天'})),
            String(storage.days),v=>reset({days:Number(v)}),{disabled:busy})),
          ui.button('预览清理',{variant:'secondary',disabled:busy,onClick:()=>maintain(ctx,'preview')})),
        ui.el('p',{class:'muted small',text:'仅列出可识别的旧文件。保留全部快照、恢复记录、当前会话的安装包和任务状态。清理性能记录会缩小统计样本。'}),
        cleanupBlocked(ctx) ? ui.note('有操作或恢复待完成，暂时只能扫描和预览。','warn') : null,
        preview ? [
          ui.el('strong',{text:'本次可清理 '+preview.files.length+' 个文件 · '+ui.formatBytes(preview.size)}),
          preview.skipped || preview.limited ? ui.note('已跳过 '+preview.skipped+' 个链接、异常或不可读项目。每次最多列出 198 个文件。','info') : null,
          preview.files.length ? [
            ui.el('ul',{class:'storage-files',tabindex:'0','aria-label':'将永久删除的文件'},
              preview.files.map(file=>ui.el('li',{},ui.el('code',{text:file.name}),ui.el('span',{text:ui.formatBytes(file.size)})))),
            ui.el('div',{class:'page-actions'},ui.button('取消预览',{variant:'secondary',disabled:busy,onClick:()=>reset({})}),
              ui.button('清理所列文件',{variant:'danger',disabled:busy || cleanupBlocked(ctx),onClick:()=>maintain(ctx,'clean')})),
          ] : null,
        ] : null),
      timingPanel(ctx,data.performance),
    ] : null);
  card.id = 'local-maintenance';
  return card;
}

function lastRunCard(ctx) {
  const run = ctx.state.last_run || {};
  const tone = run.success ? 'ok' : run.error || run.status === 'partial' ? 'bad' : 'neutral';
  return ui.card({ title: '上次操作', actions: run.action ? ui.badge(run.success ? '成功' : '未完成', tone) : null },
    run.action ? ui.kv([
      ['动作', actionName(run.action)],
      ...(run.status ? [['状态', run.status]] : []),
    ]) : ui.empty('还没有操作记录', '从「一键配置」开始，或在此查看上次运行结果。'),
    run.error ? ui.note(run.error + '。详情见 .local/last-error.log 或对应操作日志。', 'bad') : null);
}

function verificationCard(ctx) {
  const verification = ctx.state.verification || {};
  if (!verification.available) {
    return ui.card({ title: '网络验收', help: '一键配置完成后自动验收，也可在「网络环境」手动运行完整网络验收。' }, ui.el('p', { class: 'muted', text: '还没有验收记录' }));
  }
  const coverage = verification.coverage;
  const complete = coverage === 'full-network';
  return ui.disclosure({ title: ui.verificationLabel(verification), key: 'logs-verification', open: !verification.success || !complete },
    !complete ? ui.note('此记录不代表完整网络验收。' + (coverage === 'connectivity' ? '仅检查连通性，未进行完整故障演练。' : '请核对已测试与缺失阶段。'), 'warn') : null,
    ui.el('div', { class: 'verification-head' },
      ui.el('span', { class: 'muted', text: '记录时间 ' + ui.formatTime(verification.time) + ' · ' + ui.verificationRelation(ctx.state) }),
      verification.egress?.country ? ui.pill(verification.egress.country + ' · ' + (verification.egress.city || ''), 'neutral') : null),
    ui.el('div', { class: 'check-grid' }, (verification.checks || []).map((check) => ui.el('div', { class: 'check-item' },
      ui.el('span', { class: 'check-mark ' + ui.statusTone(check.status) }, check.status === 'passed' ? icon('check', 14) : check.status === 'failed' ? icon('close', 14) : icon('info', 14)),
      ui.el('div', {}, ui.el('strong', { text: check.title }), ui.el('small', { text: ui.statusText(check.status) }))))),
    ui.kv((verification.stages || []).map(stage => [stage.title || stage.id, !stage.tested ? '未测试' : stage.success ? '通过' : stage.status === 'unverified' ? '未验证' : '未通过'])),
    ...(verification.not_tested || []).map(text => ui.note('未测试：' + text, 'info')),
    ui.el('p', { class: 'muted small', text: '详细探测记录保存在本地 .local 目录。' }));
}

function logListCard(ctx, inline) {
  const files = ctx.state.log_files || [];
  let listArea;
  if (files.length) {
    const isErrorFile = file => file.kind ? file.kind === 'error' : /error|stderr/i.test(file.name || '');
    const errorFiles = files.filter(isErrorFile);
    const routineFiles = files.filter(file => !isErrorFile(file));
    const host = ui.el('div', { class: 'stack' });
    const makeRow = (file, active, isError) => ui.el('button', {
      class: 'log-row', type: 'button', 'data-log-name': file.name,
      'aria-pressed': String(Boolean(active && active === file.name)),
      onclick: () => ctx.showLog(file.name),
    },
    ui.el('span', { class: 'log-icon' }, isError ? ui.el('span', { class: 'status-dot bad', 'aria-hidden': 'true' }) : icon('list', 16)),
    ui.el('span', { class: 'log-name', text: file.label ? file.label + ' · ' + file.name : file.name }),
    ui.el('span', { class: 'muted', text: ui.formatBytes(file.bytes) }),
    ui.el('span', { class: 'muted', text: ui.relativeTime(file.time) }),
    icon('chevron', 14));
    const renderRows = (query = '') => {
      const needle = query.trim().toLowerCase();
      const match = file => !needle || file.name.toLowerCase().includes(needle) || (file.label || '').toLowerCase().includes(needle);
      const matchedErrors = errorFiles.filter(match);
      const matchedRoutine = routineFiles.filter(match);
      if (!matchedErrors.length && !matchedRoutine.length) {
        host.replaceChildren(ui.el('p', { class: 'muted pad', text: '没有匹配的日志文件。' }));
        return;
      }
      const active = (typeof document !== 'undefined' ? document.getElementById?.('log-inline')?.dataset?.activeLog : null) ?? inline.dataset?.activeLog;
      const children = [];
      if (matchedErrors.length) {
        children.push(ui.el('div', { class: 'log-list' }, ...matchedErrors.map(file => makeRow(file, active, true))));
      } else if (!needle) {
        children.push(ui.el('p', { class: 'muted small', text: '当前没有报错日志。' }));
      }
      if (matchedRoutine.length) {
        const routineList = ui.el('div', { class: 'log-list' }, ...matchedRoutine.map(file => makeRow(file, active, false)));
        const disclosure = ui.disclosure({
          title: '常规运行日志（' + matchedRoutine.length + ' 项）',
          key: 'logs-routine',
          open: Boolean(needle && !matchedErrors.length),
        }, routineList);
        children.push(disclosure);
      }
      host.replaceChildren(...children);
    };
    renderRows();
    if (files.length > 5) {
      const filter = ui.input('', {
        type: 'search', class: 'input log-filter', placeholder: '筛选日志文件名…',
        'aria-label': '筛选日志文件',
        oninput: (event) => renderRows(event.target.value),
      });
      listArea = ui.el('div', { class: 'stack' }, filter, host);
    } else {
      listArea = host;
    }
  } else {
    listArea = ui.empty('还没有日志文件', '操作产生错误或更新结果时会生成日志。');
  }
  return ui.card({ title: '本地日志', help: '有报错时会直接置顶显示；常规运行日志默认折叠。所有日志仅保存在本地。' }, ui.el('div', {class: 'log-layout'}, listArea, inline));
}

function reconfigureCard(ctx) {
  const runs = ctx.state.reconfigure_runs || [];
  if (!runs.length) {
    return ui.card({ title: '安全重新配置记录' }, ui.empty('还没有记录', '「恢复最早状态并重新配置」会在 .local/reconfigure-runs 保存阶段和恢复结果。'));
  }
  return ui.disclosure({ title: '重新配置记录', key: 'logs-reconfigure', open: runs.some(run => !run.success) },
    ui.el('div', { class: 'run-list' }, runs.map((run) => ui.el('div', { class: 'run-row' },
      ui.el('span', { class: 'status-dot ' + (run.success ? 'ok' : run.stage === 'failed' ? 'bad' : 'warn') }),
      ui.el('div', { class: 'run-main' },
        ui.el('strong', { text: run.id }),
        ui.el('small', { text: (run.stage || '未知阶段') + ' · ' + ui.formatTime(run.time) + (run.recovered ? ' · 已尝试自动恢复' : '') })),
      run.error ? ui.el('span', { class: 'muted small', text: run.error }) : null))));
}

function actionName(action) {
  return {
    apply: '配置网络', restore: '恢复快照', snapshot: '保存快照',
    supplement: '补充配置', reconfigure: '恢复并重新配置', update: '更新规则', verify: '连通性检查', audit: '完整网络验收',
  }[action] || action;
}

async function retryDrill(ctx, id) {
  const ok = await ctx.confirm({
    title: '重试本次演练恢复？',
    description: '将申请管理员权限并恢复本次演练的临时改动，期间网络可能短暂断开。',
    confirmText: '重试恢复',
  });
  if (ok) ctx.startJob({action: 'drill-recover', recovery: id, confirm: 'RECOVER-DRILL'});
}

async function reveal(ctx, recovery) {
  try {
    await ctx.api.post('/api/reveal', recovery ? {recovery} : {});
    ui.toast('已打开本地数据目录。', 'ok');
  } catch (error) {
    ui.toast(error.message || '无法打开目录。', 'bad');
  }
}
