import https from 'node:https';
import { parseUniqueJson } from './classification-request.mjs';
import { isValidTraceparent } from './trace-context.mjs';

const guid = /^(?!00000000-0000-0000-0000-000000000000)[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i;

// Worker readiness checks the control plane and then the external provider;
// each may take up to five seconds before the worker can respond.
export function createInferenceProbe({ origin, ca, certificate, privateKey, workerToken, deploymentId, modelId, modelRevision, modelDigest, timeoutMs = 15000 }) {
    const url = new URL(origin);
    if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' || url.search || url.hash ||
        !ca || !certificate || !privateKey || typeof workerToken !== 'string' || !/^[\x21-\x7e]{1,512}$/.test(workerToken) ||
        !guid.test(deploymentId ?? '') || typeof modelId !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}$/.test(modelId) ||
        typeof modelRevision !== 'string' || !modelRevision.trim() || modelRevision.length > 256 ||
        typeof modelDigest !== 'string' || !/^sha256:[0-9a-f]{64}$/.test(modelDigest) ||
        !Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 30000)
        throw new TypeError('Invalid inference probe configuration.');
    return Object.freeze({
        probe(signal, traceparent) {
            if (signal?.aborted) return Promise.resolve(false);
            return new Promise(resolve => {
                let done = false; let timer;
                const finish = value => { if (!done) { done = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL('/internal/cloud/v1/inference/ready', url), {
                        method: 'GET', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${workerToken}`, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.statusCode !== 200 || response.headers['content-encoding']) { response.destroy(); finish(false); return; }
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(false); } else chunks.push(chunk); });
                        response.on('error', () => finish(false)); response.on('aborted', () => finish(false));
                        response.on('end', () => {
                            try {
                                const value = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(Buffer.concat(chunks)));
                                const allowedKeys = new Set(['status', 'deploymentId', 'modelId', 'modelRevision', 'modelDigest', 'operations', 'activeExecutions', 'maxConcurrency', 'providers']);
                                const keys = value && typeof value === 'object' && !Array.isArray(value) ? Object.keys(value) : [];
                                const validProviders = value?.providers === undefined || (value.providers !== null && typeof value.providers === 'object' && !Array.isArray(value.providers));
                                finish(keys.length >= 8 && keys.length <= 9 && keys.every(key => allowedKeys.has(key)) && validProviders &&
                                    value.status === 'ready' && typeof value.deploymentId === 'string' && value.deploymentId.toLowerCase() === deploymentId.toLowerCase() &&
                                    value.modelId === modelId && value.modelRevision === modelRevision && value.modelDigest === modelDigest &&
                                    Array.isArray(value.operations) && value.operations.length === 1 && value.operations[0] === 'chat' &&
                                    value.maxConcurrency === 1 && Number.isInteger(value.activeExecutions) && value.activeExecutions >= 0 && value.activeExecutions <= 1);
                            } catch { finish(false); }
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(false); }, timeoutMs);
                    request.on('error', () => finish(false)); request.end();
                } catch { finish(false); }
            });
        },
    });
}
