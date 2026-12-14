import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { deploymentBindingsFromEnvironment } from './deployment-bindings.mjs';

const data = {
    CLOUD_INFERENCE_DEPLOYMENT_ID: '11111111-1111-1111-1111-111111111111',
    CLOUD_LIVEUI_DEPLOYMENT_ID: '22222222-2222-2222-2222-222222222222',
    CLOUD_VOICE_DEPLOYMENT_ID: '33333333-3333-3333-3333-333333333333',
};
const read = value => () => Buffer.from(value);

test('loads generated deployment identities and preserves unrelated configuration', () => {
    const original = { OPENCONNECT_DEPLOYMENT_BINDINGS_FILE: '/run/bindings.json', PORT: '8091' };
    const result = deploymentBindingsFromEnvironment(original, read(JSON.stringify(data)));
    assert.deepEqual(result, { ...original, ...data });
    assert.equal(original.CLOUD_INFERENCE_DEPLOYMENT_ID, undefined);
    assert.equal(deploymentBindingsFromEnvironment({ PORT: '1' }).PORT, '1');
});

test('rejects conflicting, malformed, duplicated or incomplete identities without exposing data', () => {
    const base = { OPENCONNECT_DEPLOYMENT_BINDINGS_FILE: '/run/bindings.json' };
    const invalid = [
        JSON.stringify({ ...data, CLOUD_VOICE_DEPLOYMENT_ID: data.CLOUD_INFERENCE_DEPLOYMENT_ID }),
        JSON.stringify({ ...data, CLOUD_VOICE_DEPLOYMENT_ID: '00000000-0000-0000-0000-000000000000' }),
        JSON.stringify({ ...data, unexpected: 'private-fixture' }),
        '{"CLOUD_INFERENCE_DEPLOYMENT_ID":"private-fixture","CLOUD_INFERENCE_DEPLOYMENT_ID":"duplicate"}',
        'not-json',
    ];
    for (const value of invalid)
        assert.throws(() => deploymentBindingsFromEnvironment(base, read(value)), { message: 'Deployment bindings are unavailable.' });
    assert.throws(() => deploymentBindingsFromEnvironment({ ...base, CLOUD_VOICE_DEPLOYMENT_ID: data.CLOUD_INFERENCE_DEPLOYMENT_ID },
        read(JSON.stringify(data))), { message: 'Deployment bindings are unavailable.' });
    assert.throws(() => deploymentBindingsFromEnvironment({ OPENCONNECT_DEPLOYMENT_BINDINGS_FILE: 'relative' }),
        { message: 'Deployment bindings are unavailable.' });
});

test('reads a real bounded file and rejects an oversized file', () => {
    const directory = mkdtempSync(join(tmpdir(), 'oc-bindings-'));
    const path = join(directory, 'bindings.json');
    try {
        writeFileSync(path, JSON.stringify(data));
        assert.equal(deploymentBindingsFromEnvironment({ OPENCONNECT_DEPLOYMENT_BINDINGS_FILE: path }).CLOUD_VOICE_DEPLOYMENT_ID,
            data.CLOUD_VOICE_DEPLOYMENT_ID);
        writeFileSync(path, Buffer.alloc(4097, 0x20));
        assert.throws(() => deploymentBindingsFromEnvironment({ OPENCONNECT_DEPLOYMENT_BINDINGS_FILE: path }),
            { message: 'Deployment bindings are unavailable.' });
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});
