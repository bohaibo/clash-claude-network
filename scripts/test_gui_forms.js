// Run page logic against a tiny in-memory DOM. No browser or network access.
const fs = require('fs');
const vm = require('vm');
const assert = require('assert/strict');
class Element {
  constructor(...children) { this.dataset = {}; this.children = children.flat(Infinity).filter(x => x instanceof Element); }
  append(...nodes) { this.children.push(...nodes.filter(x => x instanceof Element)); }
  prepend(...nodes) { this.children.unshift(...nodes); }
  find(id) { if (this.id === id) return this; for (const child of this.children) { const found = child.find(id); if (found) return found; } return null; }
}
async function check(page, section) {
  let root, resolvePost, sentPayload, postCount = 0;
  const ui = new Proxy({}, { get: (_, name) => (...args) => {
    const node = new Element(...args);
    if (name === 'button') node.disabled = args[1]?.disabled;
    return node;
  }});
  const source = fs.readFileSync('gui/js/pages/' + page + '.js', 'utf8')
    .replace(/^import .*;\r?\n/gm, '').replace(/export /g, '');
  const context = vm.createContext({ ui, icon: () => new Element(),
    document: { createElement: () => new Element(), getElementById: id => root?.find(id) },
  });
  vm.runInContext(source + `
    globalThis.probe = { render, saveSettings, hasDraft,
      edit: values => { Object.assign(draft, values); draft.dirty = true; revision++; },
      draft: () => ({...draft}) };
  `, context);
  const p = context.probe;
  const ctx = { state: { configured: false, browser: { settings: { engine: 'auto', language: 'zh-SG' } },
    update: { mode: 'scheduled', time: '13:00', days: 1 } }, busy: false,
    api: { post: (path,payload) => { sentPayload=payload;postCount++; return new Promise(r => { resolvePost = r; }); } },
    acceptState: (key, value) => { ctx.state[key] = value; },
    refresh: async () => { root = p.render(ctx); },
  };
  root = p.render(ctx);
  const firstEdit = section === 'browser' ? {engine: 'edge', language: 'en-US'} : {mode: 'manual', time: '08:00', days: 3};
  const laterEdit = section === 'browser' ? {engine: 'chrome', language: 'ja-JP'} : {mode: 'scheduled', time: '10:00', days: 7};
  p.edit(firstEdit);
  const first = p.saveSettings(ctx);
  await p.saveSettings(ctx);
  assert.equal(postCount, 1, 'duplicate save is ignored');
  p.edit(laterEdit);
  const authoritative = section === 'browser' ? {settings: firstEdit} : firstEdit;
  resolvePost(authoritative);
  await first;
  assert.equal(p.hasDraft(), true, 'edits made during save must survive');
  for (const [key, value] of Object.entries(laterEdit)) assert.equal(p.draft()[key], value);
  const second = p.saveSettings(ctx);
  resolvePost(section === 'browser' ? {settings: laterEdit} : laterEdit);
  await second;
  assert.equal(p.hasDraft(), false, 'successful unchanged draft becomes clean');
  for (const [key, value] of Object.entries(laterEdit)) assert.equal(p.draft()[key], value);
  // Invalid disabled schedule fields must not prevent turning the task off.
  p.edit({mode:'manual',time:'',days:0});
  const manual = p.saveSettings(ctx);
  assert.equal(postCount, 3);
  assert.equal(sentPayload.mode,'manual');
  assert.equal(sentPayload.time,'10:00','manual mode keeps the saved valid schedule');
  assert.equal(sentPayload.days,7);
  resolvePost({mode:'manual',time:'10:00',days:7});
  await manual;
  // Scheduled mode still requires valid time and days.
  p.edit({mode:'scheduled',time:'',days:0});
  await p.saveSettings(ctx);
  assert.equal(postCount,3);
  p.edit({mode:'scheduled',time:'10:00',days:366});
  await p.saveSettings(ctx);
  assert.equal(postCount,3,'valid time does not bypass invalid scheduled days');
}
async function checkBypass() {
  const source = fs.readFileSync('gui/js/pages/bypass.js', 'utf8')
    .replace(/^import .*;\r?\n/gm, '').replace(/export /g, '');
  const messages = [];
  const context = vm.createContext({
    document: {getElementById: () => null},
    ui: {toast: (...args) => messages.push(args)},
  });
  vm.runInContext(source + '\nglobalThis.test = {openEditEditor, saveEditor, disableAll};', context);
  const group = {id:'sample', name:'Example', domains:['example.invalid'], enabled:true};
  const state = {direct_bypass: {groups:[group], revision:'first'}};
  let sent;
  const ctx = {state, acceptState: (key, value) => { state[key] = value; },
    api: {post: async (_, body) => {
      sent = body;
      return {reloaded:true, cleanup:{closed:1, failed:2}, dns_flushed:false,
        state:{...state.direct_bypass, cleanup_pending:true}};
    }}};
  context.test.openEditEditor(ctx, group);
  state.direct_bypass.revision = 'later';
  await context.test.saveEditor(ctx);
  assert.equal(sent.revision, 'first', 'editing must keep the original revision');
  assert.match(messages[0][0], /2 条清理失败.*DNS 缓存刷新未确认/);
  assert.equal(messages[0][1], 'warn');
  await context.test.disableAll(ctx);
  assert.equal(sent.revision, 'later');
  assert.equal(sent.action, 'disable_all');
}
Promise.all([check('updates', 'update'), checkBypass()])
  .then(() => console.log('Offline form checks passed: duplicate save, in-flight edits, authoritative response'))
  .catch(error => { console.error(error); process.exitCode = 1; });
