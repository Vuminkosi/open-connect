import { test } from 'node:test';
import assert from 'node:assert/strict';
import https from 'node:https';
import { EventEmitter } from 'node:events';
import { createInferenceProbe } from './inference-probe.mjs';

const options = { origin: 'https://localhost', ca: 'invalid', certificate: 'invalid', privateKey: 'invalid', workerToken: 'token',
    deploymentId: '11111111-1111-1111-1111-111111111111', modelId: 'model', modelRevision: 'revision', modelDigest: 'sha256:' + 'a'.repeat(64) };
test('inference probe rejects unsafe configuration and fails closed on invalid TLS or cancellation', async () => {
    for (const origin of ['http://localhost', 'https://user:pass@localhost', 'https://localhost/path'])
        assert.throws(() => createInferenceProbe({ ...options, origin }));
    assert.throws(() => createInferenceProbe({ ...options, deploymentId: 'invalid' }));
    assert.throws(() => createInferenceProbe({ ...options, modelDigest: 'invalid' }));
    const probe = createInferenceProbe(options);
    const cancelled = new AbortController(); cancelled.abort();
    assert.equal(await probe.probe(cancelled.signal), false);
    assert.equal(await probe.probe(), false);
});

test('inference readiness allows a valid response after both sequential checks', async () => {
    const original = https.request;
    https.request = (_url, _settings, callback) => {
        const request = new EventEmitter();
        request.destroy = () => {};
        request.end = () => setTimeout(() => {
            const response = new EventEmitter();
            response.statusCode = 200;
            response.headers = {};
            callback(response);
            response.emit('data', Buffer.from(JSON.stringify({ status: 'ready', deploymentId: options.deploymentId,
                modelId: options.modelId, modelRevision: options.modelRevision, modelDigest: options.modelDigest,
                operations: ['chat'], activeExecutions: 0, maxConcurrency: 1,
                providers: { primaryProvider: 'meta-model-api', fallbackEnabled: false } })));
            response.emit('end');
        }, 5200);
        return request;
    };
    try {
        assert.equal(await createInferenceProbe(options).probe(), true);
    } finally {
        https.request = original;
    }
});
