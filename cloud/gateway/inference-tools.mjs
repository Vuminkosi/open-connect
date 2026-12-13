import { parseUniqueJson } from './classification-request.mjs';

// Validate the tool-bearing subset shared by the gateway and Meta worker.
// Nothing in these helpers grants authority to execute a returned function.
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const only = (value, keys) => object(value) && Object.keys(value).every(key => keys.includes(key));
const namePattern = /^[A-Za-z0-9_-]{1,64}$/;
const idPattern = /^[\x21-\x7e]{1,256}$/;

export function validToolCalls(calls, names) {
    if (!Array.isArray(calls) || calls.length < 1 || calls.length > 64) return false;
    const ids = new Set();
    return calls.every(call => {
        if (!only(call, ['id', 'type', 'function']) || typeof call.id !== 'string' || !idPattern.test(call.id) ||
            ids.has(call.id) || call.type !== 'function' || !only(call.function, ['name', 'arguments']) ||
            typeof call.function.name !== 'string' || !namePattern.test(call.function.name) ||
            (names && !names.has(call.function.name)) || typeof call.function.arguments !== 'string' ||
            Buffer.byteLength(call.function.arguments, 'utf8') > 32768) return false;
        ids.add(call.id);
        try {
            const args = parseUniqueJson(call.function.arguments);
            return object(args);
        } catch { return false; }
    });
}

export function validateTools(input) {
    if (!object(input)) return null;
    const tools = input.tools;
    if (tools === undefined) return input.tool_choice === undefined ? new Set() : null;
    if (!Array.isArray(tools) || tools.length < 1 || tools.length > 64 ||
        (input.tool_choice !== undefined && !['auto', 'none', 'required'].includes(input.tool_choice))) return null;
    const names = new Set();
    for (const tool of tools) {
        if (!only(tool, ['type', 'function']) || tool.type !== 'function' ||
            !only(tool.function, ['name', 'description', 'parameters', 'strict']) ||
            typeof tool.function.name !== 'string' || !namePattern.test(tool.function.name) || names.has(tool.function.name) ||
            (tool.function.description !== undefined && (typeof tool.function.description !== 'string' || tool.function.description.length > 8192)) ||
            (tool.function.strict !== undefined && typeof tool.function.strict !== 'boolean') ||
            !object(tool.function.parameters) || tool.function.parameters.type !== 'object') return null;
        names.add(tool.function.name);
    }
    return names;
}

// Include decoded metadata values and object keys, rather than JSON-escaped bytes,
// so secrets within function arguments or schemas are seen by the privacy detector.
export function flattenToolMetadata(value) {
    const parts = [];
    const visit = item => {
        if (typeof item === 'string') { parts.push(item); return; }
        if (typeof item === 'number' || typeof item === 'boolean') { parts.push(String(item)); return; }
        if (Array.isArray(item)) { for (const child of item) visit(child); return; }
        if (object(item)) for (const [key, child] of Object.entries(item)) {
            parts.push(key);
            visit(child);
            if (key === 'arguments' && typeof child === 'string') {
                try { visit(parseUniqueJson(child)); } catch { /* Validation rejects malformed calls. */ }
            }
        }
    };
    visit(value);
    // Newlines preserve boundaries for detectors that require a word boundary;
    // the second sequence also detects values split across adjacent fields.
    return parts.length ? parts.join('\n') + '\n' + parts.join('') : '';
}
