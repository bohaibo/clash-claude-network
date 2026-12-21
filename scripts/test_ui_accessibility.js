// Offline DOM and API-contract regressions. No browser, network or real timers.
const fs = require('fs'), vm = require('vm'), assert = require('assert/strict');
class Element {
  constructor(tag, doc) { this.tagName = tag; this.doc = doc; this.children = []; this.attrs = {}; this.handlers = {}; this.dataset = {}; this.style={}; this.scrollTop = 0; this.scrollLeft=0; this.scrollHeight=doc.fixtureHeight || 500; this.clientHeight=100; this.disabled = false; }
  append(...nodes) { for (const node of nodes) { if (!node) continue; node.parentNode = this; this.children.push(node); } }
  replaceChildren(...nodes) { for (const child of this.children) child.parentNode = null; this.children = []; this.append(...nodes); }
  replaceWith(node) {
    const parent = this.parentNode;
    if (!parent) return;
    parent.children[parent.children.indexOf(this)] = node;
    node.parentNode = parent;
    this.parentNode = null;
  }
  setAttribute(name, value) { this.attrs[name] = String(value); }
  getAttribute(name) { return this.attrs[name]; }
  removeAttribute(name) { delete this.attrs[name]; }
  addEventListener(name, callback) { this.handlers[name] = callback; }
  get childNodes() { return this.children; }
  isEqualNode(other) {
    return other instanceof Element && this.tagName === other.tagName &&
      this.className === other.className && this.disabled === other.disabled &&
      this.text === other.text && JSON.stringify(this.attrs) === JSON.stringify(other.attrs) &&
      this.children.length === other.children.length &&
      this.children.every((child, index) => child.isEqualNode(other.children[index]));
  }
  get textContent() { return (this.text || '') + this.children.map(child => child.textContent).join(''); }
  set textContent(text) { this.text = String(text); this.children = []; }
  get isConnected() { return this === this.doc.root || Boolean(this.parentNode?.isConnected); }
  focus() { this.doc.activeElement = this; }
  showModal() { this.open = true; }
  close() { this.open = false; }
  scrollIntoView() { this.scrolledIntoView = true; }
  contains(node) { return this === node || this.children.some(child => child.contains(node)); }
  matches(selector) {
    if (selector.startsWith('.')) return (this.className || '').split(' ').includes(selector.slice(1));
    if (selector.startsWith('#')) return this.attrs.id === selector.slice(1) || this.id === selector.slice(1);
    const attribute = selector.match(/^\[([^=]+)="([^"]*)"\]$/);
    return attribute ? this.attrs[attribute[1]] === attribute[2] : this.tagName === selector;
  }
  querySelectorAll(selector) { return this.children.flatMap(child => [...(child.matches(selector) ? [child] : []), ...child.querySelectorAll(selector)]); }
  querySelector(selector) { return this.querySelectorAll(selector)[0] || null; }
}
function environment(page) {
  const document = {activeElement: null, createElement: tag => new Element(tag, document),
    createTextNode: text => { const node = new Element('#text', document); node.textContent = text; return node; },
    getElementById: id => document.root?.querySelector('#' + id)};
  const context = vm.createContext({document, TextEncoder, Node: Element, icon: () => document.createElement('svg'),
    setTimeout: () => 0, clearTimeout() {}, console,
    overview() {}, network() {}, bypass() {}, snapshots() {}, updates() {}, logs() {}, help() {},
    refreshSoftwareControl() {}, api: {}, updatesHasDraft: () => false});
  const strip = text => text.replace(/^import .*;\r?\n/gm, '').replace(/export /g, '').replace(/init\(\);\s*$/, '');
  const uiSource = fs.readFileSync('gui/js/ui.js', 'utf8');
  const names = [...uiSource.matchAll(/export function (\w+)/g)].map(match => match[1]);
  vm.runInContext(strip(uiSource) + '\nglobalThis.ui = {' + names.join(',') + '};', context);
  document.root = document.createElement('div');
  if (page === 'gui/js/pages/overview.js') {
    const network = strip(fs.readFileSync('gui/js/pages/network.js', 'utf8'));
    vm.runInContext('Object.assign(globalThis, (() => {\n' + network +
      '\nreturn {mobileExportCard, refreshMobileExportCard};\n})());', context);
  }
  vm.runInContext(strip(fs.readFileSync(page, 'utf8')), context);
  return {document, context, expose: code => vm.runInContext(code, context)};
}
function byText(root, text) { return root.querySelectorAll('button').find(button => button.textContent === text); }
async function main() {
  const now = Date.now();
  const logEnv=environment('gui/js/app.js');
  const logHost=logEnv.document.createElement('div');logHost.id='log-inline';logEnv.document.root.append(logHost);
  logEnv.expose('globalThis.readLog=openLogInline;');
  const logRequests={};logEnv.context.api.getLog=name=>new Promise((resolve,reject)=>{logRequests[name]={resolve,reject};});
  const firstLog=logEnv.context.readLog('A'),secondLog=logEnv.context.readLog('B');
  logRequests.B.resolve({name:'B',text:'new selection'});await secondLog;
  logRequests.A.resolve({name:'A',text:'old selection'});await firstLog;
  assert(logHost.textContent.includes('new selection'));assert(!logHost.textContent.includes('old selection'));
  const failedOld=logEnv.context.readLog('C'),newest=logEnv.context.readLog('D');
  logRequests.D.resolve({name:'D',text:'latest selection'});await newest;
  logRequests.C.reject(new Error('old error'));await failedOld;
  assert(logHost.textContent.includes('latest selection'));assert(!logHost.textContent.includes('old error'));
  const state = process.argv[2] ? JSON.parse(fs.readFileSync(process.argv[2], 'utf8')) : {
    configured: true, last_run: {success: true, action: 'apply', network_tested: false, configuration_time: new Date(now - 1800000).toISOString()},
    verification: {available: true, success: true, source_matches_current: true, time: new Date(now - 3600000).toISOString()},
    plan: {node: 'Offline chosen'}, operation: {}};
  assert.equal(state.last_run.network_tested, false, 'API must retain explicit untested status');
  assert(Number.isFinite(Date.parse(state.last_run.configuration_time)), 'API must retain configuration time');
  const shell = environment('gui/js/app.js');
  for (const id of ['banners', 'top-chips', 'side-status']) { const node = shell.document.createElement('div'); node.id = id; shell.document.root.append(node); }
  shell.context.fixture = state;
  shell.expose('app.data=fixture;globalThis.probe={app,updateChrome,startJob};renderJobDock=()=>{};pollJob=()=>{};navigate=page=>{globalThis.destination=page;};');
  const app = shell.context.probe;
  app.updateChrome();
  assert(shell.document.getElementById('side-status').textContent.includes('本次配置未验收'));
  assert(shell.document.getElementById('top-chips').textContent.includes('本次配置未验收'));
  assert(!shell.document.getElementById('top-chips').querySelector('.badge-ok'), 'old success must not turn new configuration green');
  state.verification.time = new Date(now - 300000).toISOString();
  state.verification.coverage='full-network';
  app.updateChrome();
  assert(shell.document.getElementById('side-status').textContent.includes('验收通过'));
  for(const [coverage,label] of [['partial','部分阶段通过'],['connectivity','连通性检查通过'],['legacy','范围待核对'],['full-network','完整网络验收通过']]){
    state.verification.coverage=coverage;app.updateChrome();
    assert(shell.document.getElementById('side-status').textContent.includes(label));
    assert(shell.document.getElementById('top-chips').textContent.includes(label));
    if(coverage==='partial'||coverage==='legacy')assert(!shell.document.getElementById('top-chips').querySelector('.badge-ok'));
  }
  for(const operation of [{pending_tun:[{status:'failed'}]},{pending_firewall:true},{pending_rule_update:true},{settings_pending:[{}]},{reconfigure_active:true}]){
    state.operation=operation;app.updateChrome();
    assert(!shell.document.getElementById('top-chips').querySelector('.badge-ok'),'pending recovery cannot look healthy');
    assert(!shell.document.getElementById('side-status').textContent.includes('验收通过'));
  }
  state.operation={};
  const originalRun = state.last_run;
  const originalConfigurationTime = state.configuration_time;
  state.last_run = {success:true, action:'snapshot'};
  state.configuration_time = originalRun.configuration_time;
  state.verification.configuration_matches_current = true;
  app.updateChrome();
  assert(shell.document.getElementById('top-chips').querySelector('.badge-ok'), 'snapshot does not change the tested configuration');
  state.verification.configuration_matches_current = false;
  app.updateChrome();
  assert(!shell.document.getElementById('top-chips').querySelector('.badge-ok'), 'changed rules cannot reuse current acceptance');
  state.configuration_time = originalConfigurationTime;
  delete state.verification.configuration_matches_current;
  state.last_run = originalRun;
  state.operation.pending_rule_update = true;
  app.updateChrome();
  const banner = shell.document.getElementById('banners').children[0];
  assert(banner.textContent.includes('上次规则更新尚未恢复'));
  byText(banner, '去恢复上次更新').handlers.click();
  assert.equal(shell.context.destination, 'updates');
  let posts = 0;
  shell.context.api.startJob = async () => { posts++; return {id: 'fixture', state: 'running'}; };
  shell.context.ui.toast = () => {};
  for (const action of ['apply', 'supplement', 'restore', 'snapshot', 'audit', 'verify', 'update']) await app.startJob({action});
  assert.equal(posts, 0, 'pending recovery blocks conflicting requests before HTTP');
  await app.startJob({action: 'update-recover'});
  assert.equal(posts, 1, 'recovery channel remains available');
  app.app.jobId = 'running'; app.updateChrome();
  assert(!byText(shell.document.getElementById('banners'), '去恢复上次更新').disabled, 'navigation remains possible during a job');
  app.app.jobId=null;state.operation.pending_rule_update=false;
  state.operation.settings_pending=[{id:'a'.repeat(32)}];
  await app.startJob({action:'apply'});assert.equal(posts,1);
  await app.startJob({action:'settings-recover'});assert.equal(posts,2,'settings recovery remains available');
  app.app.jobId=null;state.operation.pending_tun=[{id:'b'.repeat(32),status:'failed'}];
  app.updateChrome();
  byText(shell.document.getElementById('banners'),'查看恢复记录').handlers.click();
  assert.equal(shell.context.destination,'logs');
  await app.startJob({action:'settings-recover'});assert.equal(posts,2,'TUN recovery pauses every project job');
  state.operation={};

  const dockEnv=environment('gui/js/app.js');
  const dock=dockEnv.document.createElement('div');dock.id='job-dock';dockEnv.document.root.append(dock);
  dockEnv.expose('globalThis.dockProbe={app,renderJobDock};');
  const dp=dockEnv.context.dockProbe;
  dp.app.job={id:'offline-a',action:'apply',state:'running',events:[{type:'step',title:'Offline step',index:1,total:2}],log:'Offline log'};
  dp.renderJobDock();
  dock.querySelector('.job-log').open=true;
  dock.querySelector('.log-block').scrollTop=180;dock.querySelector('.log-block').scrollLeft=24;
  dock.querySelector('.job-events').scrollTop=90;
  dp.app.job.log+='\nNew line';dp.renderJobDock();
  assert(dock.querySelector('.job-log').open,'polling preserves expanded logs');
  assert.equal(dock.querySelector('.log-block').scrollTop,180,'reading older lines keeps position');
  assert.equal(dock.querySelector('.log-block').scrollLeft,24);
  assert.equal(dock.querySelector('.job-events').scrollTop,90);
  dock.querySelector('.log-block').scrollTop=400;dockEnv.document.fixtureHeight=600;dp.app.job.state='success';dp.renderJobDock();
  assert.equal(dock.querySelector('.log-block').scrollTop,500,'bottom follows growing logs through completion');
  dp.app.job.id='offline-b';dp.renderJobDock();assert(!dock.querySelector('.job-log').open,'new jobs start with independent log state');
  dp.app.job.state='unverified';dp.app.job.elapsed=null;dp.renderJobDock();
  assert(dock.textContent.includes('结果待核实'));assert(dock.textContent.includes('耗时未知'));
  assert(dock.querySelector('.badge-warn'),'unknown results use a warning rather than a success badge');
  dp.app.job={id:'audit',action:'audit',state:'running',events:[{type:'elevation'}],log:'UAC'};
  dp.renderJobDock();
  assert(dock.textContent.includes('等待管理员授权'));
  dp.app.job.events.push({type:'start'},{type:'audit-step',index:2,total:7,completed:1,title:'验收阶段测试',status:'running'});
  dp.app.job.log+='\n阶段输出';
  dp.renderJobDock();
  assert(!dock.textContent.includes('等待管理员授权'));
  assert(dock.textContent.includes('验收阶段 2 / 7'));
  assert.equal(dock.querySelector('.progress-bar').style.width,'14%');
  assert(dock.querySelector('.log-block').textContent.includes('阶段输出'));
  dp.app.job.elapsed=60;dp.app.job.elapsed_source='terminal-event';dp.renderJobDock();
  assert(dock.textContent.includes('已用时 60 秒'));assert(dock.textContent.includes('按终止记录计算'));

  const review = environment('gui/js/pages/overview.js');
  review.expose('globalThis.probe={changePreview,quickReapply,renderChangePreview};ui.toast=()=>{};');
  const fixtureState = {
    plan:{node:'Exact',region:'JP',subscription:'saved'}, baseline_status:'create',
    preview:{read_at:new Date().toISOString(), regions:{JP:{label:'日本',culture:'ja-JP',timezone_id:'Tokyo Standard Time'}},
      current:{fixed_node:'Exact',country_code:'SG',culture:'zh-SG',timezone:'Singapore Standard Time',
        ipv6_enabled_bindings:0,tun_simple:'关闭',git:'已设置（值隐藏）',npm:'读取失败（未验证）'}},
  };
  const {changePreview,quickReapply,renderChangePreview} = review.context.probe;
  const diff = changePreview(fixtureState,'JP','Exact');
  const findRow = label => diff.rows.find(row=>row.label===label);
  assert.equal(findRow('国外连接节点').status,'一致');
  assert.equal(findRow('网卡 IPv6 绑定').status,'一致');
  assert.equal(findRow('TUN 接管').status,'预计变更');
  assert.equal(findRow('时区').desired,'Tokyo Standard Time');
  assert.equal(findRow('Git代理').current,'开启');
  assert.equal(findRow('npm代理').status,'待核实');
  assert.match(diff.recovery,/首次配置/);
  const stale = changePreview({...fixtureState,collection:{preview:{stale:true}}},'JP','Exact');
  assert(stale.rows.every(r=>r.status==='待核实'));
  assert(!JSON.stringify(stale).includes('Singapore Standard Time'));
  const panel = renderChangePreview(diff);
  assert(panel.textContent.includes('Tokyo Standard Time'));
  assert(!panel.querySelector('[data-change="预计变更"]').open);
  assert(!panel.querySelector('[data-change="一致"]').open);
  let submitted = null, captured, reads = 0;
  fixtureState.baseline_status='reuse';
  fixtureState.baseline='first';
  fixtureState.preview.read_at = new Date(Date.now()-90000).toISOString();
  const quickCtx = {state:fixtureState,refreshManually:async()=>{reads++;fixtureState.preview.read_at=new Date().toISOString();},
    confirm:async options=>{captured=options;return false;},startJob:job=>{submitted=job;}};
  await quickReapply(quickCtx);
  assert.equal(reads,1);
  assert.equal(submitted,null);
  assert.match(captured.preview.recovery,/first/);
  assert(captured.requireCheck);
  review.document.body = review.document.root;
  const pendingReview = review.context.ui.confirmDialog(captured);
  const dialog = review.document.root.querySelector('dialog');
  assert(dialog.open && dialog.textContent.includes('Tokyo Standard Time'));
  const approve = byText(dialog,'重新配置');
  assert(approve.disabled);
  const checkbox = dialog.querySelector('input');
  checkbox.checked = true;
  checkbox.handlers.change({target:checkbox});
  assert(!approve.disabled);
  byText(dialog,'取消').handlers.click();
  assert.equal(await pendingReview,false);
  assert(!dialog.open);
  quickCtx.confirm=async()=>{fixtureState.plan={...fixtureState.plan,region:'SG'};return true;};
  await quickReapply(quickCtx);
  assert.equal(submitted,null,'changed plan must invalidate approval');
  fixtureState.plan.region='JP';
  quickCtx.confirm=async()=>true;
  await quickReapply(quickCtx);
  assert.deepEqual(JSON.parse(JSON.stringify(submitted)),{action:'apply',node:'Exact',region:'JP',subscription:'saved',confirm:'APPLY'});
  const overview = environment('gui/js/pages/overview.js');
  overview.context.host = overview.document.root;
  overview.context.fixture = {subscriptions: [{uid: 'offline', nodes: ['Node A', 'Node B', 'Node C']}], regions: {}};
  overview.expose('choicesHost=host;nodesState.data=fixture;Object.assign(form,{mode:"single",subscription:"offline",node:"Node A",regionManual:true});renderImpact=()=>{};globalThis.probe={form,renderChoices,statusGrid};');
  const picker = overview.context.probe, ctx = {state: {configured: true, plan: {node: 'Node A'}}, busy: false};
  const historical = {...state, verification: {...state.verification, time: new Date(now - 3600000).toISOString()}};
  const grid = picker.statusGrid({state:historical});
  assert(grid.textContent.includes('网络未验收'));
  assert(grid.querySelector('.status-dot').className.includes('warn'), 'overview also separates old acceptance from current configuration');
  const recoveryGrid=picker.statusGrid({state:{...historical,operation:{pending_tun:[{status:'failed'}]}}});
  assert(recoveryGrid.textContent.includes('TUN 演练待恢复'));
  assert(recoveryGrid.querySelector('.status-dot').className.includes('bad'));
  picker.renderChoices(ctx);
  let list = overview.document.root.querySelector('.node-list');
  const toolbar = overview.document.root.querySelector('.choice-toolbar');
  const search = toolbar.querySelector('input');
  search.handlers.input({target:{value:'Node B'}});
  assert.equal(list.children.length, 1);
  assert(toolbar.textContent.includes('1 / 3 个节点'));
  search.handlers.input({target:{value:''}});
  assert(toolbar.textContent.includes('3 / 3 个节点'));
  assert.equal(list.getAttribute('role'), 'radiogroup');
  assert.equal(list.getAttribute('aria-label'), '选择精确节点');
  list.scrollTop = 44;
  const second = list.children[1];
  second.focus(); second.handlers.click();
  list = overview.document.root.querySelector('.node-list');
  assert.equal(picker.form.node, 'Node B');
  assert.equal(overview.document.activeElement, list.querySelector('[aria-checked="true"]'));
  assert.equal(list.scrollTop, 44);
  assert(!second.isConnected, 'test exercises actual form replacement');
  for (const [key, expected] of [['ArrowDown','Node C'],['ArrowDown','Node A'],['End','Node C'],['Home','Node A'],['ArrowLeft','Node C']]) {
    let prevented = false;
    overview.document.activeElement.handlers.keydown({key, preventDefault() { prevented = true; }});
    list = overview.document.root.querySelector('.node-list');
    assert(prevented); assert.equal(picker.form.node, expected);
    assert.equal(overview.document.activeElement, list.querySelector('[aria-checked="true"]'));
    assert.equal(list.children.filter(node => node.getAttribute('tabindex') === '0').length, 1);
  }
  overview.document.activeElement.handlers.keydown({key:'Tab', preventDefault() { throw Error('Tab must keep native behavior'); }});
  ctx.state.operation = {pending_rule_update:true};  picker.renderChoices(ctx);
  assert(overview.document.getElementById('start-apply').disabled);

  // Single-node setup must require an explicit choice even with a recorded plan.
  const fresh = environment('gui/js/pages/overview.js');
  fresh.expose('globalThis.setup=render;');
  let approval = null, submittedJobs = [];
  const fixture = {
    subscriptions: ['a','b'].map(uid => ({uid, name:'Source '+uid, nodes:['Shared','Unknown']})),
    plan_subscription:'a', plan_node:'Shared', plan_region:'SG',
    regions:{a:{Shared:{code:'JP'}}},
  };
  const freshCtx = {state:{configured:false}, loadNodes:async()=>fixture,
    confirm:async options=>{approval=options;return false;},startJob:job=>submittedJobs.push(job)};
  fresh.document.root.append(fresh.context.setup(freshCtx));
  await new Promise(resolve=>setImmediate(resolve));
  const get=id=>fresh.document.getElementById(id);
  const selectFirst=()=>fresh.document.root.querySelector('.node-list').children[0].handlers.click();
  assert(!get('exit-region'));
  assert(get('start-apply').disabled);
  selectFirst();
  assert.equal(get('exit-region').value,'JP');
  assert(!get('start-apply').disabled);
  await get('start-apply').handlers.click();
  assert(approval.requireCheck && approval.subtitle.includes('Source a / Shared'));
  assert.equal(submittedJobs.length,0);
  fresh.document.root.querySelector('[aria-label="选择订阅"]').handlers.change({target:{value:'b'}});
  assert(!get('exit-region') && get('start-apply').disabled);
  selectFirst();
  assert(get('start-apply').disabled);
  get('exit-region').handlers.change({target:{value:'US'}});
  assert(!get('start-apply').disabled);
  freshCtx.confirm=async()=>true;
  await get('start-apply').handlers.click();
  assert.equal(submittedJobs.length,1);
  assert.equal(submittedJobs[0].subscription,'b');
  assert.equal(submittedJobs[0].region,'US');
  assert.equal(submittedJobs[0].node,'Shared');

  const updates = environment('gui/js/pages/updates.js');
  updates.expose('globalThis.page=render;');
  const pending = {state: {configured:true, operation:{pending_rule_update:true},update:{mode:'scheduled',days:8}}, busy:false};
  updates.document.root.append(updates.context.page(pending));
  assert(byText(updates.document.root,'立即更新').disabled);
  assert(byText(updates.document.root,'保存更新方式').disabled);
  assert(!byText(updates.document.root,'恢复上次更新').disabled);
  const labels = updates.document.root.querySelectorAll('label');
  for (const [tag, type, text] of [['input','time','更新时间'],['select',null,'更新间隔'],['input','number','间隔天数']]) {
    const control = updates.document.root.querySelectorAll(tag).find(node => !type || node.getAttribute('type') === type);
    assert(control, text + ' field must exist');
    assert(labels.some(label => label.querySelectorAll(tag).includes(control) && label.textContent.includes(text)), text + ' needs an associated label');
  }
  updates.expose('rerenderMode=()=>{};globalThis.renderUpdates=render;');
  updates.document.root.querySelector('select').handlers.change({target:{value:'custom'}});
  updates.document.root.replaceChildren(updates.context.renderUpdates(pending));
  assert.equal(updates.document.root.querySelector('select').value,'custom','custom remains selected even when days equal a preset');
  updates.document.root.querySelector('select').handlers.change({target:{value:'7'}});
  updates.document.root.replaceChildren(updates.context.renderUpdates(pending));
  assert.equal(updates.document.root.querySelector('select').value,'7');
  assert(!updates.document.root.querySelectorAll('input').some(node=>node.getAttribute('type')==='number'));
  updates.document.root.querySelector('select').handlers.change({target:{value:'custom'}});
  updates.document.root.replaceChildren(updates.context.renderUpdates(pending));
  const dayControl=updates.document.root.querySelectorAll('input').find(node=>node.getAttribute('type')==='number');
  dayControl.handlers.input({target:{value:'9'}});
  assert.equal(updates.document.root.querySelector('select').value,'custom','editing days switches the selector to custom');

  const guide=environment('gui/js/pages/help.js');
  guide.context.configurationDetails=ctx=>[guide.context.ui.el('p',{text:ctx.state.plan.node})];
  guide.context.softwareVersion=ctx=>guide.context.ui.button(ctx.state.software.status,{disabled:ctx.state.software.checking});
  guide.expose('globalThis.refreshGuide=refreshStatus;');
  const details=guide.document.createElement('details');details.open=true;
  for(const id of ['help-configuration','help-software']){const region=guide.document.createElement('div');region.id=id;details.append(region);}
  guide.document.root.append(details);
  const guideCtx={state:{plan:{node:'Offline A'},software:{status:'unchecked'}}};
  guide.context.refreshGuide(guideCtx);
  guideCtx.state.plan.node='Offline B';guideCtx.state.software={status:'checking',checking:true};
  guide.context.refreshGuide(guideCtx);
  assert(guide.document.root.textContent.includes('Offline B'));
  assert(guide.document.root.querySelector('button').disabled);
  guideCtx.state.software={status:'current',checking:false};guide.context.refreshGuide(guideCtx);
  assert.equal(guide.document.root.querySelector('button').textContent,'current');
  assert(!guide.document.root.querySelector('button').disabled);
  const stable=guide.document.root.querySelector('button');guide.context.refreshGuide(guideCtx);
  assert.equal(guide.document.root.querySelector('button'),stable,'unchanged polling preserves software DOM');
  assert(details.open,'refresh leaves the outer disclosure open');
  const network = environment('gui/js/pages/network.js');
  network.expose('globalThis.probe={actionsCard,diagnosticsCard,healthCard};');
  const healthRows = [
    {code:'pending_rule_update',title:'恢复保护',status:'blocked',label:'待恢复',detail:'恢复上次更新',action:'updates'},
    {code:'ipv6',title:'IPv6',status:'bad',label:'异常',detail:'绑定异常',action:'supplement'},
    {code:'audit',title:'历史验收',status:'unknown',label:'待核实',detail:'需要验收',action:'audit'},
  ];
  let destination='', downloadName='', exportsRequested=0;
  const healthCtx = {state:{configured:true,network_health:{rows:healthRows,limit:'仅汇总本地信息'}},
    navigate:page=>{destination=page;}, api:{diagnostics:async()=>{exportsRequested++;return 'fixture';}}};
  const healthNode=network.context.probe.healthCard(healthCtx);
  assert(healthNode.textContent.includes('恢复上次更新'));
  assert(byText(healthNode,'补充配置').disabled);
  assert(byText(healthNode,'完整网络验收').disabled);
  byText(healthNode,'规则更新').handlers.click();
  assert.equal(destination,'updates');
  network.document.body={append(link){link.click=()=>{downloadName=link.attrs.download;};link.remove=()=>{};}};
  network.context.URL={createObjectURL:()=> 'blob:offline', revokeObjectURL:()=>{}};
  network.context.ui.toast=()=>{};
  const exportButton=byText(healthNode,'导出脱敏诊断包');
  const downloadTask=exportButton.handlers.click();
  assert(exportButton.disabled);
  await exportButton.handlers.click();
  await downloadTask;
  assert.equal(exportsRequested,1);
  assert.equal(downloadName,'network-diagnostics.zip');
  assert(!exportButton.disabled);
  healthCtx.api.diagnostics=async()=>{throw new Error('offline')};
  await exportButton.handlers.click();
  assert(!exportButton.disabled,'download failure permits retry');
  overview.expose('globalThis.healthLink=healthLink;');
  const link=overview.context.healthLink(healthCtx);
  assert(link.textContent.includes('3 项待查看'));
  link.handlers.click();
  assert.equal(destination,'network');
  pending.state.baseline = 'first'; pending.state.plan = {node:'Node A'};
  network.document.root.append(network.context.probe.actionsCard(pending),network.context.probe.diagnosticsCard(pending));
  for (const text of ['补充配置','恢复并重新配置','完整网络验收']) assert(byText(network.document.root,text).disabled, text);
  assert(!byText(network.document.root,'去规则更新').disabled);
  const snapshots = environment('gui/js/pages/snapshots.js');
  snapshots.expose('globalThis.page=render;');
  pending.state.snapshots = [];
  snapshots.document.root.append(snapshots.context.page(pending));
  assert(byText(snapshots.document.root,'保存当前快照').disabled);
  const software = environment('gui/js/pages/software.js');
  software.expose('globalThis.packageCard=packageCard;globalThis.refreshPackage=refreshControl;');
  software.document.root.append(software.context.packageCard(pending));
  assert(byText(software.document.root,'生成 ZIP 安装包').disabled);
  pending.state.operation.pending_rule_update=false;
  software.context.refreshPackage(pending);
  assert(!byText(software.document.root,'生成 ZIP 安装包').disabled, 'preserved help page refreshes the export state without replacing the page');
  for(const operation of [{settings_pending:[{id:'a'.repeat(32)}]}, {pending_tun:[{id:'b'.repeat(32),status:'failed'}]}]) {
    pending.state.operation=operation;
    const blocked=network.context.probe.actionsCard(pending);
    assert(byText(blocked,'补充配置').disabled);
    assert(byText(blocked,'恢复并重新配置').disabled);
    const snap=snapshots.context.page(pending);
    assert(byText(snap,'保存当前快照').disabled);
    if(operation.settings_pending)assert(!byText(snap,'恢复原设置').disabled,'settings recovery must not block itself');
    const rules=updates.context.renderUpdates(pending);
    assert(byText(rules,'保存更新方式').disabled);assert(byText(rules,'立即更新').disabled);
    software.context.refreshPackage(pending);assert(byText(software.document.root,'生成 ZIP 安装包').disabled);
    ctx.state.operation=operation;picker.renderChoices(ctx);
    assert(overview.document.getElementById('start-apply').disabled);
  }
  pending.state.operation={settings_pending:[{id:'a'.repeat(32)}],pending_rule_update:true};
  assert(byText(snapshots.context.page(pending),'恢复原设置').disabled);
  assert(!byText(updates.context.renderUpdates(pending),'恢复上次更新').disabled,'rules recover before settings when both are pending');
  const logPage=environment('gui/js/pages/logs.js');logPage.expose('globalThis.probe={verificationCard,render};');
  for(const coverage of ['partial','legacy','connectivity','full-network']){
    const card=logPage.context.probe.verificationCard({state:{verification:{available:true,success:true,coverage,stages:[{id:'tun-off',title:'TUN',tested:false}]}}});
    assert.equal(Boolean(card.open),coverage!=='full-network');
    if(coverage!=='full-network')assert(card.textContent.includes('不代表完整网络验收'));
    assert(card.textContent.includes('未测试'));
  }
  logPage.expose('globalThis.maintenance={maintenanceCard,maintain,storage};');
  const maint = logPage.context.maintenance;
  const requests = [];
  const storageCtx = {state:{operation:{}},busy:false,confirm:async()=>false,api:{post:async(path,payload)=>{
    assert.equal(path,'/api/maintenance');
    requests.push(payload);
    if(payload.action==='inspect')return {total:500,skipped:0,categories:[
      {key:'performance',cleanable:true,count:1,size:500,label:'性能记录'},
      {key:'snapshots',cleanable:false,count:1,size:0,label:'快照与原始基线'}],
      performance:{operations:1,samples:1,rows:[{action:'一键配置',stage:'生成候选',count:1,mean:200,p95:200,failed:0,cancelled:0}]}};
    if(payload.action==='preview')return {files:[{name:'fixture.jsonl',size:500}],size:500,token:'preview'};
    return {count:1,size:500};
  }}};
  logPage.document.root.append(maint.maintenanceCard(storageCtx));
  assert.equal(requests.length,0);
  await maint.maintain(storageCtx,'inspect');
  assert(logPage.document.root.textContent.includes('生成候选'));
  assert(logPage.document.root.textContent.includes('仅统计'));
  await maint.maintain(storageCtx,'preview');
  assert.equal(requests[1].days,30);
  assert(logPage.document.root.textContent.includes('fixture.jsonl'));
  await maint.maintain(storageCtx,'clean');
  assert.equal(requests.length,2,'cancel never invokes cleanup');
  storageCtx.confirm=async()=>true;
  storageCtx.state.operation.pending_firewall=true;
  await maint.maintain(storageCtx,'clean');
  assert.equal(requests.length,2,'pending recovery blocks cleanup');
  storageCtx.state.operation={};
  await maint.maintain(storageCtx,'clean');
  assert.deepEqual(JSON.parse(JSON.stringify(requests[2])),{action:'clean',token:'preview',confirm:'CLEAN'});
  assert.equal(requests[3].action,'inspect');
  assert(logPage.document.root.textContent.includes('已删除 1 个文件'));
  const recoveryLog=logPage.context.probe.render({state:{operation:{pending_tun:[{id:'b'.repeat(32),status:'failed'}]}}});
  assert(recoveryLog.textContent.includes('已报告恢复失败'));
  assert(byText(recoveryLog,'重试本次恢复'));
  const pendingDrill=logPage.context.probe.render({state:{operation:{pending_tun:[{id:'b'.repeat(32),status:'pending'}]}}});
  assert(!byText(pendingDrill,'重试本次恢复'));
  assert(logHost.scrolledIntoView);

  const mixedLogs=logPage.context.probe.render({state:{log_files:[
    {name:'firewall-audit-error.log',label:'防火墙复核错误',kind:'error',bytes:128,time:'2026-11-28T20:00:00+08:00'},
    {name:'gui/server.log',label:'界面后台运行日志',kind:'info',bytes:512,time:'2026-11-28T20:01:00+08:00'},
  ]}});
  const routineDisclosure=mixedLogs.querySelectorAll('details').find(node=>node.textContent.includes('常规运行日志'));
  assert(routineDisclosure && !routineDisclosure.open,'routine logs must collapse by default');
  assert(mixedLogs.querySelector('[data-log-name="firewall-audit-error.log"]'));
  assert(!routineDisclosure.querySelector('[data-log-name="firewall-audit-error.log"]'));
  assert(routineDisclosure.querySelector('[data-log-name="gui/server.log"]'));

  const chain = environment('gui/js/pages/overview.js');
  chain.context.host = chain.document.root;
  chain.context.fixture = {subscriptions:[
    {uid:'front',name:'Front',nodes:['First HK','First JP']},
    {uid:'exit',name:'Exit',nodes:['Second SG','Second US']}]};
  chain.expose("choicesHost=host;nodesState.data=fixture;renderImpact=()=>{};Object.assign(form,{mode:'chain',frontSubscription:'front',frontNode:'First HK',subscription:'exit',node:'Second SG'});globalThis.draw=renderChoices;");
  chain.context.draw({state:{capabilities:{managed_chain:true}},busy:false});
  const firstHopSearch=chain.document.root.querySelector('[aria-label="搜索前置（第一跳）节点"]');
  const secondHopSearch=chain.document.root.querySelector('[aria-label="搜索后置 / 最终出口（第二跳）节点"]');
  firstHopSearch.handlers.input({target:{value:'JP'}});
  secondHopSearch.handlers.input({target:{value:'SG'}});
  const entrySelect=chain.document.root.querySelector('[aria-label="前置（第一跳）节点"]');
  const exitSelect=chain.document.root.querySelector('[aria-label="后置 / 最终出口（第二跳）节点"]');
  assert.equal(entrySelect.value,'First HK');
  assert(entrySelect.textContent.includes('First JP'));
  assert(!exitSelect.textContent.includes('Second US'));
  assert.equal(exitSelect.value,'Second SG');

  const dynamic = environment('gui/js/pages/overview.js');
  dynamic.expose('globalThis.setup=render;');
  let discoveryCount=0, finishDiscovery;
  const configureCtx={state:{capabilities:{managed_chain:true,static_exit:true,static_direct:true,gist_import:true}},
    loadNodes:async()=>{discoveryCount++;return new Promise(resolve=>{finishDiscovery=resolve;});}};
  dynamic.document.root.append(dynamic.context.setup(configureCtx));
  const mobileCard = dynamic.document.getElementById('mobile-export-card');
  assert.equal(dynamic.document.root.children[0].children.at(-1), mobileCard.parentNode.parentNode, 'mobile export is below the configuration form');
  assert(dynamic.document.getElementById('download-mobile-android').disabled);
  assert(dynamic.document.getElementById('download-mobile-ios').disabled);
  configureCtx.state.configured = true;
  configureCtx.state.plan = {};
  dynamic.context.refreshStatus(configureCtx);
  assert(!dynamic.document.getElementById('download-mobile-android').disabled, 'newly applied configuration enables Android download');
  assert(!dynamic.document.getElementById('download-mobile-ios').disabled, 'newly applied configuration enables iPhone download');
  const modeSelect=dynamic.document.getElementById('configuration-mode');
  const fields=dynamic.document.root.querySelector('.choice-area');
  const choose=value=>modeSelect.handlers.change({target:{value}});
  assert.equal(modeSelect.value,'single');
  assert.equal(modeSelect.children.length,5);
  assert(fields.textContent.includes('正在读取'));
  assert.equal(discoveryCount,1);
  modeSelect.focus();
  choose('gistImport');
  assert(fields.textContent.includes('正在读取'));
  choose('staticDirect');
  assert(fields.textContent.includes('正在读取'));
  choose('static');
  assert.equal(discoveryCount,1,'switching while loading must reuse discovery');
  finishDiscovery(chain.context.fixture);
  await new Promise(resolve=>setImmediate(resolve));
  assert(fields.textContent.includes('公网静态 IPv4'));
  assert(fields.querySelector('[aria-label="前置（第一跳）节点"]'));
  choose('gistImport');
  assert(fields.querySelector('[aria-label="Secret Gist 链接"]'));
  assert(fields.textContent.includes('读取并校验配置'));
  choose('staticDirect');
  assert(fields.textContent.includes('公网静态 IPv4'));
  assert(!fields.querySelector('[aria-label="前置（第一跳）节点"]'));
  assert(!fields.querySelector('[aria-label="后置 / 最终出口（第二跳）节点"]'));
  choose('single');
  assert(fields.querySelector('.node-list'));
  assert(!fields.textContent.includes('公网静态 IPv4'));
  choose('chain');
  assert(fields.querySelector('[aria-label="前置（第一跳）节点"]'));
  assert(fields.querySelector('[aria-label="后置 / 最终出口（第二跳）节点"]'));
  assert(!fields.textContent.includes('公网静态 IPv4'));
  const existing = environment('gui/js/pages/overview.js');
  existing.expose('globalThis.setup=render;');
  existing.document.root.append(existing.context.setup({state:{configured:true, plan:{node:'Saved'}}}));
  assert.equal(existing.document.getElementById('configuration-mode').value,'');
  assert.equal(existing.document.root.querySelector('.choice-area').children.length,0);
  assert(existing.document.getElementById('quick-reapply'));
  assert.equal(dynamic.document.activeElement,modeSelect);
  assert(modeSelect.isConnected);

  const wizard = environment('gui/js/pages/overview.js');
  wizard.context.AbortController=AbortController;
  wizard.expose('globalThis.setup=render;globalThis.fields=form;');
  const demo = wizard.document;
  const testForm = wizard.context.fields;
  const approvals=[], runs=[];
  const sampleCtx={state:{capabilities:configureCtx.state.capabilities},
    loadNodes:async()=>({subscriptions:[{uid:'only',name:'双节点 1',nodes:['Entry','Exit']}],
      regions:{only:{Exit:{code:'JP'}}}}),
    api:{post:async()=>({token:'offline',summary:{default_name:'Imported',exit_label:'Demo',region_hint:{code:'SG',source:'gist'}}})},
    confirm:async options=>{approvals.push(options);return false;},startJob:item=>runs.push(item)};
  demo.root.append(wizard.context.setup(sampleCtx));
  await new Promise(resolve=>setImmediate(resolve));
  const change=(id,value)=>demo.getElementById(id).handlers.change({target:{value}});
  const next=()=>demo.getElementById('start-apply');
  change('configuration-mode','chain');
  assert.equal(testForm.frontSubscription,'only');
  assert.equal(testForm.subscription,'only');
  assert.equal(testForm.chainName,'双节点 2');
  assert(!testForm.node && !testForm.frontNode && next().disabled);
  change('hop-front','Entry');
  change('hop-exit','Entry');
  assert(next().disabled);
  change('hop-exit','Exit');
  assert.equal(testForm.region,'JP');
  assert(!next().disabled);
  await next().handlers.click();
  assert(approvals.at(-1).subtitle.includes('Entry → Exit'));
  for (const mode of ['static','staticDirect']) {
    change('configuration-mode',mode);
    if(mode==='static') change('hop-front','Entry');
    assert(next().disabled);
    let handled=false;
    demo.getElementById('static-address').handlers.paste({
      clipboardData:{getData:()=> 'https://192.0.2.8:8443'},preventDefault:()=>{handled=true;}});
    assert(handled);
    assert.equal(testForm.staticProtocol,'https');
    assert.equal(testForm.staticIp,'192.0.2.8');
    assert.equal(testForm.staticPort,'8443');
    assert(next().disabled);
    change('chain-region','US');
    assert(next().disabled);
    assert(demo.root.textContent.includes('公网 IPv4'));
    demo.getElementById('static-address').handlers.input({target:{value:'93.184.215.1'}});
    assert(!next().disabled);
    await next().handlers.click();
    assert(approvals.at(-1).description.includes('UDP'));
  }
  change('configuration-mode','gistImport');
  assert(!next());
  const fetch=demo.getElementById('fetch-gist-import');
  assert(fetch.disabled);
  demo.root.querySelector('[aria-label="Secret Gist 链接"]').handlers.input({target:{value:'offline-fixture'}});
  assert(!fetch.disabled);
  await fetch.handlers.click();
  assert.equal(testForm.region,'SG');
  assert(!next().disabled);
  await next().handlers.click();
  assert(approvals.at(-1).subtitle.includes('Imported'));
  assert.equal(approvals.length,4);
  assert(approvals.every(item=>item.requireCheck));
  assert.equal(runs.length,0);
  byText(demo.root,'重新选择导入内容').handlers.click();
  assert(!next() && !testForm.gistToken);

  wizard.expose("Object.assign(form,{mode:'staticDirect',staticSaved:'removed',staticIp:'192.0.2.1',staticPort:'443'});globalThis.redraw=renderChoices;");
  wizard.context.redraw(sampleCtx);
  assert(!testForm.staticSaved && !testForm.staticIp && next().disabled);
  assert(demo.root.textContent.includes('原静态代理已不存在'));
  wizard.expose("Object.assign(form,{mode:'gistImport',gistSaved:'removed',gistToken:'obsolete',gistSummary:{}});");
  wizard.context.redraw(sampleCtx);
  assert(!testForm.gistToken && !next());
  assert(demo.root.textContent.includes('原导入配置已不存在'));
  wizard.expose("form.mode='single';nodesState.data={subscriptions:[]};");
  wizard.context.redraw(sampleCtx);
  byText(demo.root,'粘贴 Gist 链接').handlers.click();
  assert.equal(testForm.mode,'gistImport');
  assert(demo.getElementById('fetch-gist-import').disabled);

  const networkPage=environment('gui/js/pages/network.js');
  networkPage.expose('globalThis.card=verificationCard;');
  for(const [coverage,label,green] of [['partial','部分阶段通过',false],['legacy','旧版记录，范围待核对',false],
      ['connectivity','连通性检查通过',true],['full-network','完整网络验收通过',true]]) {
    const sample={last_run:{configuration_time:'2026-01-02T00:00:00Z'},verification:{
      available:true,success:true,coverage,time:'2026-01-01T00:00:00Z',source_matches_current:true}};
    const rendered=networkPage.context.card({state:sample});
    assert(rendered.textContent.includes(label));
    assert(rendered.textContent.includes('早于本次配置'));
    assert.equal(Boolean(rendered.querySelector('.badge-ok')),green);
  }
  assert(recoveryLog.textContent.includes('.local/tun-drills/'+'b'.repeat(32)));
  // Regression checks: null-state Help page, auto-region on node switch, and task-sync save enablement.
  networkPage.expose('globalThis.cfgDetails=configurationDetails;');
  assert.equal(networkPage.context.cfgDetails({state:null,navigate(){}}).length,1,'Help configurationDetails must not crash when state is null');
  overview.context.fixture.regions={offline:{'Node A':{code:'SG'},'Node B':{code:'JP'}}};
  picker.form.node='Node A';picker.form.region='SG';picker.form.regionManual=true;
  picker.renderChoices(ctx);
  overview.document.root.querySelector('.node-list').children[1].handlers.click();
  assert.equal(picker.form.region,'JP','switching to a different node re-enables automatic region detection');
  const desynced={state:{configured:true,operation:{},update:{mode:'scheduled',time:'13:00',days:1,task:{installed:false}}},busy:false};
  const desyncedPage=updates.context.renderUpdates(desynced);
  assert(!byText(desyncedPage,'保存更新方式').disabled,'save button must be enabled when scheduled task needs registration');
  console.log('Offline UI checks passed: API evidence, historical results, global recovery, blocked actions, node focus/radio keys and associated labels');
}
main().catch(error => { console.error(error); process.exitCode = 1; });
