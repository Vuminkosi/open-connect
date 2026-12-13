import http from 'node:http';
import net from 'node:net';
import dns from 'node:dns';
import { timingSafeEqual } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const allowedHosts = Object.freeze({ meta: 'api.meta.ai', clamav: 'database.clamav.net' });

// Prefer IPv6 for Meta while allowing Node to fall back when IPv6 is unreachable.
export function createEgressLookup(target, lookup = dns.lookup) {
    if (!Object.hasOwn(allowedHosts, target) || typeof lookup !== 'function')
        throw new TypeError('Invalid egress resolver configuration.');
    return (hostname, options, callback) => lookup(hostname, {
        ...options, order: target === 'meta' ? 'ipv6first' : 'verbatim',
    }, callback);
}

// Each instance has one fixed destination; clients must establish and verify TLS through CONNECT.
export function createMetaEgressProxy({ token, target = 'meta', dial, maxConnections = 64 }) {
    if (typeof token !== 'string' || !/^[A-Za-z0-9_-]{32,128}$/.test(token) ||
        typeof target !== 'string' || !Object.hasOwn(allowedHosts, target) ||
        !Number.isInteger(maxConnections) || maxConnections < 1 || maxConnections > 256 ||
        (dial !== undefined && typeof dial !== 'function'))
        throw new TypeError('Invalid egress relay configuration.');
    const host = allowedHosts[target];
    const destination = `${host}:443`;
    dial ??= () => net.connect({ host, port: 443, autoSelectFamily: true, lookup: createEgressLookup(target) });
    const expected = Buffer.from('Basic ' + Buffer.from(`openconnect:${token}`).toString('base64'));
    let active = 0;
    const server = http.createServer((_request, response) => {
        response.writeHead(405, { connection: 'close', 'cache-control': 'no-store' });
        response.end();
    });
    server.maxHeadersCount = 32;
    server.headersTimeout = 5000;
    server.requestTimeout = 10000;
    server.on('connect', (request, client, head) => {
        const reject = status => {
            const challenge = status.startsWith('407 ') ? 'Proxy-Authenticate: Basic realm="OpenConnect Meta Relay"\r\n' : '';
            client.end(`HTTP/1.1 ${status}\r\n${challenge}Connection: close\r\nContent-Length: 0\r\n\r\n`);
        };
        const credentials = request.rawHeaders.filter((_, index) => index % 2 === 0 && request.rawHeaders[index].toLowerCase() === 'proxy-authorization');
        const supplied = Buffer.from(request.headers['proxy-authorization'] ?? '');
        if (credentials.length !== 1 || supplied.length !== expected.length || !timingSafeEqual(supplied, expected)) {
            reject('407 Proxy Authentication Required'); return;
        }
        const hosts = request.rawHeaders.filter((_, index) => index % 2 === 0 && request.rawHeaders[index].toLowerCase() === 'host');
        if (request.url !== destination || hosts.length !== 1 ||
            (request.headers.host !== destination && request.headers.host !== host) || head.length > 16384) {
            reject('403 Forbidden'); return;
        }
        if (active >= maxConnections) { reject('503 Service Unavailable'); return; }
        active++;
        let upstream;
        let finished = false;
        const close = () => {
            if (finished) return;
            finished = true;
            active--;
            client.destroy();
            upstream?.destroy();
        };
        try {
            upstream = dial();
            client.on('error', close); client.on('close', close); client.setTimeout(120000, close);
            upstream.on('error', close); upstream.on('close', close); upstream.setTimeout(120000, close);
            const timer = setTimeout(close, 5000);
            upstream.once('connect', () => {
                clearTimeout(timer);
                if (finished) return;
                client.write('HTTP/1.1 200 Connection Established\r\n\r\n');
                if (head.length) upstream.write(head);
                client.pipe(upstream); upstream.pipe(client);
            });
            upstream.once('close', () => clearTimeout(timer));
        } catch { close(); }
    });
    server.on('clientError', (_error, socket) => socket.destroy());
    return server;
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
    try {
        const path = process.env.OC_META_EGRESS_TOKEN_FILE;
        if (typeof path !== 'string' || !path.startsWith('/')) throw new Error('invalid token file');
        const data = readFileSync(path);
        if (data.length > 130 || [...data].some(byte => byte > 127)) throw new Error('invalid token file');
        const token = data.toString('ascii').replace(/\r?\n$/, '');
        const server = createMetaEgressProxy({ token, target: process.env.OC_EGRESS_TARGET ?? 'meta' });
        server.listen(8080, '0.0.0.0');
    } catch {
        process.stderr.write('Egress relay configuration is unavailable.\n');
        process.exitCode = 1;
    }
}
