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
let ctrl = false;
let alt = false;

function send(data) {
    // Модификаторы панели применяются к следующему вводу, в том числе с экранной клавиатуры.
    if (ctrl && /^[\x40-\x5f\x61-\x7a ]$/.test(data)) {
        data = String.fromCharCode(data.toUpperCase().charCodeAt(0) & 31);
    }
    if (alt && !data.startsWith(escape)) data = escape + data;
    ctrl = alt = false;
    term.scrollToBottom();
    bridge.input(data);
}

term.onData(send);
// Блокируем OSC 52. Буфер обмена доступен только по действию пользователя.
term.parser.registerOscHandler(52, () => true);
const arrows = { ArrowUp: 'A', ArrowDown: 'B', ArrowRight: 'C', ArrowLeft: 'D', Home: 'H', End: 'F' };
const direct = {
    Escape: escape, Tab: '\t', PageUp: escape + '[5~', PageDown: escape + '[6~',
    CtrlC: '\x03', CtrlD: '\x04', CtrlZ: '\x1a', CtrlL: '\x0c'
};

function key(name) {
    switch (name) {
        case 'Control': ctrl = !ctrl; term.focus(); return;
        case 'Alt': alt = !alt; term.focus(); return;
        case 'SelectAll': term.selectAll(); return;
        case 'Copy': bridge.copy(term.getSelection()); return;
        case 'Bottom': term.scrollToBottom(); return;
    }
    if (arrows[name]) {
        const modifier = 1 + Number(alt) * 2 + Number(ctrl) * 4;
        const prefix = modifier !== 1 ? '[1;' + modifier :
            term.modes.applicationCursorKeysMode ? 'O' : '[';
        send(escape + prefix + arrows[name]);
    } else if (direct[name]) {
        if (name === 'Tab' && (ctrl || alt)) send(escape + '[1;' + (1 + Number(alt) * 2 + Number(ctrl) * 4) + 'I');
        else send(direct[name]);
    }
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
        ctrl = alt = false;
    },
    write(base64, sequence) {
        const bytes = Uint8Array.from(atob(base64), char => char.charCodeAt(0));
        term.write(bytes, () => bridge.rendered(sequence));
    },
    key,
    paste(text) {
        ctrl = alt = false;
        term.paste(text);
    }
};
