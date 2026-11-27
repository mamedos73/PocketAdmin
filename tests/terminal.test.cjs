const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const { Terminal } = require('@xterm/headless');
const script = fs.readFileSync(new URL('../Platforms/Android/Assets/terminal/terminal.js',
    'file://' + __filename.replaceAll('\\', '/')), 'utf8');

function setup() {
    const input = [], states = [], handlers = new Map();
    let terminal;
    let focusCount = 0;
    class HeadlessAdapter extends Terminal {
        constructor(options) {
            super({ ...options, allowProposedApi: true });
            terminal = this;
        }
        open() {}
        focus() { focusCount++; }
        get textarea() { return target; }
    }
    const target = {};
    const host = {
        clientWidth: 800, clientHeight: 400,
        addEventListener: (name, handler) => handlers.set(name, handler)
    };
    const context = {
        Terminal: HeadlessAdapter, FitAddon: { FitAddon: class { activate() {} fit() {} } },
        document: { getElementById: () => host }, ResizeObserver: class { observe() {} },
        TextEncoder, Uint8Array, btoa, atob, window: { PocketAdminBridge: {
            resize() {}, rendered() {}, modifiers: (...state) => states.push(state),
            inputBytes: data => input.push(Buffer.from(data, 'base64'))
        } }
    };
    vm.runInNewContext(script, context);
    return {
        terminal, input, states, ui: context.window.terminalUi, focusCount: () => focusCount,
        ime(data) {
            let prevented = false;
            handlers.get('beforeinput')({ target, data, inputType: 'insertText',
                cancelable: true, preventDefault() { prevented = true; } });
            return prevented;
        }
    };
}

test('exact PTY control bytes and visible one-shot modifiers', () => {
    const { ui, input, states, terminal, ime, focusCount } = setup();
    const controls = { a: 1, c: 3, d: 4, e: 5, l: 12, o: 15, r: 18, s: 19, x: 24, z: 26 };
    for (const character of Object.keys(controls)) {
        ui.key('Control');
        assert.equal(ime(character), true);
    }
    ui.key('Control');
    terminal.input('ч');
    ui.key('Control');
    terminal.input(' ');
    ui.key('Control');
    terminal.input('x ');
    ui.key('Control');
    ui.key('Control');
    terminal.input('Я🙂');
    ui.key('Alt');
    terminal.input('я');
    ui.key('Control');
    ui.key('Alt');
    terminal.input('x');
    for (const name of ['CtrlC', 'CtrlD', 'CtrlL', 'CtrlX', 'CtrlZ']) ui.key(name);
    assert.deepEqual(input, [
        ...Object.values(controls).map(value => Buffer.from([value])),
        Buffer.from([24]), Buffer.from([0]), Buffer.from([24, 32]), Buffer.from('Я🙂'),
        Buffer.from('\x1bя'), Buffer.from([27, 24]),
        ...[3, 4, 12, 24, 26].map(value => Buffer.from([value]))
    ]);
    assert.deepEqual(states.slice(0, 20), Array.from({ length: 20 }, (_, index) => [index % 2 === 0, false]));
    assert.deepEqual(states.at(-1), [false, false]);
    assert.ok(focusCount() > 20);
});

test('navigation follows xterm cursor and modifier modes', async () => {
    const { ui, input, terminal, states } = setup();
    const nav = ['ArrowUp', 'ArrowDown', 'ArrowRight', 'ArrowLeft', 'Home', 'End'];
    for (const key of ['Escape', 'Tab', 'PageUp', 'PageDown', ...nav]) ui.key(key);
    await new Promise(resolve => terminal.write('\x1b[?1h', resolve));
    for (const key of nav) ui.key(key);
    ui.key('Alt');
    ui.key('PageUp');
    ui.key('Control');
    ui.key('PageDown');
    ui.key('Alt');
    ui.key('Control');
    ui.key('ArrowLeft');
    ui.key('Alt');
    ui.key('Escape');
    ui.key('Alt');
    ui.key('Tab');
    ui.key('Control');
    await new Promise(resolve => terminal.write('\x1b[6n', resolve));
    assert.deepEqual(states.at(-1), [true, false]);
    terminal.input('x');
    assert.deepEqual(input.map(item => item.toString()), [
        '\x1b', '\t', '\x1b[5~', '\x1b[6~',
        ...'ABCDHF'.split('').map(letter => '\x1b[' + letter),
        ...'ABCDHF'.split('').map(letter => '\x1bO' + letter),
        '\x1b[5;3~', '\x1b[6;5~', '\x1b[1;7D', '\x1b\x1b', '\x1b\t',
        '\x1b[1;1R', '\x18'
    ]);
});
