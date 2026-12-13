import { test } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import net from 'node:net';
import { createEgressLookup, createMetaEgressProxy } from './meta-egress-proxy.mjs';

const token = 'a'.repeat(40);
const auth = 'Basic ' + Buffer.from('openconnect:' + token).toString('base64');
const listen = server => new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const close = server => new Promise(resolve => server.close(resolve));

function connect(port, target, authorization, hostHeader = target) {
    return new Promise((resolve, reject) => {
        const request = http.request({ host: '127.0.0.1', port, method: 'CONNECT', path: target,
            headers: { host: hostHeader, ...(authorization ? { 'proxy-authorization': authorization } : {}) } });
        request.on('connect', (response, socket, head) => resolve({ response, socket, head }));
        request.on('error', reject);
        request.end();
    });
}

test('Meta resolver prioritizes IPv6 while retaining dual-stack lookup options', () => {
    const calls = [];
    const lookup = (hostname, options, callback) => { calls.push({ hostname, options }); callback(null, []); };
    const callback = () => {};
    createEgressLookup('meta', lookup)('api.meta.ai', { all: true, hints: 0 }, callback);
    createEgressLookup('clamav', lookup)('database.clamav.net', { all: true }, callback);
    assert.deepEqual(calls[0], { hostname: 'api.meta.ai', options: { all: true, hints: 0, order: 'ipv6first' } });
    assert.deepEqual(calls[1], { hostname: 'database.clamav.net', options: { all: true, order: 'verbatim' } });
    assert.throws(() => createEgressLookup('unapproved', lookup));
});

test('IPv4 remains available when the preferred IPv6 connection fails', async () => {
    const upstream = net.createServer(socket => socket.end());
    await listen(upstream);
    const lookup = (_hostname, options, callback) => {
        assert.equal(options.order, 'ipv6first');
        callback(null, [{ address: '::1', family: 6 }, { address: '127.0.0.1', family: 4 }]);
    };
    try {
        const socket = net.connect({ host: 'api.meta.ai', port: upstream.address().port,
            lookup: createEgressLookup('meta', lookup), autoSelectFamily: true,
            autoSelectFamilyAttemptTimeout: 100 });
        await new Promise((resolve, reject) => { socket.once('connect', resolve); socket.once('error', reject); });
        assert.equal(socket.remoteAddress, '127.0.0.1');
        socket.destroy();
    } finally { await close(upstream); }
});

test('Meta egress relay requires a secret and forbids unapproved destinations', async () => {
    assert.throws(() => createMetaEgressProxy({ token: 'short' }));
    let dials = 0;
    const upstream = net.createServer(socket => socket.pipe(socket));
    await listen(upstream);
    const proxy = createMetaEgressProxy({ token, dial: () => { dials++; return net.connect(upstream.address().port, '127.0.0.1'); } });
    await listen(proxy);
    try {
        for (const [target, credential, status] of [
            ['api.meta.ai:443', undefined, 407], ['api.meta.ai:443', 'Basic invalid', 407],
            ['example.com:443', auth, 403], ['api.meta.ai:444', auth, 403], ['api.meta.ai.evil:443', auth, 403],
        ]) {
            const result = await connect(proxy.address().port, target, credential);
            assert.equal(result.response.statusCode, status);
            if (status === 407) assert.match(result.response.headers['proxy-authenticate'], /^Basic realm=/);
            result.socket.destroy();
        }
        assert.equal(dials, 0);
        const result = await connect(proxy.address().port, 'api.meta.ai:443', auth);
        assert.equal(result.response.statusCode, 200);
        const reply = new Promise(resolve => result.socket.once('data', resolve));
        result.socket.write('encrypted-fixture');
        assert.equal((await reply).toString(), 'encrypted-fixture');
        result.socket.destroy();
        assert.equal(dials, 1);
        const websocketTunnel = await connect(proxy.address().port, 'api.meta.ai:443', auth, 'api.meta.ai');
        assert.equal(websocketTunnel.response.statusCode, 200);
        websocketTunnel.socket.destroy();
        const mismatchedHost = await connect(proxy.address().port, 'api.meta.ai:443', auth, 'other.example');
        assert.equal(mismatchedHost.response.statusCode, 403);
        mismatchedHost.socket.destroy();
        assert.equal(dials, 2);
    } finally { await close(proxy); await close(upstream); }
});

test('ClamAV egress relay permits only the official signature endpoint', async () => {
    assert.throws(() => createMetaEgressProxy({ token, target: 'database.clamav.net' }));
    assert.throws(() => createMetaEgressProxy({ token, target: 'constructor' }));
    let dials = 0;
    const upstream = net.createServer(socket => socket.pipe(socket));
    await listen(upstream);
    const proxy = createMetaEgressProxy({ token, target: 'clamav', dial: () => {
        dials++;
        return net.connect(upstream.address().port, '127.0.0.1');
    } });
    await listen(proxy);
    try {
        for (const [destination, credential, status] of [
            ['database.clamav.net:443', undefined, 407],
            ['api.meta.ai:443', auth, 403],
            ['database.clamav.net.evil:443', auth, 403],
            ['database.clamav.net:80', auth, 403],
        ]) {
            const result = await connect(proxy.address().port, destination, credential);
            assert.equal(result.response.statusCode, status);
            result.socket.destroy();
        }
        assert.equal(dials, 0);
        const result = await connect(proxy.address().port, 'database.clamav.net:443', auth);
        assert.equal(result.response.statusCode, 200);
        const reply = new Promise(resolve => result.socket.once('data', resolve));
        result.socket.write('encrypted-database-traffic');
        assert.equal((await reply).toString(), 'encrypted-database-traffic');
        result.socket.destroy();
        assert.equal(dials, 1);
        const defaultPortHost = await connect(proxy.address().port, 'database.clamav.net:443', auth, 'database.clamav.net');
        assert.equal(defaultPortHost.response.statusCode, 200);
        defaultPortHost.socket.destroy();
        const mismatchedHost = await connect(proxy.address().port, 'database.clamav.net:443', auth, 'api.meta.ai');
        assert.equal(mismatchedHost.response.statusCode, 403);
        mismatchedHost.socket.destroy();
        assert.equal(dials, 2);
    } finally { await close(proxy); await close(upstream); }
});
