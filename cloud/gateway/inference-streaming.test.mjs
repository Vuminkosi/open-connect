import test from 'node:test';
import assert from 'node:assert/strict';
import { streamWithPrivacyHoldback, STREAM_SCHEMA_VERSION } from './inference-execution.mjs';

const SSN_REGEX = /\b\d{3}-\d{2}-\d{4}\b/;

test('I2: first permitted delta reaches consumer before generation completes', async () => {
  let releaseSecond;
  const secondGate = new Promise((resolve) => { releaseSecond = resolve; });

  async function* source() {
    yield { delta: 'Hello safe world! ' }; // 18 chars > holdback 8 -> first 10 chars released immediately
    await secondGate;
    yield { delta: 'More safe text.', usage: { inputTokens: 10, outputTokens: 8 } };
  }

  const iter = streamWithPrivacyHoldback(source(), {
    inspectText: async () => ({ allowed: true, code: 'allowed' }),
    requestId: 'req-1',
    claimId: 'claim-1',
    modelId: 'model-1',
    holdbackChars: 8,
  });

  const started = await iter.next();
  assert.equal(started.value.kind, 'started');
  assert.equal(started.value.schemaVersion, STREAM_SCHEMA_VERSION);
  assert.equal(started.value.mode, 'streaming');

  // First delta MUST arrive while source is still blocked on secondGate.
  const firstDelta = await iter.next();
  assert.equal(firstDelta.value.kind, 'delta');
  assert.equal(firstDelta.value.delta, 'Hello safe');

  releaseSecond();
  const rest = [];
  for await (const ev of iter) rest.push(ev);

  assert.equal(rest.at(-1).kind, 'completed');
  assert.deepEqual(rest.at(-1).usage, { inputTokens: 10, outputTokens: 8 });
  const combined = firstDelta.value.delta + rest.filter((e) => e.kind === 'delta').map((e) => e.delta).join('');
  assert.equal(combined, 'Hello safe world! More safe text.');
});

test('I2: split-across-chunks PII is blocked by holdback window before any protected fragment escapes', async () => {
  async function* source() {
    yield { delta: 'Account SSN is 123-45-' };
    yield { delta: '6789 for verification.' };
  }

  const emitted = [];
  for await (const ev of streamWithPrivacyHoldback(source(), {
    inspectText: async (text) => (SSN_REGEX.test(text) ? { allowed: false, code: 'privacy_blocked' } : { allowed: true, code: 'allowed' }),
    requestId: 'req-pii',
    claimId: 'claim-pii',
    modelId: 'model-1',
    holdbackChars: 16,
  })) {
    emitted.push(ev);
  }

  const emittedText = emitted.filter((e) => e.kind === 'delta').map((e) => e.delta).join('');
  assert.equal(emittedText.includes('123-45'), false, 'No partial SSN fragment may escape before screening');
  assert.equal(emittedText.includes('6789'), false);

  const terminals = emitted.filter((e) => ['completed', 'error', 'canceled'].includes(e.kind));
  assert.equal(terminals.length, 1);
  assert.equal(terminals[0].kind, 'error');
  assert.equal(terminals[0].errorCode, 'privacy_blocked');
});

test('I2: full-output screening policy reports buffered mode honestly and emits nothing until screened', async () => {
  async function* source() {
    yield { delta: 'Part one ' };
    yield { delta: 'Part two', usage: { inputTokens: 5, outputTokens: 4 } };
  }

  const inspected = [];
  const events = [];
  for await (const ev of streamWithPrivacyHoldback(source(), {
    inspectText: async (text) => {
      inspected.push(text);
      return { allowed: true, code: 'allowed' };
    },
    requestId: 'req-buf',
    claimId: 'claim-buf',
    modelId: 'model-1',
    requireFullOutputScreening: true,
  })) {
    events.push(ev);
  }

  assert.deepEqual(inspected, ['Part one Part two']);
  assert.ok(events.every((e) => e.mode === 'buffered'));
  assert.equal(events[0].kind, 'started');
  assert.equal(events[1].kind, 'delta');
  assert.equal(events[1].delta, 'Part one Part two');
  assert.equal(events[2].kind, 'completed');
});

test('I2: caller cancellation emits a single terminal canceled event', async () => {
  const ac = new AbortController();
  async function* source() {
    yield { delta: 'Safe prefix text here.' };
    ac.abort();
    yield { delta: 'Should never be emitted.' };
  }

  const events = [];
  for await (const ev of streamWithPrivacyHoldback(source(), {
    inspectText: async () => ({ allowed: true, code: 'allowed' }),
    requestId: 'req-cancel',
    claimId: 'claim-cancel',
    modelId: 'model-1',
    signal: ac.signal,
    holdbackChars: 8,
  })) {
    events.push(ev);
  }

  const terminals = events.filter((e) => ['completed', 'error', 'canceled'].includes(e.kind));
  assert.equal(terminals.length, 1);
  assert.equal(terminals[0].kind, 'canceled');
});
