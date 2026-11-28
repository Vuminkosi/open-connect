import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';

const scriptPath = path.resolve(
  import.meta.dirname,
  '../../src/OpenConnect.Components.Blazor/wwwroot/js/composer-voice.js'
);
const source = fs.readFileSync(scriptPath, 'utf8');

function createHarness() {
  const uiStates = [];
  const sentControls = [];
  const sentBinary = [];
  let capturePort = null;
  let socketInstance = null;

  class FakeWebSocket {
    static CONNECTING = 0;
    static OPEN = 1;
    static CLOSING = 2;
    static CLOSED = 3;
    constructor() {
      this.readyState = FakeWebSocket.OPEN;
      this.bufferedAmount = 0;
      this.listeners = new Map();
      socketInstance = this;
    }
    addEventListener(name, fn) {
      this.listeners.set(name, fn);
    }
    send(data) {
      if (typeof data === 'string') {
        sentControls.push(JSON.parse(data));
      } else {
        sentBinary.push(data);
      }
    }
    close() {
      this.readyState = FakeWebSocket.CLOSED;
    }
  }

  class FakeAudioWorkletNode {
    constructor(_ctx, name) {
      this.name = name;
      this.port = {
        onmessage: null,
        postMessage() {}
      };
      if (name === 'openconnect-pcm-capture') {
        capturePort = this.port;
      }
    }
    connect() {}
    disconnect() {}
  }

  class FakeAudioContext {
    constructor() {
      this.sampleRate = 24000;
      this.state = 'running';
      this.destination = {};
      this.audioWorklet = {
        async addModule() {}
      };
    }
    async resume() {}
    createMediaStreamSource() {
      return { connect() {}, disconnect() {} };
    }
    async close() {}
  }

  const sandbox = {
    window: {
      location: { origin: 'https://voice.example.test' },
      __OC_VOICE_DISABLE_SILERO__: true,
      __OC_VOICE_MAX_BUFFERED_BYTES: 2048
    },
    document: {
      baseURI: 'https://voice.example.test/',
      documentElement: { style: { setProperty() {} } }
    },
    navigator: {
      mediaDevices: {
        async getUserMedia() {
          return {
            id: 'stream-1',
            getAudioTracks: () => [{ enabled: true, stop() {}, readyState: 'live', getSettings: () => ({}) }],
            getTracks: () => [{ stop() {} }]
          };
        }
      }
    },
    WebSocket: FakeWebSocket,
    AudioContext: FakeAudioContext,
    AudioWorkletNode: FakeAudioWorkletNode,
    crypto: { randomUUID: () => '11111111-2222-3333-4444-555555555555' },
    URL,
    Float32Array,
    Uint8Array,
    ArrayBuffer,
    DataView,
    BigInt,
    setTimeout,
    clearTimeout,
    Promise
  };
  sandbox.globalThis = sandbox;
  vm.runInNewContext(source, sandbox);

  const dotnet = {
    async invokeMethodAsync(method, ...args) {
      if (method === 'OnDuplexVoiceStateChanged') {
        uiStates.push({ state: args[0], epoch: args[1], detail: args[2] });
      }
    }
  };

  return {
    sandbox,
    dotnet,
    uiStates,
    sentControls,
    sentBinary,
    getCapturePort: () => capturePort,
    getSocket: () => socketInstance
  };
}

test('VI-07: congested browser upload tracks honest sent/dropped counters and flags incomplete utterance', async () => {
  const harness = createHarness();
  const startPromise = harness.sandbox.window.ocComposerVoice.startDuplex(
    harness.dotnet,
    'sess-1',
    1,
    'wss://voice.example.test/openconnect/v1/voice/realtime/sess-1',
    null,
    'vc-1'
  );

  // Wait a tick for capture node creation, then signal ready.
  await new Promise((r) => setTimeout(r, 20));
  harness.getCapturePort().onmessage({ data: { type: 'ready' } });
  await startPromise;

  const socket = harness.getSocket();
  const loudSamples = new Float32Array(240).fill(0.25); // 480 bytes PCM + 32-byte header = 512 bytes

  // Frame 1: uncongested -> actually sent.
  socket.bufferedAmount = 0;
  harness.getCapturePort().onmessage({ data: loudSamples });

  // Frames 2 & 3: congested above threshold -> dropped honestly, NOT counted as sent.
  socket.bufferedAmount = 4096;
  harness.getCapturePort().onmessage({ data: loudSamples });
  harness.getCapturePort().onmessage({ data: loudSamples });

  const diag = harness.sandbox.window.__ocVoiceDiagnostics;
  const actualSentCount = harness.sentBinary.length;
  const actualSentBytes = harness.sentBinary.reduce((sum, b) => sum + b.byteLength, 0);
  assert.ok(actualSentCount >= 1);
  assert.equal(diag.sentFrames, actualSentCount);
  assert.equal(diag.sentBytes, actualSentBytes);
  assert.equal(diag.droppedFrames, 2);
  assert.equal(diag.droppedBytes, 1024);
  assert.equal(diag.overloaded, true);
  assert.equal(diag.utteranceIncomplete, true);
  assert.ok(harness.uiStates.some((u) => u.state === 'overloaded' && u.detail === 'upload_congested'));

  // Ending utterance must report incomplete: true and droppedFrames: 2.
  await harness.sandbox.window.ocComposerVoice.endUtterance();
  const speechEnded = harness.sentControls.find((m) => m.type === 'speech.ended');
  assert.ok(speechEnded);
  assert.equal(speechEnded.incomplete, true);
  assert.equal(speechEnded.droppedFrames, 2);
  assert.ok(harness.uiStates.some((u) => u.state === 'incomplete_utterance'));

  await harness.sandbox.window.ocComposerVoice.stopSession(false, 'test_done');
});
