import https from 'node:https';
import { isValidTraceparent } from './trace-context.mjs';
import { parseUniqueJson } from './classification-request.mjs';

const denied = () => ({ authorized: false, code: 'capability_unavailable' });
const safeCodes = new Set(['unauthorized', 'forbidden', 'invalid_request', 'capability_unavailable',
    'capability_not_entitled', 'capability_disabled', 'dependency_not_enabled']);
const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const validId = value => typeof value === 'string' && guid.test(value) && value !== '00000000-0000-0000-0000-000000000000';

// Configuration is deployment-owned; callers never choose a destination or certificates.
export function createCloudAuthorizationClient({ origin, ca, certificate, privateKey, timeoutMs = 5000 }) {
    const url = new URL(origin);
    if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' || url.search || url.hash ||
        !ca || !certificate || !privateKey || !Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 30000)
        throw new TypeError('Invalid Cloud authorization client configuration.');
    const endpoint = new URL('/cloud/internal/v1/authorize', url);
    return {
        isReady(signal, traceparent) {
            if (signal?.aborted) return Promise.resolve(false);
            return new Promise(resolve => {
                let finished = false; let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/gateway/ready', url), {
                        method: 'GET', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { 'cache-control': 'no-store', ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.statusCode !== 200 || response.headers['content-encoding']) { response.destroy(); finish(false); return; }
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(false); } else chunks.push(chunk); });
                        response.on('error', () => finish(false)); response.on('aborted', () => finish(false));
                        response.on('end', () => {
                            try { const result = JSON.parse(Buffer.concat(chunks).toString('utf8')); finish(result && typeof result === 'object' && !Array.isArray(result) && Object.keys(result).length === 1 && result.status === 'ready'); }
                            catch { finish(false); }
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(false); }, timeoutMs);
                    request.on('error', () => finish(false)); request.end();
                } catch { finish(false); }
            });
        },
        authorize(credential, capability, signal, traceparent) {
            if (typeof credential !== 'string' || credential.length < 1 || credential.length > 160 ||
                typeof capability !== 'string' || capability.length < 1 || capability.length > 80 || signal?.aborted)
                return Promise.resolve(denied());
            const body = Buffer.from(JSON.stringify({ credential, capability }), 'utf8');
            if (body.length > 4096) return Promise.resolve(denied());
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(endpoint, {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true,
                        headers: { 'content-type': 'application/json', 'content-length': body.length, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                        signal,
                    }, response => {
                        const chunks = [];
                        let size = 0;
                        response.on('data', chunk => {
                            size += chunk.length;
                            if (size > 8192) { response.destroy(); finish(denied()); }
                            else chunks.push(chunk);
                        });
                        response.on('error', () => finish(denied()));
                        response.on('aborted', () => finish(denied()));
                        response.on('end', () => {
                            try {
                                const value = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (response.statusCode === 200 && value.authorized === true && value.code === 'authorized' &&
                                    value.identity && validId(value.identity.credentialId) && validId(value.identity.tenantId) &&
                                    validId(value.identity.applicationId) && ['Development', 'Staging', 'Production'].includes(value.identity.environment))
                                    return finish(value);
                                if ([400, 401, 403, 503].includes(response.statusCode) && value.authorized === false &&
                                    value.identity == null && safeCodes.has(value.code)) return finish({ authorized: false, code: value.code });
                            } catch { /* Do not expose remote diagnostics. */ }
                            finish(denied());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(denied()); }, timeoutMs);
                    request.on('error', () => { body.fill(0); finish(denied()); });
                    request.end(body, () => body.fill(0));
                } catch { body.fill(0); finish(denied()); }
            });
        },
        findClassificationFingerprintKey(credential, requestId, signal, traceparent) {
            const unavailable = () => ({ status: 'unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(requestId) || signal?.aborted)
                return Promise.resolve(unavailable());
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL(`/cloud/internal/v1/classification/quota/fingerprint-key/${requestId}`, url), {
                        method: 'GET', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.statusCode !== 200) { response.destroy(); finish(unavailable()); return; }
                        const chunks = [];
                        let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(unavailable()); } else chunks.push(chunk); });
                        response.on('error', () => finish(unavailable()));
                        response.on('aborted', () => finish(unavailable()));
                        response.on('end', () => {
                            try {
                                const result = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (!result || typeof result !== 'object' || Array.isArray(result) || Object.keys(result).some(key => !['status', 'keyId', 'expiresAt'].includes(key))) return finish(unavailable());
                                if (result.status === 'found' && typeof result.keyId === 'string' && /^[A-Za-z0-9_-]{1,64}$/.test(result.keyId) &&
                                    typeof result.expiresAt === 'string' && Number.isFinite(Date.parse(result.expiresAt)))
                                    return finish({ status: 'found', keyId: result.keyId, expiresAt: result.expiresAt });
                                if (['not_found', 'legacy_unverifiable'].includes(result.status) && result.keyId == null && result.expiresAt == null) return finish({ status: result.status });
                            } catch { /* Never expose private endpoint diagnostics. */ }
                            finish(unavailable());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(unavailable()); }, timeoutMs);
                    request.on('error', () => finish(unavailable()));
                    request.end();
                } catch { finish(unavailable()); }
            });
        },
        reserveClassification(credential, input, signal, traceparent) {
            const unavailable = () => ({ status: 'quota_unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !input || signal?.aborted ||
                !validId(input.requestId) || !/^[A-Za-z0-9_-]{1,64}$/.test(input.fingerprintKeyId ?? '') ||
                typeof input.fingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(input.fingerprint) ||
                typeof input.expiresAt !== 'string' || !Number.isFinite(Date.parse(input.expiresAt))) return Promise.resolve(unavailable());
            const body = Buffer.from(JSON.stringify({ requestId: input.requestId, fingerprintKeyId: input.fingerprintKeyId,
                fingerprint: input.fingerprint, expiresAt: input.expiresAt }), 'utf8');
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/classification/quota/reservations', url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'content-type': 'application/json', 'content-length': body.length,
                            'cache-control': 'no-store', ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(unavailable()); } else chunks.push(chunk); });
                        response.on('error', () => finish(unavailable()));
                        response.on('aborted', () => finish(unavailable()));
                        response.on('end', () => {
                            try {
                                const result = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (!result || typeof result !== 'object' || Array.isArray(result) || Object.keys(result).some(key => !['status', 'reservationId'].includes(key))) return finish(unavailable());
                                if (response.statusCode === 200 && ['reserved', 'duplicate'].includes(result.status) && validId(result.reservationId)) return finish(result);
                                if (response.statusCode === 429 && result.status === 'quota_exceeded' && result.reservationId == null) return finish({ status: 'quota_exceeded' });
                                if (response.statusCode === 409 && result.status === 'idempotency_conflict' && validId(result.reservationId)) return finish({ status: 'idempotency_conflict' });
                            } catch { /* Never expose private endpoint diagnostics. */ }
                            finish(unavailable());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(unavailable()); }, timeoutMs);
                    request.on('error', () => finish(unavailable()));
                    request.end(body);
                } catch { finish(unavailable()); }
            });
        },
        claimClassification(credential, reservationId, proof, signal, traceparent) {
            const unavailable = () => ({ status: 'unavailable' });
            const token = (value, limit) => typeof value === 'string' && value.length > 0 && value.length <= limit && /^[A-Za-z0-9._-]+$/.test(value);
            const deployment = proof?.deployment;
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(reservationId) || signal?.aborted ||
                !proof || !/^[A-Za-z0-9_-]{1,64}$/.test(proof.fingerprintKeyId ?? '') ||
                typeof proof.fingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(proof.fingerprint) || !deployment ||
                (proof.workerPayloadFingerprint !== undefined && (typeof proof.workerPayloadFingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(proof.workerPayloadFingerprint))) ||
                !token(deployment.endpointReference, 128) || !token(deployment.region, 80) || !token(deployment.contractVersion, 32) ||
                typeof deployment.modelRevision !== 'string' || !deployment.modelRevision.trim() || deployment.modelRevision.length > 256 ||
                !/^sha256:[0-9a-f]{64}$/.test(deployment.modelDigest ?? ''))
                return Promise.resolve(unavailable());
            const body = Buffer.from(JSON.stringify({ fingerprintKeyId: proof.fingerprintKeyId, fingerprint: proof.fingerprint,
                endpointReference: deployment.endpointReference, region: deployment.region, contractVersion: deployment.contractVersion, modelRevision: deployment.modelRevision, modelDigest: deployment.modelDigest,
                ...(proof.workerPayloadFingerprint !== undefined ? { workerPayloadFingerprint: proof.workerPayloadFingerprint } : {}) }), 'utf8');
            return new Promise(resolve => {
                let finished = false; let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL(`/cloud/internal/v1/classification/quota/reservations/${reservationId}/claim`, url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'content-type': 'application/json', 'content-length': body.length, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(unavailable()); } else chunks.push(chunk); });
                        response.on('error', () => finish(unavailable())); response.on('aborted', () => finish(unavailable()));
                        response.on('end', () => {
                            try {
                                const result = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (!result || typeof result !== 'object' || Array.isArray(result) || Object.keys(result).some(key => !['status', 'claimId'].includes(key))) return finish(unavailable());
                                if (response.statusCode === 200 && result.status === 'claimed' && validId(result.claimId)) return finish(result);
                                if (response.statusCode === 409 && result.status === 'already_claimed' && result.claimId == null) return finish({ status: 'already_claimed' });
                                if (response.statusCode === 409 && result.status === 'idempotency_conflict' && result.claimId == null) return finish({ status: 'idempotency_conflict' });
                            } catch { /* Do not expose private endpoint diagnostics. */ }
                            finish(unavailable());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(unavailable()); }, timeoutMs);
                    request.on('error', () => finish(unavailable())); request.end(body);
                } catch { finish(unavailable()); }
            });
        },
        findInferenceFingerprintKey(credential, requestId, signal, traceparent) {
            const unavailable = () => ({ status: 'unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(requestId) || signal?.aborted)
                return Promise.resolve(unavailable());
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL(`/cloud/internal/v1/inference/quota/fingerprint-key/${requestId}`, url), {
                        method: 'GET', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.statusCode !== 200) { response.destroy(); finish(unavailable()); return; }
                        const chunks = [];
                        let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(unavailable()); } else chunks.push(chunk); });
                        response.on('error', () => finish(unavailable()));
                        response.on('aborted', () => finish(unavailable()));
                        response.on('end', () => {
                            try {
                                const result = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (!result || typeof result !== 'object' || Array.isArray(result) || Object.keys(result).some(key => !['status', 'keyId', 'expiresAt'].includes(key))) return finish(unavailable());
                                if (result.status === 'found' && typeof result.keyId === 'string' && /^[A-Za-z0-9_-]{1,64}$/.test(result.keyId) &&
                                    typeof result.expiresAt === 'string' && Number.isFinite(Date.parse(result.expiresAt)))
                                    return finish({ status: 'found', keyId: result.keyId, expiresAt: result.expiresAt });
                                if (['not_found', 'legacy_unverifiable'].includes(result.status) && result.keyId == null && result.expiresAt == null) return finish({ status: result.status });
                            } catch { /* Never expose private endpoint diagnostics. */ }
                            finish(unavailable());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(unavailable()); }, timeoutMs);
                    request.on('error', () => finish(unavailable()));
                    request.end();
                } catch { finish(unavailable()); }
            });
        },
        reserveInference(credential, input, signal, traceparent) {
            const unavailable = () => ({ status: 'quota_unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !input || signal?.aborted ||
                !validId(input.requestId) || !/^[A-Za-z0-9_-]{1,64}$/.test(input.fingerprintKeyId ?? '') ||
                typeof input.fingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(input.fingerprint) ||
                typeof input.expiresAt !== 'string' || !Number.isFinite(Date.parse(input.expiresAt)) || !Number.isSafeInteger(input.reservedTokens) || input.reservedTokens < 1) return Promise.resolve(unavailable());
            const body = Buffer.from(JSON.stringify({ requestId: input.requestId, fingerprintKeyId: input.fingerprintKeyId,
                fingerprint: input.fingerprint, expiresAt: input.expiresAt, reservedTokens: input.reservedTokens }), 'utf8');
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/inference/quota/reservations', url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'content-type': 'application/json', 'content-length': body.length,
                            'cache-control': 'no-store', ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(unavailable()); } else chunks.push(chunk); });
                        response.on('error', () => finish(unavailable()));
                        response.on('aborted', () => finish(unavailable()));
                        response.on('end', () => {
                            try {
                                const result = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (!result || typeof result !== 'object' || Array.isArray(result) || Object.keys(result).some(key => !['status', 'reservationId'].includes(key))) return finish(unavailable());
                                if (response.statusCode === 200 && ['reserved', 'duplicate'].includes(result.status) && validId(result.reservationId)) return finish(result);
                                if (response.statusCode === 429 && result.status === 'quota_exceeded' && result.reservationId == null) return finish({ status: 'quota_exceeded' });
                                if (response.statusCode === 409 && result.status === 'idempotency_conflict' && validId(result.reservationId)) return finish({ status: 'idempotency_conflict' });
                            } catch { /* Never expose private endpoint diagnostics. */ }
                            finish(unavailable());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(unavailable()); }, timeoutMs);
                    request.on('error', () => finish(unavailable()));
                    request.end(body);
                } catch { finish(unavailable()); }
            });
        },
        claimInference(credential, reservationId, proof, signal, traceparent) {
            const unavailable = () => ({ status: 'unavailable' });
            const token = (value, limit) => typeof value === 'string' && value.length > 0 && value.length <= limit && /^[A-Za-z0-9._-]+$/.test(value);
            const deployment = proof?.deployment;
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(reservationId) || signal?.aborted ||
                !proof || !/^[A-Za-z0-9_-]{1,64}$/.test(proof.fingerprintKeyId ?? '') ||
                typeof proof.fingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(proof.fingerprint) || !deployment ||
                (typeof proof.workerPayloadFingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(proof.workerPayloadFingerprint)) ||
                typeof proof.modelId !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}$/.test(proof.modelId) ||
                !token(deployment.endpointReference, 128) || !token(deployment.region, 80) || !token(deployment.contractVersion, 32) ||
                typeof deployment.modelRevision !== 'string' || !deployment.modelRevision.trim() || deployment.modelRevision.length > 256 ||
                !/^sha256:[0-9a-f]{64}$/.test(deployment.modelDigest ?? ''))
                return Promise.resolve(unavailable());
            const body = Buffer.from(JSON.stringify({ fingerprintKeyId: proof.fingerprintKeyId, fingerprint: proof.fingerprint,
                endpointReference: deployment.endpointReference, region: deployment.region, contractVersion: deployment.contractVersion, modelRevision: deployment.modelRevision, modelDigest: deployment.modelDigest,
                workerPayloadFingerprint: proof.workerPayloadFingerprint, modelId: proof.modelId }), 'utf8');
            return new Promise(resolve => {
                let finished = false; let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL(`/cloud/internal/v1/inference/quota/reservations/${reservationId}/claim`, url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'content-type': 'application/json', 'content-length': body.length, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(unavailable()); } else chunks.push(chunk); });
                        response.on('error', () => finish(unavailable())); response.on('aborted', () => finish(unavailable()));
                        response.on('end', () => {
                            try {
                                const result = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (!result || typeof result !== 'object' || Array.isArray(result) || Object.keys(result).some(key => !['status', 'claimId'].includes(key))) return finish(unavailable());
                                if (response.statusCode === 200 && result.status === 'claimed' && validId(result.claimId)) return finish(result);
                                if (response.statusCode === 409 && result.status === 'already_claimed' && result.claimId == null) return finish({ status: 'already_claimed' });
                                if (response.statusCode === 409 && result.status === 'idempotency_conflict' && result.claimId == null) return finish({ status: 'idempotency_conflict' });
                            } catch { /* Do not expose private endpoint diagnostics. */ }
                            finish(unavailable());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(unavailable()); }, timeoutMs);
                    request.on('error', () => finish(unavailable())); request.end(body);
                } catch { finish(unavailable()); }
            });
        },
        completeClassification(credential, reservationId, claimId, signal, traceparent) {
            const unavailable = () => ({ status: 'unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(reservationId) || !validId(claimId) || signal?.aborted)
                return Promise.resolve(unavailable());
            return new Promise(resolve => {
                let finished = false; let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL(`/cloud/internal/v1/classification/quota/reservations/${reservationId}/claims/${claimId}/completion`, url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'content-length': '0', 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(unavailable()); } else chunks.push(chunk); });
                        response.on('error', () => finish(unavailable())); response.on('aborted', () => finish(unavailable()));
                        response.on('end', () => {
                            try {
                                const result = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (!result || typeof result !== 'object' || Array.isArray(result) || Object.keys(result).some(key => key !== 'status')) return finish(unavailable());
                                if (response.statusCode === 200 && ['completed', 'already_completed'].includes(result.status)) return finish({ status: result.status });
                                if (response.statusCode === 409 && result.status === 'conflict') return finish({ status: 'conflict' });
                            } catch { /* Do not expose private endpoint diagnostics. */ }
                            finish(unavailable());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(unavailable()); }, timeoutMs);
                    request.on('error', () => finish(unavailable())); request.end();
                } catch { finish(unavailable()); }
            });
        },
        verifyInferenceClaim(credential, reservationId, claimId, signal, traceparent) {
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(reservationId) || !validId(claimId) || signal?.aborted)
                return Promise.resolve(false);
            return new Promise(resolve => {
                let finished = false; let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL(`/cloud/internal/v1/inference/claims/${reservationId}/${claimId}/access`, url), {
                        method: 'GET', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.statusCode !== 200 || response.headers['content-encoding']) { response.destroy(); finish(false); return; }
                        const chunks = []; let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(false); } else chunks.push(chunk); });
                        response.on('error', () => finish(false)); response.on('aborted', () => finish(false));
                        response.on('end', () => {
                            try { const result = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(Buffer.concat(chunks)));
                                finish(result && typeof result === 'object' && !Array.isArray(result) && Object.keys(result).length === 1 && result.allowed === true); }
                            catch { finish(false); }
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(false); }, timeoutMs);
                    request.on('error', () => finish(false)); request.end();
                } catch { finish(false); }
            });
        },
        matchClassificationDeployment(credential, deployment, signal, traceparent) {
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !deployment || signal?.aborted)
                return Promise.resolve(false);
            const { endpointReference, region, contractVersion, modelRevision, modelDigest } = deployment;
            const token = (value, limit) => typeof value === 'string' && value.length > 0 && value.length <= limit && /^[A-Za-z0-9._-]+$/.test(value);
            if (!token(endpointReference, 128) || !token(region, 80) || !token(contractVersion, 32) ||
                typeof modelRevision !== 'string' || !modelRevision.trim() || modelRevision.length > 256 ||
                !/^sha256:[0-9a-f]{64}$/.test(modelDigest ?? '')) return Promise.resolve(false);
            const body = Buffer.from(JSON.stringify({ endpointReference, region, contractVersion, modelRevision, modelDigest }), 'utf8');
            if (body.length > 4096) { body.fill(0); return Promise.resolve(false); }
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/classification/deployment-match', url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'content-type': 'application/json', 'content-length': body.length,
                            'cache-control': 'no-store', ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.statusCode !== 200) { response.destroy(); finish(false); return; }
                        const chunks = [];
                        let size = 0;
                        response.on('data', chunk => { size += chunk.length; if (size > 4096) { response.destroy(); finish(false); } else chunks.push(chunk); });
                        response.on('error', () => finish(false));
                        response.on('aborted', () => finish(false));
                        response.on('end', () => {
                            try { const result = JSON.parse(Buffer.concat(chunks).toString('utf8')); finish(result !== null && typeof result === 'object' && !Array.isArray(result) && Object.keys(result).length === 1 && result.matched === true); }
                            catch { finish(false); }
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(false); }, timeoutMs);
                    request.on('error', () => { body.fill(0); finish(false); });
                    request.end(body, () => body.fill(0));
                } catch { body.fill(0); finish(false); }
            });
        },
        inspectClassification(credential, requestId, content, signal, traceparent) {
            const rejected = () => ({ allowed: false, code: 'capability_unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(requestId) ||
                typeof content !== 'string' || !content || signal?.aborted) return Promise.resolve(rejected());
            const body = Buffer.from(content, 'utf8');
            if (body.length > 65536) { body.fill(0); return Promise.resolve(rejected()); }
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/classification/privacy', url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'x-cloud-request-id': requestId,
                            'content-type': 'text/plain; charset=utf-8', 'content-length': body.length, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        const chunks = [];
                        let size = 0;
                        response.on('data', chunk => {
                            size += chunk.length;
                            if (size > 8192) { response.destroy(); finish(rejected()); }
                            else chunks.push(chunk);
                        });
                        response.on('error', () => finish(rejected()));
                        response.on('aborted', () => finish(rejected()));
                        response.on('end', () => {
                            try {
                                const value = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (response.statusCode === 200 && value.allowed === true && value.code === 'allowed') return finish({ allowed: true, code: 'allowed' });
                                if (response.statusCode === 403 && value.allowed === false && value.code === 'privacy_blocked') return finish({ allowed: false, code: 'privacy_blocked' });
                            } catch { /* Never expose private endpoint diagnostics. */ }
                            finish(rejected());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(rejected()); }, timeoutMs);
                    request.on('error', () => { body.fill(0); finish(rejected()); });
                    request.end(body, () => body.fill(0));
                } catch { body.fill(0); finish(rejected()); }
            });
        },
        inspectLiveUI(credential, requestId, fields, fingerprintKeyId, fingerprint, signal, traceparent) {
            const rejected = () => ({ allowed: false, code: 'capability_unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(requestId) || signal?.aborted ||
                !Array.isArray(fields) || fields.length < 3 || fields.length > 771 || fields.some(item => typeof item !== 'string' || item.length > 16000) ||
                fields.reduce((total, item) => total + item.length, 0) < 1 || fields.reduce((total, item) => total + item.length, 0) > 131072 ||
                !/^[A-Za-z0-9_-]{1,64}$/.test(fingerprintKeyId ?? '') || typeof fingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(fingerprint))
                return Promise.resolve(rejected());
            const body = Buffer.from(JSON.stringify({ fields }), 'utf8');
            if (body.length > 262144) { body.fill(0); return Promise.resolve(rejected()); }
            return new Promise(resolve => {
                let finished = false; let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); body.fill(0); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/liveui/privacy', url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'x-cloud-request-id': requestId,
                            'content-type': 'application/json', 'content-length': body.length, 'cache-control': 'no-store',
                            'x-cloud-fingerprint-key-id': fingerprintKeyId, 'x-cloud-request-fingerprint': fingerprint,
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.headers['content-encoding']) { response.destroy(); finish(rejected()); return; }
                        const chunks = []; let size = 0;
                        const clear = () => { for (const chunk of chunks) chunk.fill(0); };
                        response.on('data', chunk => { size += chunk.length; chunks.push(chunk); if (size > 8192) { response.destroy(); clear(); finish(rejected()); } });
                        response.on('error', () => { clear(); finish(rejected()); });
                        response.on('aborted', () => { clear(); finish(rejected()); });
                        response.on('end', () => {
                            let bytes;
                            try {
                                bytes = Buffer.concat(chunks);
                                const value = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
                                if (value && typeof value === 'object' && !Array.isArray(value) && Object.keys(value).length === 2) {
                                    if (response.statusCode === 200 && value.allowed === true && value.code === 'allowed') return finish({ allowed: true, code: 'allowed' });
                                    if (response.statusCode === 403 && value.allowed === false && value.code === 'privacy_blocked') return finish({ allowed: false, code: 'privacy_blocked' });
                                }
                            } catch { /* No endpoint diagnostics cross this boundary. */ }
                            finally { bytes?.fill(0); clear(); }
                            finish(rejected());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(rejected()); }, timeoutMs);
                    request.on('error', () => finish(rejected())); request.end(body, () => body.fill(0));
                } catch { finish(rejected()); }
            });
        },
        inspectInferenceOutput(credential, requestId, reservationId, claimId, output, signal, traceparent) {
            const rejected = () => ({ allowed: false, code: 'capability_unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(requestId) ||
                !validId(reservationId) || !validId(claimId) || typeof output !== 'string' ||
                Buffer.byteLength(output, 'utf8') > 131072 || signal?.aborted) return Promise.resolve(rejected());
            const body = Buffer.from(JSON.stringify({ output }), 'utf8');
            if (body.length > 786500) { body.fill(0); return Promise.resolve(rejected()); }
            return new Promise(resolve => {
                let finished = false; let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); body.fill(0); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/inference/output-privacy', url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'x-cloud-request-id': requestId,
                            'x-cloud-reservation-id': reservationId, 'x-cloud-claim-id': claimId,
                            'content-type': 'application/json', 'content-length': body.length, 'cache-control': 'no-store',
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        if (response.headers['content-encoding']) { response.destroy(); finish(rejected()); return; }
                        const chunks = []; let size = 0;
                        const clear = () => { for (const chunk of chunks) chunk.fill(0); };
                        response.on('data', chunk => { size += chunk.length; chunks.push(chunk); if (size > 8192) { response.destroy(); clear(); finish(rejected()); } });
                        response.on('error', () => { clear(); finish(rejected()); });
                        response.on('aborted', () => { clear(); finish(rejected()); });
                        response.on('end', () => {
                            let bytes;
                            try {
                                bytes = Buffer.concat(chunks);
                                const value = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
                                if (value && typeof value === 'object' && !Array.isArray(value) && Object.keys(value).length === 2) {
                                    if (response.statusCode === 200 && value.allowed === true && value.code === 'allowed') return finish({ allowed: true, code: 'allowed' });
                                    if (response.statusCode === 403 && value.allowed === false && value.code === 'privacy_blocked') return finish({ allowed: false, code: 'privacy_blocked' });
                                }
                            } catch { /* No endpoint diagnostics cross this boundary. */ }
                            finally { bytes?.fill(0); clear(); }
                            finish(rejected());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(rejected()); }, timeoutMs);
                    request.on('error', () => finish(rejected()));
                    request.end(body, () => body.fill(0));
                } catch { finish(rejected()); }
            });
        },
        inspectInference(credential, requestId, messages, fingerprintKeyId, fingerprint, signal, traceparent, modelId) {
            const rejected = () => ({ allowed: false, code: 'capability_unavailable' });
            if (typeof credential !== 'string' || !/^[^\s,]{1,160}$/.test(credential) || !validId(requestId) ||
                !Array.isArray(messages) || messages.length < 1 || messages.length > 64 || signal?.aborted ||
                !/^[A-Za-z0-9_-]{1,64}$/.test(fingerprintKeyId ?? '') || typeof fingerprint !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(fingerprint) ||
                (modelId !== undefined && (typeof modelId !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}$/.test(modelId))) ||
                messages.some(item => !item || typeof item !== 'object' || Array.isArray(item) || Object.keys(item).some(key => !['role', 'content'].includes(key)) ||
                    !['system', 'user', 'assistant', 'tool'].includes(item.role) || typeof item.content !== 'string' || item.content.length > 32768) ||
                messages.reduce((total, item) => total + item.content.length, 0) < 1 || messages.reduce((total, item) => total + item.content.length, 0) > 65536) return Promise.resolve(rejected());
            const body = Buffer.from(JSON.stringify({ messages: messages.map(item => ({ role: item.role, content: item.content })),
                ...(modelId === undefined ? {} : { modelId }) }), 'utf8');
            if (body.length > 131072) { body.fill(0); return Promise.resolve(rejected()); }
            return new Promise(resolve => {
                let finished = false;
                let timer;
                const finish = value => { if (!finished) { finished = true; clearTimeout(timer); resolve(value); } };
                try {
                    const request = https.request(new URL('/cloud/internal/v1/inference/privacy', url), {
                        method: 'POST', ca, cert: certificate, key: privateKey, rejectUnauthorized: true, signal,
                        headers: { authorization: `Bearer ${credential}`, 'x-cloud-request-id': requestId,
                            'content-type': 'application/json', 'content-length': body.length, 'cache-control': 'no-store',
                            'x-cloud-fingerprint-key-id': fingerprintKeyId, 'x-cloud-request-fingerprint': fingerprint,
                            ...(isValidTraceparent(traceparent) ? { traceparent } : {}) },
                    }, response => {
                        const chunks = [];
                        let size = 0;
                        response.on('data', chunk => {
                            size += chunk.length;
                            if (size > 8192) { response.destroy(); finish(rejected()); }
                            else chunks.push(chunk);
                        });
                        response.on('error', () => finish(rejected()));
                        response.on('aborted', () => finish(rejected()));
                        response.on('end', () => {
                            try {
                                const value = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                                if (response.statusCode === 200 && value.allowed === true && value.code === 'allowed') return finish({ allowed: true, code: 'allowed' });
                                if (response.statusCode === 403 && value.allowed === false && value.code === 'privacy_blocked') return finish({ allowed: false, code: 'privacy_blocked' });
                            } catch { /* Never expose private endpoint diagnostics. */ }
                            finish(rejected());
                        });
                    });
                    timer = setTimeout(() => { request.destroy(); finish(rejected()); }, timeoutMs);
                    request.on('error', () => { body.fill(0); finish(rejected()); });
                    request.end(body, () => body.fill(0));
                } catch { body.fill(0); finish(rejected()); }
            });
        },
    };
}
