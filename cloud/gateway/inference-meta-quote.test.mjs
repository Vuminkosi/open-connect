import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHmac } from 'node:crypto';
import { createMetaContextBoundQuote, DEFAULT_META_MODEL_ID } from './inference-meta-quote.mjs';
import { withInferenceAdmission } from './inference-admission.mjs';
import { createFingerprintKeyring } from './request-fingerprint.mjs';

const modelId = 'muse-spark-1.3';
const modelRevision = 'approved-provider-contract';
const modelDigest = 'sha256:' + 'a'.repeat(64);
const deployment = { modelRevision, modelDigest };
const request = { schemaVersion: 'openconnect.cloud.inference.worker/v1', requestId: '11111111-1111-1111-1111-111111111111',
    modelId, input: { messages: [{ role: 'user', content: 'fixture' }], maxTokens: 20, stream: false } };
const key = Buffer.alloc(32, 7);

test('Meta quote reserves the documented context bound and binds the exact worker payload', async () => {
    const quote = createMetaContextBoundQuote({ modelId, modelRevision, modelDigest });
    const payload = Buffer.from(JSON.stringify(request));
    assert.equal(await quote.ready(), true);
    assert.deepEqual(await quote.quote({ payload, key, deployment }), {
        requestId: request.requestId, modelId, maxOutputTokens: 20, inputTokenUpperBound: 1048576,
        workerPayloadFingerprint: createHmac('sha256', key).update(payload).digest('base64'),
    });
});

test('Meta quote refuses unsupported models, changed deployments and unsupported requests', async () => {
    assert.throws(() => createMetaContextBoundQuote({ modelId: 'other', modelRevision, modelDigest }));
    const quote = createMetaContextBoundQuote({ modelId, modelRevision, modelDigest });
    const payload = Buffer.from(JSON.stringify(request));
    assert.equal(await quote.quote({ payload, key, deployment: { ...deployment, modelRevision: 'other' } }), null);
    assert.equal(await quote.quote({ payload, key, deployment: { ...deployment, modelDigest: 'sha256:' + 'b'.repeat(64) } }), null);
    assert.equal(await quote.quote({ payload, key: Buffer.alloc(31), deployment }), null);
    assert.equal(await quote.quote({ payload, key, deployment, signal: AbortSignal.abort() }), null);
    for (const input of [ { ...request.input, stream: true },
        { ...request.input, messages: [{ role: 'tool', content: 'fixture' }] } ]) {
        assert.equal(await quote.quote({ payload: Buffer.from(JSON.stringify({ ...request, input })), key, deployment }), null);
    }
    assert.equal(await quote.quote({ payload: Buffer.from('{"modelId":"x","modelId":"y"}'), key, deployment }), null);
    quote.dispose();
    assert.equal(await quote.ready(), false);
    assert.equal(await quote.quote({ payload, key, deployment }), null);
});

test('inference admission reserves the Meta context bound before dispatch', async () => {
    const quote = createMetaContextBoundQuote({ modelId, modelRevision, modelDigest });
    const keyring = createFingerprintKeyring({ activeKeyId: 'key', keys: [{ id: 'key', key: Buffer.alloc(32, 9) }] });
    const calls = [];
    const controlPlane = {
        findInferenceFingerprintKey: async () => ({ status: 'not_found' }),
        inspectInference: async () => { calls.push('inspect'); return { allowed: true, code: 'allowed' }; },
        reserveInference: async (_, reservation) => {
            calls.push('reserve');
            assert.equal(reservation.reservedTokens, 1048596);
            return { status: 'reserved', reservationId: request.requestId };
        },
        claimInference: async () => { calls.push('claim'); return { status: 'claimed', claimId: request.requestId }; },
    };
    const body = Buffer.from(JSON.stringify({ ...request, schemaVersion: 'openconnect.cloud.inference/v1',
        capability: 'inference.chat', expiresAt: new Date(Date.now() + 60000).toISOString() }));
    try {
        const result = await withInferenceAdmission({ credential: 'fixture', body, deployment,
            identity: { tenantId: '22222222-2222-2222-2222-222222222222', applicationId: '33333333-3333-3333-3333-333333333333' } },
        { controlPlane, keyring, quote: quote.quote }, async claim => {
            calls.push('dispatch');
            assert.equal(claim.reservedTokens, 1048596);
            return { status: 'fixture' };
        });
        assert.equal(result.status, 'fixture');
        assert.deepEqual(calls, ['inspect', 'reserve', 'claim', 'dispatch']);
    } finally { quote.dispose(); keyring.dispose(); }
});

test('Meta quote defaults to muse-spark-1.3-contributor and admits contributor requests', async () => {
    assert.equal(DEFAULT_META_MODEL_ID, 'muse-spark-1.3-contributor');
    const quote = createMetaContextBoundQuote({ modelRevision, modelDigest });
    const contributorRequest = { ...request, modelId: 'muse-spark-1.3-contributor' };
    const payload = Buffer.from(JSON.stringify(contributorRequest));
    try {
        assert.deepEqual(await quote.quote({ payload, key, deployment }), {
            requestId: contributorRequest.requestId, modelId: 'muse-spark-1.3-contributor',
            maxOutputTokens: 20, inputTokenUpperBound: 1048576,
            workerPayloadFingerprint: createHmac('sha256', key).update(payload).digest('base64'),
        });
    } finally { quote.dispose(); }
});

test('Meta quote binds the tool schema and tool result to the worker payload', async () => {
    const quote = createMetaContextBoundQuote({ modelId, modelRevision, modelDigest });
    const toolRequest = { ...request, input: { ...request.input,
        messages: [{ role: 'user', content: 'look up a guide' },
            { role: 'assistant', content: '', tool_calls: [{ id: 'call-1', type: 'function', function: { name: 'lookup', arguments: '{"id":"v1"}' } }] },
            { role: 'tool', content: 'guide', tool_call_id: 'call-1' }],
        tools: [{ type: 'function', function: { name: 'lookup', parameters: { type: 'object', properties: { id: { type: 'string' } } } } }],
        tool_choice: 'auto' } };
    const payload = Buffer.from(JSON.stringify(toolRequest));
    try {
        const result = await quote.quote({ payload, key, deployment });
        assert.equal(result.workerPayloadFingerprint, createHmac('sha256', key).update(payload).digest('base64'));
        assert.equal(result.inputTokenUpperBound, 1048576);
    } finally { quote.dispose(); }
});
