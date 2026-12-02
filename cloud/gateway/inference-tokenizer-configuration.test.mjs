import { test } from 'node:test';
import assert from 'node:assert/strict';
import { inferenceTokenizerFromEnvironment } from './inference-tokenizer-configuration.mjs';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const config = { CLOUD_INFERENCE_TOKENIZER_ENABLED: 'true', CLOUD_INFERENCE_MODEL_PATH: '/models/model.gguf',
    CLOUD_INFERENCE_MODEL_ID: 'model', CLOUD_INFERENCE_MODEL_REVISION: 'revision',
    CLOUD_INFERENCE_MODEL_DIGEST: 'sha256:' + 'a'.repeat(64), CLOUD_INFERENCE_MODEL_FORMAT: 'chatml',
    CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED: 'true', CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED: 'true' };

test('tokenizer is opt-in and requires complete approved model configuration', () => {
    assert.equal(inferenceTokenizerFromEnvironment({}), undefined);
    assert.throws(() => inferenceTokenizerFromEnvironment({ CLOUD_INFERENCE_TOKENIZER_ENABLED: 'yes' }));
    for (const changes of [
        { CLOUD_INFERENCE_MODEL_PATH: 'relative' }, { CLOUD_INFERENCE_MODEL_DIGEST: 'invalid' },
        { CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED: 'false' }, { CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED: undefined },
        { CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS: '512.0' }, { CLOUD_INFERENCE_MODEL_THREADS: '0' },
    ]) assert.throws(() => inferenceTokenizerFromEnvironment({ ...config, ...changes }));
    const tokenizer = inferenceTokenizerFromEnvironment(config);
    assert.equal(typeof tokenizer.quote, 'function');
    tokenizer.dispose();
});

test('Meta uses its conservative local quote without a GGUF file', async () => {
    const manifest = Buffer.from(JSON.stringify({ schemaVersion: 'openconnect.cloud.meta-contract/v1', provider: 'meta-model-api',
        origin: 'https://api.meta.ai/v1', modelId: 'muse-spark-1.3', modelRevision: 'contract-revision', contextWindow: 1048576 }));
    const meta = { CLOUD_INFERENCE_TOKENIZER_ENABLED: 'true', CLOUD_INFERENCE_PROVIDER: 'meta-model-api',
        CLOUD_INFERENCE_CONTRACT_VERSION: 'meta-contract-v1',
        CLOUD_INFERENCE_MODEL_ID: 'muse-spark-1.3', CLOUD_INFERENCE_MODEL_REVISION: 'contract-revision',
        CLOUD_INFERENCE_META_CONTRACT_FILE: '/secrets/meta-contract.json', CLOUD_INFERENCE_MODEL_DIGEST: 'sha256:' + createHash('sha256').update(manifest).digest('hex') };
    const read = () => manifest;
    const tokenizer = inferenceTokenizerFromEnvironment(meta, read);
    assert.equal(await tokenizer.ready(), true);
    assert.equal(typeof tokenizer.quote, 'function');
    tokenizer.dispose();
    assert.equal(await tokenizer.ready(), false);
    assert.throws(() => inferenceTokenizerFromEnvironment({ ...meta, CLOUD_INFERENCE_MODEL_ID: 'other' }, read));
    assert.throws(() => inferenceTokenizerFromEnvironment({ ...meta, CLOUD_INFERENCE_MODEL_DIGEST: 'invalid' }, read));
    assert.throws(() => inferenceTokenizerFromEnvironment({ ...meta, CLOUD_INFERENCE_PROVIDER: 'unknown' }, read));
    assert.throws(() => inferenceTokenizerFromEnvironment({ ...meta, CLOUD_INFERENCE_CONTRACT_VERSION: 'v1' }, read));
    assert.throws(() => inferenceTokenizerFromEnvironment(meta, () => Buffer.from('changed')));
    const malicious = Buffer.from(manifest.toString().replace('api.meta.ai', 'attacker.example'));
    assert.throws(() => inferenceTokenizerFromEnvironment({ ...meta,
        CLOUD_INFERENCE_MODEL_DIGEST: 'sha256:' + createHash('sha256').update(malicious).digest('hex') }, () => malicious));
});

test('Meta tokenizer defaults to muse-spark-1.3-contributor when CLOUD_INFERENCE_MODEL_ID is omitted', async () => {
    const manifest = Buffer.from(JSON.stringify({ schemaVersion: 'openconnect.cloud.meta-contract/v1', provider: 'meta-model-api',
        origin: 'https://api.meta.ai/v1', modelId: 'muse-spark-1.3-contributor', modelRevision: 'contract-revision', contextWindow: 1048576 }));
    const meta = { CLOUD_INFERENCE_TOKENIZER_ENABLED: 'true', CLOUD_INFERENCE_PROVIDER: 'meta-model-api',
        CLOUD_INFERENCE_CONTRACT_VERSION: 'meta-contract-v1',
        CLOUD_INFERENCE_MODEL_REVISION: 'contract-revision',
        CLOUD_INFERENCE_META_CONTRACT_FILE: '/secrets/meta-contract.json',
        CLOUD_INFERENCE_MODEL_DIGEST: 'sha256:' + createHash('sha256').update(manifest).digest('hex') };
    const tokenizer = inferenceTokenizerFromEnvironment(meta, () => manifest);
    assert.equal(await tokenizer.ready(), true);
    tokenizer.dispose();
});

test('release contributor contract supports gateway admission without a local model', async () => {
    const path = fileURLToPath(new URL('../../infra/beta/meta-provider-contract.json', import.meta.url));
    const digest = 'sha256:' + createHash('sha256').update(readFileSync(path)).digest('hex');
    assert.equal(digest, 'sha256:e1506b61c2f061955539d8af0e45e85150ac8ec63069ce2f82e2808a59b63ffc');
    const tokenizer = inferenceTokenizerFromEnvironment({
        CLOUD_INFERENCE_TOKENIZER_ENABLED: 'true', CLOUD_INFERENCE_PROVIDER: 'meta-model-api',
        CLOUD_INFERENCE_CONTRACT_VERSION: 'meta-contract-v1', CLOUD_INFERENCE_MODEL_ID: 'muse-spark-1.3-contributor',
        CLOUD_INFERENCE_MODEL_REVISION: 'provider-managed-unversioned', CLOUD_INFERENCE_MODEL_DIGEST: digest,
        CLOUD_INFERENCE_META_CONTRACT_FILE: path,
    });
    assert.equal(await tokenizer.ready(), true);
    tokenizer.dispose();
});
