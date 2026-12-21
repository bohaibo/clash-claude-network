// Execute only the pinned mock page tests. There is no host filesystem/network/process API in the page context.
const vm = require('node:vm');
const assert = require('node:assert/strict');
const { files, tests } = JSON.parse(require('node:fs').readFileSync(0, 'utf8'));
const results = {};
async function run(name, source) {
    const counts = {};
    const recorded = call => (...args) => {
        const frame = new Error().stack.match(/frozen\.js:(\d+):/);
        const result = call(...args);
        if (frame) counts[frame[1]] = (counts[frame[1]] || 0) + 1;
        return result;
    };
    const assertions = new Proxy(recorded(assert), {get(_, key) {
        return typeof assert[key] === 'function' ? recorded(assert[key]) : assert[key];
    }});
    const readFileSync = (path, encoding) => {
        if (!Object.hasOwn(files, path) || encoding !== 'utf8') throw Error('unexpected resource');
        return files[path];
    };
    const mock = {argv: [], exitCode: 0};
    let failure;
    const context = vm.createContext({
        console: {log(){}, warn(){}, error(e){failure=e;}},
        process: mock, Buffer, URL, URLSearchParams, TextEncoder, TextDecoder, DOMException, AbortController,
        setTimeout, clearTimeout, setImmediate, clearImmediate, queueMicrotask, structuredClone,
        require(id) {
            if (id === 'fs') return {readFileSync};
            if (id === 'vm') return vm;
            if (id === 'assert/strict') return assertions;
            if (id === 'crypto' && name.endsWith('/test_webrtc_addon.js')) return require('node:crypto');
            throw Error('unexpected import');
        }
    });

    await vm.runInContext(source, context, {filename:'frozen.js', timeout:10000});
    await new Promise(resolve => setImmediate(resolve));
    if (mock.exitCode) throw failure || Error('nonzero');
    results[name] = counts;
}
(async()=>{
    for (const [name,source] of Object.entries(tests)) {
        try {await run(name, source);}
        catch (e) {
            const line=String(e.stack).match(/frozen\.js:(\d+)/)?.[1]||'unknown';
            const reason = String(e.message).match(/^\w+ is not defined$/)?.[0] || e.name;
            console.error(name,line,reason); process.exitCode=1;return;
        }
    }
    process.stdout.write(JSON.stringify(results));
})();
