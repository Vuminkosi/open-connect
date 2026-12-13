import { closeSync, openSync, readSync } from 'node:fs';
import { isAbsolute } from 'node:path';
import { parseUniqueJson } from './classification-request.mjs';

const keys = ['CLOUD_INFERENCE_DEPLOYMENT_ID', 'CLOUD_LIVEUI_DEPLOYMENT_ID', 'CLOUD_VOICE_DEPLOYMENT_ID'];
const uuid = /^(?!00000000-0000-0000-0000-000000000000$)[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

function readLimited(path) {
    const handle = openSync(path, 'r');
    try {
        const buffer = Buffer.alloc(4097);
        let size = 0;
        while (size < buffer.length) {
            const count = readSync(handle, buffer, size, buffer.length - size, null);
            if (count === 0) break;
            size += count;
        }
        return buffer.subarray(0, size);
    } finally {
        closeSync(handle);
    }
}

export function deploymentBindingsFromEnvironment(environment, read = readLimited) {
    const path = environment.OPENCONNECT_DEPLOYMENT_BINDINGS_FILE;
    if (path === undefined) return environment;
    if (typeof path !== 'string' || !isAbsolute(path)) throw new Error('Deployment bindings are unavailable.');
    try {
        const bytes = read(path);
        if (!Buffer.isBuffer(bytes) || bytes.length < 1 || bytes.length > 4096) throw new Error();
        const parsed = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
        if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed) || Object.keys(parsed).length !== keys.length ||
            keys.some(key => typeof parsed[key] !== 'string' || !uuid.test(parsed[key])) ||
            new Set(keys.map(key => parsed[key])).size !== keys.length ||
            keys.some(key => environment[key] && environment[key] !== parsed[key])) throw new Error();
        return { ...environment, ...parsed };
    } catch {
        throw new Error('Deployment bindings are unavailable.');
    }
}
