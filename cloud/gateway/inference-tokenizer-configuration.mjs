import { createLocalInferenceTokenizer } from './inference-tokenizer.mjs';
import { createMetaContextBoundQuote, DEFAULT_META_MODEL_ID } from './inference-meta-quote.mjs';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { isAbsolute } from 'node:path';
import { parseUniqueJson } from './classification-request.mjs';

const approvedMetaModels = new Set(['muse-spark-1.3-contributor', 'muse-spark-1.3']);

// Only the opt-in gateway deployment can select a pre-provisioned model.
export function inferenceTokenizerFromEnvironment(environment, read = readFileSync) {
    const enabled = environment.CLOUD_INFERENCE_TOKENIZER_ENABLED ?? 'false';
    if (enabled === 'false') return undefined;
    if (enabled !== 'true') throw new Error('Invalid Cloud inference tokenizer configuration.');
    const provider = environment.CLOUD_INFERENCE_PROVIDER ?? 'local-gguf';
    if (provider === 'meta-model-api') {
        if (environment.CLOUD_INFERENCE_CONTRACT_VERSION !== 'meta-contract-v1') throw new Error('Meta provider contract version is required.');
        const path = environment.CLOUD_INFERENCE_META_CONTRACT_FILE;
        if (typeof path !== 'string' || !isAbsolute(path)) throw new Error('Meta provider contract is required.');
        const bytes = read(path);
        if (!Buffer.isBuffer(bytes) || bytes.length < 1 || bytes.length > 4096 ||
            'sha256:' + createHash('sha256').update(bytes).digest('hex') !== environment.CLOUD_INFERENCE_MODEL_DIGEST)
            throw new Error('Invalid Meta provider contract digest.');
        const modelId = environment.CLOUD_INFERENCE_MODEL_ID || environment.OpenConnect__ReasoningModel || DEFAULT_META_MODEL_ID;
        const manifest = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
        if (!manifest || typeof manifest !== 'object' || Array.isArray(manifest) || Object.keys(manifest).length !== 6 ||
            manifest.schemaVersion !== 'openconnect.cloud.meta-contract/v1' || manifest.provider !== 'meta-model-api' ||
            manifest.origin !== 'https://api.meta.ai/v1' || !approvedMetaModels.has(manifest.modelId) ||
            manifest.modelId !== modelId || manifest.modelRevision !== environment.CLOUD_INFERENCE_MODEL_REVISION ||
            manifest.contextWindow !== 1048576) throw new Error('Invalid Meta provider contract.');
        return createMetaContextBoundQuote({ modelId,
            modelRevision: environment.CLOUD_INFERENCE_MODEL_REVISION, modelDigest: environment.CLOUD_INFERENCE_MODEL_DIGEST });
    }
    if (provider !== 'local-gguf') throw new Error('Unsupported Cloud inference provider.');
    const integer = (name, fallback) => {
        const value = environment[name] ?? fallback;
        return typeof value === 'string' && /^[1-9][0-9]*$/.test(value) ? Number(value) : NaN;
    };
    return createLocalInferenceTokenizer({ python: '/app/workers/inference/.venv/bin/python',
        pythonPath: '/app/workers/inference/src', model: {
            path: environment.CLOUD_INFERENCE_MODEL_PATH,
            id: environment.CLOUD_INFERENCE_MODEL_ID,
            revision: environment.CLOUD_INFERENCE_MODEL_REVISION,
            digest: environment.CLOUD_INFERENCE_MODEL_DIGEST,
            format: environment.CLOUD_INFERENCE_MODEL_FORMAT,
            licenseAccepted: environment.CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED === 'true',
            artifactReviewed: environment.CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED === 'true',
            contextTokens: integer('CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS', '4096'),
            threads: integer('CLOUD_INFERENCE_MODEL_THREADS', '2'),
        } });
}
