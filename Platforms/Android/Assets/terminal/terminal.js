'use strict';
const host = document.getElementById('terminal');
const term = new Terminal({
    fontFamily: 'monospace', fontSize: 13, cursorBlink: true,
    scrollback: 4000, scrollOnUserInput: true, allowProposedApi: false,
    theme: { background: '#0c121c', foreground: '#e5eef9', cursor: '#6ee7d2' }
});
const fit = new FitAddon.FitAddon();
term.loadAddon(fit);
term.open(host);
const bridge = window.PocketAdminBridge;
const escape = '\x1b';
const encoder = new TextEncoder();
let ctrl = false;
let alt = false;

function modifiers(control, alternate) {
    if (ctrl === control && alt === alternate) return;
    ctrl = control;
    alt = alternate;
    bridge.modifiers(ctrl, alt);
}

function sendBytes(bytes) {
    // Через мост проходит Base64, включая NUL и ESC. ShellStream получает исходные байты.
    let binary = '';
    for (const byte of bytes) binary += String.fromCharCode(byte);
    if (binary) bridge.inputBytes(btoa(binary));
}

function send(data) {
    term.scrollToBottom();
    sendBytes(encoder.encode(data));
}

function controlCharacter(character) {
    // Для русской раскладки используем ту же позицию клавиши, что и в QWERTY.
    const russian = 'йцукенгшщзхъфывапролджэячсмитьбюё';
    const latin = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`";
    const index = russian.indexOf(character.toLowerCase());
    const key = (index < 0 ? character : latin[index]).toUpperCase();
    if (key === ' ' || key === '2') return '\x00';
    if (key === '?') return '\x7f';
    if (/^[\x40-\x5f]$/.test(key)) return String.fromCharCode(key.charCodeAt(0) & 31);
    return character;
}

function keyboardInput(data) {
    if (!data) return;
    // Автоматические ответы xterm (например DA и DSR) не сбрасывают модификатор.
    if (data.length > 1 && data.startsWith(escape)) {
        send(data);
        return;
    }
    const first = String.fromCodePoint(data.codePointAt(0));
    const head = ctrl ? controlCharacter(first) : first;
    const prefix = alt ? escape : '';
    modifiers(false, false);
    send(prefix + head + data.slice(first.length));
}

term.onData(keyboardInput);
term.onBinary(data => sendBytes(Uint8Array.from(data, character => character.charCodeAt(0))));
// IME может передать символ напрямую через beforeinput, минуя обычное событие клавиши.
host.addEventListener('beforeinput', event => {
    if ((!ctrl && !alt) || event.target !== term.textarea || event.isComposing ||
        event.inputType !== 'insertText' || !event.data || !event.cancelable) return;
    event.preventDefault();
    keyboardInput(event.data);
}, true);
// Блокируем OSC 52. Буфер обмена доступен только по действию пользователя.
term.parser.registerOscHandler(52, () => true);
const arrows = { ArrowUp: 'A', ArrowDown: 'B', ArrowRight: 'C', ArrowLeft: 'D', Home: 'H', End: 'F' };
const direct = {
    CtrlC: '\x03', CtrlD: '\x04', CtrlL: '\x0c', CtrlX: '\x18', CtrlZ: '\x1a'
};
const paging = { PageUp: 5, PageDown: 6 };

function key(name) {
    switch (name) {
        case 'Control': modifiers(!ctrl, alt); term.focus(); return;
        case 'Alt': modifiers(ctrl, !alt); term.focus(); return;
        case 'SelectAll': term.selectAll(); return;
        case 'Copy': bridge.copy(term.getSelection()); return;
        case 'Bottom': term.scrollToBottom(); return;
    }
    term.focus();
    const modifier = 1 + Number(alt) * 2 + Number(ctrl) * 4;
    let data = direct[name];
    if (arrows[name]) {
        const prefix = modifier !== 1 ? '[1;' + modifier :
            term.modes.applicationCursorKeysMode ? 'O' : '[';
        data = escape + prefix + arrows[name];
    } else if (paging[name]) {
        data = escape + '[' + paging[name] + (modifier === 1 ? '' : ';' + modifier) + '~';
    } else if (name === 'Escape' || name === 'Tab') {
        data = (alt ? escape : '') + (name === 'Escape' ? escape : '\t');
    }
    if (!data) return;
    modifiers(false, false);
    send(data);
}

function resize() {
    if (host.clientWidth < 20 || host.clientHeight < 16) return;
    fit.fit();
    bridge.resize(term.cols, term.rows);
}

new ResizeObserver(resize).observe(host);
resize();
window.terminalUi = {
    reset() {
        term.reset();
        term.clear();
        modifiers(false, false);
    },
    write(base64, sequence) {
        const bytes = Uint8Array.from(atob(base64), char => char.charCodeAt(0));
        term.write(bytes, () => bridge.rendered(sequence));
    },
    key,
    fontSize(size) {
        term.options.fontSize = size;
        resize();
    },
    language(language, title) {
        document.documentElement.lang = language;
        document.title = title;
        document.getElementById('terminal').setAttribute('aria-label', title);
    },
    paste(text) {
        modifiers(false, false);
        term.focus();
        term.paste(text);
    }
};
