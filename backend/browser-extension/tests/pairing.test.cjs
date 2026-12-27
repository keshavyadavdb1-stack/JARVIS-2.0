const { readFileSync } = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { test } = require('node:test');
const vm = require('node:vm');

const extension = path.join(__dirname, '..');
const read = name => readFileSync(path.join(extension, name), 'utf8');

test('popup pairs using session storage authorized by the manifest', async () => {
    assert.ok(JSON.parse(read('manifest.json')).permissions.includes('storage'));
    const elements = new Map();
    const sent = [];
    const saved = [];
    const status = { state: 'disconnected', sessionId: '' };
    const chrome = {
        storage: { session: { get: (_, callback) => callback({}), set: async entry => saved.push(entry) } },
        runtime: {
            sendMessage(message, callback) {
                sent.push(message);
                callback(message.action === 'connect' ? { success: true } : status);
            }
        }
    };
    const document = {
        getElementById(id) {
            if (!elements.has(id)) {
                elements.set(id, {
                    style: {},
                    addEventListener(type, callback) { this[type] = callback; }
                });
            }
            return elements.get(id);
        }
    };
    vm.runInNewContext(read('popup.js'), {
        document, chrome, setInterval() {}, setTimeout() {}, alert() { assert.fail('token was provided'); }
    });
    elements.get('token').value = 'fixture-token';
    await elements.get('connect-btn').click();
    assert.equal(saved[0].authToken, 'fixture-token');
    assert.equal(sent.find(message => message.action === 'connect').token, 'fixture-token');
});

test('only an acknowledged socket stays alive and stale sockets cannot replace it', async () => {
    const token = "a".repeat(43);
    let receivePopupMessage;
    let socket;
    const timers = new Map();
    const chrome = {
        runtime: { id: 'fixture', getURL: path => 'chrome-extension://fixture/' + path,
            onMessage: { addListener(callback) { receivePopupMessage = callback; } }, getManifest: () => ({ version: '0.8.0' }) },
        action: { setBadgeBackgroundColor() {}, setBadgeText() {} },
        tabs: { query: async () => [] }
    };
    class WebSocket {
        static OPEN = 1;
        readyState = WebSocket.OPEN;
        sent = [];
        protocol = 'jarvis-bridge-v1';
        constructor(url, protocols) {
            assert.equal(url, 'ws://localhost:8765/');
            assert.deepEqual(Array.from(protocols), ['jarvis-bridge-v1', 'jarvis-token.' + token]);
            socket = this;
        }
        send(message) { this.sent.push(message); }
        close() { this.readyState = 3; }
    }
    vm.runInNewContext(read('background.js'), {
        chrome, WebSocket, navigator: { userAgent: 'Chrome/120.0.0.0' }, console: { log() {}, error() {} },
        setInterval(callback, delay) { assert.equal(delay, 20_000); timers.set(callback, callback); return callback; },
        clearInterval(callback) { timers.delete(callback); }
    });
    let response;
    const message = (data, url = chrome.runtime.getURL('popup.html')) => {
        response = undefined;
        receivePopupMessage(data, { id: 'fixture', url }, result => { response = result; });
        return response;
    };
    message({ action: 'connect', token });
    assert.equal(message({ action: 'disconnect' }, 'https://example.test'), undefined);
    await socket.onopen();
    assert.equal(message({ action: 'getStatus' }).state, 'connecting');
    assert.equal(timers.size, 0);
    socket.onmessage({ data: JSON.stringify({ type: 'ack' }) });
    assert.equal(message({ action: 'getStatus' }).state, 'connected');
    assert.equal(timers.size, 1);
    const [tick] = timers.values();
    tick();
    assert.equal(socket.sent.at(-1), 'keepalive');

    const previous = socket;
    message({ action: 'disconnect' });
    assert.equal(timers.size, 0);
    message({ action: 'connect', token });
    previous.onmessage({ data: JSON.stringify({ type: 'ack' }) });
    previous.onclose();
    assert.equal(message({ action: 'getStatus' }).state, 'connecting');
    socket.onmessage({ data: JSON.stringify({ type: 'ack' }) });
    socket.onclose();
    assert.equal(timers.size, 0);
    assert.equal(message({ action: 'getStatus' }).state, 'disconnected');
});

test('submitting reports a refusal, a result page and no result page differently', async () => {
    const submit = async (pageAnswers, tabUrl = 'https://example.test/form') => {
        let now = 0;
        const context = {
            chrome: {
                runtime: { onMessage: { addListener() {} } },
                action: { setBadgeBackgroundColor() {}, setBadgeText() {} },
                tabs: { get: async () => ({ active: true, url: tabUrl }) },
                scripting: { executeScript: async () => [{ result: pageAnswers.length > 1 ? pageAnswers.shift() : pageAnswers[0] }] }
            },
            URL, console: { log() {}, error() {} }, Date: { now: () => now },
            setTimeout(callback, delay) { now += delay; callback(); }
        };
        vm.runInNewContext(read('background.js'), context);
        return context.executeSubmitForm(1, { expectedUrl: 'https://example.test/form', fields: { q: 'x' }, nonce: 'n' });
    };
    await assert.rejects(submit([{ submitted: false, error: 'Refused.' }]), /Refused/);
    await assert.rejects(submit([null]), /could not be submitted/);
    await assert.rejects(submit([{ submitted: true }], 'https://example.test/other'), /not the active browser tab/);
    const page = { navigated: true, ready: true, title: 'Thanks', status: 200 };
    assert.equal(await submit([{ submitted: true }, null, page]), page);
    assert.equal((await submit([{ submitted: true }, null])).navigated, false);
});

test('page reading waits for the text to settle, stays on the expected page and fits one message', async () => {
    const readPage = async (texts, { tabUrl = 'https://example.test/app', href = tabUrl, maxChars = 4000 } = {}) => {
        let now = 0;
        const targets = [];
        const page = { location: { href }, document: { readyState: 'complete', body: {} } };
        Object.defineProperty(page.document.body, 'innerText', { get: () => texts.length > 1 ? texts.shift() : texts[0] });
        const context = {
            chrome: {
                runtime: { onMessage: { addListener() {} } },
                action: { setBadgeBackgroundColor() {}, setBadgeText() {} },
                tabs: { get: async () => ({ active: true, url: tabUrl }) },
                scripting: { executeScript: async ({ target, func, args }) => {
                    targets.push(target);
                    return [{ result: vm.runInNewContext(`(${func})(...args)`, { ...page, args }) }];
                } }
            },
            URL, TextEncoder, console: { log() {}, error() {} }, Date: { now: () => now },
            setTimeout(callback, delay) { now += delay; callback(); }
        };
        vm.runInNewContext(read('background.js'), context);
        const result = await context.executeReadPage(7, { expectedUrl: 'https://example.test/app', maxChars, timeout: 4000 });
        assert.ok(targets.every(target => target.tabId === 7 && target.frameIds.length === 1 && target.frameIds[0] === 0));
        return result;
    };
    assert.equal((await readPage(['', 'Loading', '  Orders \n\n  9931  '])).text, 'Orders\n9931');
    assert.equal((await readPage([''])).text, '');
    await assert.rejects(readPage(['other'], { tabUrl: 'https://example.test/other' }), /not the active browser tab/);
    await assert.rejects(readPage(['other'], { href: 'https://example.test/moved' }), /page changed/);

    const short = await readPage(['abcdef'], { maxChars: 3 });
    assert.equal(short.text, 'abc');
    assert.equal(short.truncated, true);
    for (const text of ['नमस्ते '.repeat(3000), '😀'.repeat(6000), '"\\'.repeat(6000), 'x'.repeat(20000)]) {
        const long = await readPage([text], { maxChars: 20000 });
        assert.ok(Buffer.byteLength(JSON.stringify(long)) < 7100);
        assert.ok(long.text.length > 1000 && long.truncated && long.text.isWellFormed());
    }
});

test('command allowlist and argument validation run before accessing the active tab', async () => {
    let tabQueries = 0;
    const sent = [];
    const context = vm.createContext({
        chrome: {
            runtime: { onMessage: { addListener() {} } },
            action: { setBadgeBackgroundColor() {}, setBadgeText() {} },
            tabs: { query: async () => { tabQueries++; return [{ id: 1 }]; } },
            scripting: { executeScript: async () => [{ result: { clicked: true } }] }
        },
        WebSocket: { OPEN: 1 }, URL, console: { log() {}, error() {} }
    });
    vm.runInContext(read('background.js'), context);
    context.socket = { readyState: 1, send: raw => sent.push(JSON.parse(raw)) };
    vm.runInContext('wsConnection = socket', context);
    const run = methods => context.executeCommand(context.socket, { id: 'fixture', nonce: 'fixture', ...methods });

    await run({ method: 'unregistered' });
    await run({ method: 'executeScript' });
    await run({ method: 'fillForm', expectedUrl: 'https://example.test/', fields: [] });
    await run({ method: 'navigate', url: 'file:///fixture' });
    await run({ method: 'readPage', maxChars: 100 });
    await run({ method: 'readPage', expectedUrl: 'file:///fixture', maxChars: 100 });
    await run({ method: 'readPage', expectedUrl: 'https://example.test/', maxChars: 1e9 });
    assert.equal(tabQueries, 0);
    assert.ok(sent.every(result => !result.success));

    await run({ method: 'click', selector: '#fixture' });
    assert.equal(tabQueries, 1);
    assert.equal(sent.at(-1).success, true);
});

test('navigation observes completion during tabs.update and releases its listeners', async () => {
    const fixture = navigationFixture((update, url) => {
        update.fire(4, { status: 'loading' }, { url });
        update.fire(4, { status: 'complete' }, { url, title: 'Fixture' });
        return { url, status: 'loading' };
    });
    const result = await fixture.context.executeNavigate(4, { url: 'https://example.test/', timeout: 1000 });
    assert.equal(result.title, 'Fixture');
    assert.equal(fixture.updated.count, 0);
    assert.equal(fixture.removed.count, 0);
});

test('navigation reports timeout and cancellation without accepting another tab', async () => {
    const fixture = navigationFixture((update, url) => {
        update.fire(5, { status: 'complete' }, { url });
        return { url, status: 'loading' };
    });
    await assert.rejects(fixture.context.executeNavigate(4, { url: 'https://example.test/', timeout: 120 }),
        /did not finish navigating/);
    assert.equal(fixture.updated.count, 0);

    const cancel = new AbortController();
    const pending = fixture.context.executeNavigate(4, { url: 'https://example.test/', timeout: 1000 }, cancel.signal);
    cancel.abort();
    await assert.rejects(pending, { name: 'AbortError' });
    assert.equal(fixture.updated.count, 0);
    assert.equal(fixture.removed.count, 0);
});

function navigationFixture(update) {
    const signal = () => {
        const listeners = new Set();
        return {
            addListener: listener => listeners.add(listener),
            removeListener: listener => listeners.delete(listener),
            fire: (...args) => listeners.forEach(listener => listener(...args)),
            get count() { return listeners.size; }
        };
    };
    const updated = signal(), removed = signal();
    const context = vm.createContext({
        chrome: {
            runtime: { onMessage: { addListener() {} } },
            action: { setBadgeBackgroundColor() {}, setBadgeText() {} },
            tabs: { onUpdated: updated, onRemoved: removed, update: async (_, { url }) => update(updated, url) }
        },
        URL, setTimeout, clearTimeout, console: { log() {}, error() {} }
    });
    vm.runInContext(read('background.js'), context);
    return { context, updated, removed };
}
