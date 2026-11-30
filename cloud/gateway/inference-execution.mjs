import { parseUniqueJson } from './classification-request.mjs';
import { withInferenceAdmission } from './inference-admission.mjs';
import { flattenToolMetadata } from './inference-tools.mjs';

const unavailable = () => ({ status: 'unavailable' });

export const STREAM_SCHEMA_VERSION = 'openconnect.cloud.inference.stream/v1';

/**
 * Buffer output until it has been screened in full. The detector contract does
 * not currently provide a safe incremental release boundary for split entities.
 */
export async function* streamWithPrivacyHoldback(
    sourceDeltas,
    {
        inspectText,
        requestId,
        claimId,
        modelId,
        signal,
        maxOutputBytes = 131072,
    }
) {
    if (typeof inspectText !== 'function') {
        throw new TypeError('inspectText function is required for privacy-preserving streaming.');
    }

    const mode = 'buffered';
    let sequence = 0;
    let totalBytes = 0;

    const makeEvent = (kind, extra = {}) => ({
        schemaVersion: STREAM_SCHEMA_VERSION,
        requestId,
        claimId,
        modelId,
        kind,
        sequence: sequence++,
        mode,
        ...extra,
    });

    if (signal?.aborted) {
        yield makeEvent('canceled', { errorCode: 'canceled', errorReason: 'Stream canceled before start.' });
        return;
    }

    yield makeEvent('started');

    let buffered = '';
    let finalUsage = null;

    try {
        for await (const item of sourceDeltas) {
            if (signal?.aborted) {
                yield makeEvent('canceled', { errorCode: 'canceled', errorReason: 'Stream canceled.' });
                return;
            }

            if (item && typeof item === 'object' && item.usage) {
                finalUsage = item.usage;
            }

            const delta = typeof item === 'string' ? item : (typeof item?.delta === 'string' ? item.delta : '');
            if (!delta) continue;

            totalBytes += Buffer.byteLength(delta, 'utf8');
            if (totalBytes > maxOutputBytes) {
                yield makeEvent('error', { errorCode: 'output_limit_exceeded', errorReason: 'Output exceeded maximum permitted bytes.' });
                return;
            }

            buffered += delta;
        }

        if (signal?.aborted) {
            yield makeEvent('canceled', { errorCode: 'canceled', errorReason: 'Stream canceled.' });
            return;
        }

        if (buffered.length > 0) {
            const finalDecision = await inspectText(buffered);
            if (signal?.aborted) {
                yield makeEvent('canceled', { errorCode: 'canceled', errorReason: 'Stream canceled.' });
                return;
            }
            if (finalDecision?.allowed !== true || finalDecision.code !== 'allowed') {
                const code = finalDecision?.code === 'privacy_blocked' ? 'privacy_blocked' : 'unavailable';
                yield makeEvent('error', { errorCode: code, errorReason: 'Output blocked by privacy policy.' });
                return;
            }
            yield makeEvent('delta', { delta: buffered });
            buffered = '';
        }

        yield makeEvent('completed', finalUsage ? { usage: finalUsage } : {});
    } catch {
        yield makeEvent('error', { errorCode: 'unavailable', errorReason: 'Stream execution failed.' });
    }
}

// A caller must supply a deployment-aware monitor that aborts on access or policy revocation.
// Output is returned only after the worker's settlement and independent Cloud output inspection.
export async function executeInference(request, { controlPlane, keyring, quote, dispatcher, createAccessMonitor }) {
    if (!controlPlane || typeof controlPlane.inspectInferenceOutput !== 'function' || !dispatcher ||
        typeof dispatcher.executeClaimed !== 'function' || typeof createAccessMonitor !== 'function') return unavailable();
    return withInferenceAdmission(request, { controlPlane, keyring, quote }, async claim => {
        let monitor;
        try {
            const value = parseUniqueJson(new TextDecoder('utf-8', { fatal: true }).decode(claim.payload));
            if (!value || value.schemaVersion !== 'openconnect.cloud.inference.worker/v1' || value.modelId !== claim.modelId ||
                value.input?.stream !== false || !Number.isSafeInteger(value.input?.maxTokens)) return unavailable();
            monitor = createAccessMonitor({ controlPlane, credential: request.credential, identity: request.identity,
                deployment: request.deployment, modelId: claim.modelId, reservationId: claim.reservationId, claimId: claim.claimId,
                signal: claim.signal, traceparent: claim.traceparent });
            if (!monitor || typeof monitor.start !== 'function' || typeof monitor.recheck !== 'function' ||
                typeof monitor.dispose !== 'function' || !monitor.signal || !await monitor.start() || monitor.signal.aborted) return unavailable();
            const response = await dispatcher.executeClaimed({ payload: claim.payload, key: claim.key, reservationId: claim.reservationId,
                claimId: claim.claimId, requestId: value.requestId, modelId: claim.modelId,
                reservedTokens: claim.reservedTokens, maxOutputTokens: value.input.maxTokens }, monitor.signal, claim.traceparent);
            if (monitor.signal.aborted || response?.status !== 'completed' || !response.result || !await monitor.recheck()) return unavailable();
            // Tool arguments are model output and must pass the same privacy gate
            // before the host can see or execute them.
            const toolMetadata = response.result.toolCalls ? flattenToolMetadata(response.result.toolCalls) : '';
            const screenedOutput = toolMetadata
                ? response.result.output + '\n' + toolMetadata + '\n' + response.result.output + toolMetadata
                : response.result.output;
            if (Buffer.byteLength(screenedOutput, 'utf8') > 131072) return unavailable();
            const decision = await controlPlane.inspectInferenceOutput(request.credential, value.requestId, claim.reservationId,
                claim.claimId, screenedOutput, monitor.signal, claim.traceparent);
            if (monitor.signal.aborted || !await monitor.recheck()) return unavailable();
            if (decision?.allowed !== true || decision.code !== 'allowed')
                return { status: decision?.code === 'privacy_blocked' ? 'privacy_blocked' : 'unavailable' };
            return { status: 'completed', result: response.result };
        } catch { return unavailable(); }
        finally { monitor?.dispose(); }
    });
}
