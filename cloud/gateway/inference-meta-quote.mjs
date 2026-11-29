import { createHmac } from 'node:crypto';
import { parseUniqueJson } from './classification-request.mjs';

// The whole documented context window is reserved as an input upper bound.
// This is deliberately conservative and can require a large tenant quota.
export const DEFAULT_META_MODEL_ID = 'muse-spark-1.3-contributor';
const supportedModels = new Map([
    ['muse-spark-1.3-contributor', 1048576],
    ['muse-spark-1.3', 1048576],
]);
const guid = /^(?!00000000-0000-0000-0000-000000000000)[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i;
const only = (value, keys) => value !== null && typeof value === 'object' && !Array.isArray(value) &&
    Object.keys(value).length === keys.length && Object.keys(value).every(key => keys.includes(key));

// This quote is not production-registered. Deployment identity and external
// privacy authorization must be established independently before dispatch.
export function createMetaContextBoundQuote({ modelId = DEFAULT_META_MODEL_ID, modelRevision, modelDigest }) {
    const contextWindow = supportedModels.get(modelId);
    if (!contextWindow || typeof modelRevision !== 'string' || !modelRevision.trim() || modelRevision.length > 256 ||
        !/^sha256:[0-9a-f]{64}$/.test(modelDigest ?? '')) throw new TypeError('Invalid Meta quote configuration.');
    let disposed = false;
    return Object.freeze({
        async ready(signal) { return !disposed && !signal?.aborted; },
        async quote({ payload, key, deployment, signal }) {
            if (disposed || signal?.aborted || !(payload instanceof Uint8Array) || payload.byteLength < 1 || payload.byteLength > 131072 ||
                !(key instanceof Uint8Array) || key.byteLength !== 32 || deployment?.modelRevision !== modelRevision ||
                deployment?.modelDigest !== modelDigest) return null;
            try {
                const request = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(payload));
                if (!only(request, ['schemaVersion', 'requestId', 'modelId', 'input']) ||
                    request.schemaVersion !== 'openconnect.cloud.inference.worker/v1' || !guid.test(request.requestId ?? '') ||
                    request.modelId !== modelId || !only(request.input, ['messages', 'maxTokens', 'stream']) ||
                    request.input.stream !== false || !Number.isInteger(request.input.maxTokens) ||
                    request.input.maxTokens < 1 || request.input.maxTokens > 4096 || !Array.isArray(request.input.messages) ||
                    request.input.messages.length < 1 || request.input.messages.length > 64) return null;
                let length = 0;
                for (const message of request.input.messages) {
                    if (!only(message, ['role', 'content']) || !['system', 'user', 'assistant'].includes(message.role) ||
                        typeof message.content !== 'string' || message.content.length > 32768) return null;
                    length += message.content.length;
                }
                if (length < 1 || length > 65536) return null;
                return { requestId: request.requestId, modelId, maxOutputTokens: request.input.maxTokens,
                    inputTokenUpperBound: contextWindow,
                    workerPayloadFingerprint: createHmac('sha256', key).update(payload).digest('base64') };
            } catch { return null; }
        },
        dispose() { disposed = true; },
    });
}
