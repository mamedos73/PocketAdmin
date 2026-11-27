const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn, spawnSync } = require('node:child_process');
const { Server, utils } = require('ssh2');

const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'pocketadmin-sftp-'));
const directory = path.join(temporary, 'files');
fs.mkdirSync(directory);
const key = path.join(temporary, 'fixture');
const sshKeygen = spawnSync('ssh-keygen', ['-t', 'ed25519', '-N', '', '-f', key]);
assert.equal(sshKeygen.status, 0);
const hostKey = fs.readFileSync(key);
const pub = utils.parseKey(fs.readFileSync(key + '.pub'));
const fingerprint = 'SHA256:' + crypto.createHash('sha256').update(pub.getPublicSSH()).digest('base64').replace(/=+$/, '');
const sftpServer = process.env.POCKETADMIN_TEST_SFTP_SERVER ??
    (process.platform === 'win32' ? path.join(process.env.SystemRoot, 'System32', 'OpenSSH', 'sftp-server.exe') :
        '/usr/lib/openssh/sftp-server');
const homeSuffix = path.basename(temporary) + '/files';
const clients = new Set();
const sftpClients = new Set();
const children = new Set();
let authenticated = 0;
let opened = 0;
let concurrent = false;
let activePty = 0;
let activeSftp = 0;
let active = false;
let enabled = false;
const actions = [];
const testUnit = "pocketadmin-fixture.service";

// Изолированный SSH-стенд имитирует ответы systemd. Ни одна команда не передаётся оболочке хоста.
function systemdResponse(command) {
    const selected = command.match(/ -- '([a-z-]+\.service)'$/)?.[1];
    const installed = enabled ? 'enabled' : 'disabled';
    if (command.includes('list-unit-files'))
        return [0, `${testUnit} ${installed} enabled\ninstalled-only.service static -\nssh.service enabled enabled\n`];
    if (command.includes('list-units'))
        return [0, `\u25cf ${testUnit} loaded ${active ? 'active running' : 'inactive dead'} PocketAdmin isolated fixture\n`];
    if (command.includes(' show --property=')) {
        const named = selected === 'remote-access.service' ? 'ssh.service' : selected;
        return [0, [
            'Id=' + named, 'Names=' + named, 'Description=PocketAdmin isolated fixture', 'LoadState=loaded',
            'ActiveState=' + (active ? 'active' : 'inactive'), 'SubState=' + (active ? 'running' : 'dead'),
            'UnitFileState=' + installed, 'MainPID=' + (active ? '735' : '0'),
            'ExecMainStartTimestamp=' + (active ? 'Fri 2026-11-27 10:20:01 UTC' : ''),
            'CPUUsageNSec=850000', 'MemoryCurrent=4096', 'TasksCurrent=1', 'CanStart=yes', 'CanStop=yes',
            'FragmentPath=/etc/systemd/system/' + named,
            'ConsistsOf=' + (selected === 'linked.service' ? 'tailscaled.service' : '')
        ].join('\n') + '\n'];
    }
    if (command.includes(' cat -- '))
        return [0, '[Install]\nWantedBy=multi-user.target\n' +
            (selected === 'install-links.service' ? 'Also=ssh.service\n' : '')];
    if (command.includes('pkcheck --action-id')) {
        assert.match(command, /--process "\$\$,\$\{20\},\$uid"/);
        assert.match(command, /--detail unit '[a-z-]+\.service' --detail verb '(start|stop|restart|enable|disable)'$/);
        if (command.includes("'unauthorized.service'")) return [1, ''];
        assert.ok(command.includes(`'${testUnit}'`));
        return [0, ''];
    }
    if (command.includes('journalctl --system'))
        return [0, command.includes("'bulk-journal.service'") ? 'fixture\n'.repeat(34000) : '2026-11-27T10:20:01+00:00 fixture journal\n'];
    const operation = command.match(/ (start|stop|restart|enable|disable) -- '([a-z-]+\.service)'$/);
    if (operation) {
        assert.equal(operation[2], testUnit, 'Only the isolated service can reach a changing request');
        actions.push(operation[1]);
        if (operation[1] === 'start' || operation[1] === 'restart') active = true;
        if (operation[1] === 'stop') active = false;
        if (operation[1] === 'enable' || operation[1] === 'disable') enabled = operation[1] === 'enable';
        return [0, ''];
    }
    return null;
}

const server = new Server({ hostKeys: [hostKey] }, client => {
    clients.add(client);
    client.on('error', () => {});
    client.on('close', () => {
        clients.delete(client);
        sftpClients.delete(client);
    });
    client.on('authentication', context => {
        if (context.username !== 'fixture' || context.method !== 'publickey' ||
            !context.key.data.equals(pub.getPublicSSH())) return context.reject(['publickey']);
        if (context.signature) {
            if (pub.verify(context.blob, context.signature, context.hashAlgo) !== true)
                return context.reject(['publickey']);
            authenticated++;
        }
        context.accept();
    });
    client.on('ready', () => client.on('session', accept => {
        const session = accept();
        session.on('pty', open => open());
        session.on('shell', open => {
            activePty++;
            const channel = open();
            channel.on('error', () => {});
            channel.on('close', () => activePty--);
            channel.on('data', bytes => channel.write(bytes));
        });
        session.on('exec', (open, _, info) => {
            const channel = open();
            if (info.command === 'pocketadmin-fixture-timeout') return;
            if (info.command.startsWith('export LC_ALL=C SYSTEMD_COLORS=0 SYSTEMD_PAGER=cat; ')) {
                const program = systemdResponse(info.command);
                assert.ok(program, 'Unexpected command reached the isolated systemd fixture');
                channel.write(program[1]);
                channel.exit(program[0]);
                channel.end();
                return;
            }
            const bootstrap = { hostname: 'fixture', 'uname -r': 'fixture', 'cat /proc/uptime': '100 1' };
            if (!(info.command in bootstrap) && activePty > 0 && activeSftp > 0) concurrent = true;
            channel.write(bootstrap[info.command] ?? '@stat\ncpu 3 0 4 80 6 0 0 0\n');
            channel.exit(0);
            channel.end();
            if (!(info.command in bootstrap) && opened === 1)
                for (const connection of sftpClients) connection.end();
        });
        session.on('subsystem', (open, reject, request) => {
            if (request.name !== 'sftp') return reject();
            const process = spawn(sftpServer, ['-d', directory], { cwd: directory });
            const channel = open();
            children.add(process);
            sftpClients.add(client);
            activeSftp++;
            opened++;
            channel.on('error', () => {});
            process.stdin.on('error', () => {});
            process.stderr.on('data', () => {});
            process.on('error', () => channel.close());
            channel.on('close', () => process.kill());
            process.on('close', () => {
                children.delete(process);
                activeSftp--;
                channel.end();
            });
            channel.pipe(process.stdin);
            process.stdout.pipe(channel);
        });
    }));
});

server.listen(0, '127.0.0.1', () => {
    const child = spawn('dotnet', [path.join(__dirname, 'bin', 'Debug', 'net11.0', 'SftpChecks.dll'),
        String(server.address().port), fingerprint, key, homeSuffix], { stdio: 'inherit' });
    const timeout = setTimeout(() => child.kill(), 50000);
    child.on('close', code => {
        clearTimeout(timeout);
        for (const client of clients) client.end();
        for (const serverProcess of children) serverProcess.kill();
        server.close(() => {
            // Remove only a directory this process created under the system temporary directory.
            const resolved = fs.realpathSync(temporary);
            const parent = fs.realpathSync(os.tmpdir());
            assert.equal(path.dirname(resolved), parent);
            assert.ok(path.basename(resolved).startsWith('pocketadmin-sftp-'));
            fs.rmSync(resolved, { recursive: true, force: true, maxRetries: 3 });
            assert.equal(code, 0);
            assert.equal(authenticated, 3);
            assert.equal(opened, 2);
            assert.equal(concurrent, true);
            assert.deepEqual(actions, ['start', 'restart', 'enable', 'disable', 'stop']);
        });
    });
});
