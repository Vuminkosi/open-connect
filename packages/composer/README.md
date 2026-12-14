# `@openconnect/composer`

Framework-neutral browser mini-composer for the OpenConnect v1 HTTP contract:
an anchored floating-action button (FAB, 2.75rem) plus bubble
(`min(23.5rem, viewport − 2rem)`) with header / editor / snippets / footer /
tail regions. Matches the Blazor `MiniComposer` regions and vocabulary.

- **SSR-safe.** Importing the package never touches `document`, `window`, or
  `navigator`. DOM is created only inside `mount()` (or React effects) and
  released by `dispose()` / effect cleanup.
- **Scoped styling.** All selectors use the `oc-` prefix with CSS variables;
  nothing leaks globally. Import `styles.css` in your bundler:
  `import "@openconnect/composer/styles.css"`.
- **Real status only.** The status line derives from genuine `SessionEvent`
  `eventType` values (`task.queued`, `task.running`, `message.delta`,
  `task.completed`, `task.failed`, `task.cancelled`, …). Unknown types are
  ignored; no fake progress is ever rendered.
- **Keyboard.** `Enter` submits, `Shift+Enter` inserts a newline, and IME
  compositions plus held-`Enter` auto-repeats are ignored. `Escape` closes.
- **Idempotent submits.** Every submit carries a fresh idempotency key sent
  as both `clientTaskId` and the `Idempotency-Key` header (via
  `@openconnect/client`).

## Install

> **Not yet published to npm:** `@openconnect/*` packages are currently
> source-only and are not yet published to the public npm registry (`npmjs.org`
> returns 404). Consume them from a local checkout of this repository via
> `file:` dependencies or locally packed tarballs.

- **Runtime:** Node.js `>=24` (or any modern ESM browser bundler).
- **Peer dependencies:** `react` (`^18 || ^19`, optional — required only when
  importing `@openconnect/composer/react`). Pair with `@openconnect/client` to
  supply a `ComposerClient`.

Build and pack from this repository (build `@openconnect/client` first so
`file:../client-ts` resolves its `dist/` outputs):

```bash
npm --prefix packages/client-ts ci && npm --prefix packages/client-ts run build
npm --prefix packages/composer ci && npm --prefix packages/composer run build
npm --prefix packages/composer pack
```

Or reference directly from another local project's `package.json`:

```json
{
  "dependencies": {
    "@openconnect/client": "file:../open-connect/packages/client-ts",
    "@openconnect/composer": "file:../open-connect/packages/composer"
  }
}
```

## Vanilla usage

```ts
import { createMiniComposer } from "@openconnect/composer";
import "@openconnect/composer/styles.css";
import { OpenConnectClient } from "@openconnect/client";

const client = new OpenConnectClient({ baseUrl: "https://host/openconnect/v1" });
const composer = createMiniComposer({
  client,
  sessionId: "<session id>",
  agentId: "<agent id>",
  assistantName: "Assistant",
  suggestions: ["Summarize this page", "Draft a reply"],
});

// In the browser only:
composer.mount(document.body);
// …later:
composer.dispose();
```

## React usage (optional adapter)

```tsx
import { MiniComposer, OpenConnectProvider } from "@openconnect/composer/react";
import "@openconnect/composer/styles.css";

<OpenConnectProvider client={client} sessionId={sid} agentId={aid}>
  <MiniComposer assistantName="Assistant" suggestions={["Summarize"]} />
</OpenConnectProvider>;
```

`react` is an optional peer dependency; install it only when using the
adapter. The adapter creates no duplicate core client — it reuses the
`ComposerClient` you provide.

## API

- `createMiniComposer(options)` → `{ mount, dispose, send, open, close,
  toggle, attachSession, setTheme, subscribe, getState }`
  - `options.theme?: "light" | "dark" | "system"` (default `"system"`).
    Applied as the host `data-theme` attribute at `mount()`; `system`
    follows the OS via `prefers-color-scheme`, while `light`/`dark` pin
    the matching tokens regardless of the media query. `setTheme(theme)`
    updates the attribute at runtime (attribute-only; no reducer change).
- `composerReducer` / `initialComposerState` — pure state machine
  (`displayState`, `taskPhase`, `micState`, `speechState` axes).
- `shouldSubmitKey`, `createIdempotencyKey`, `eventTypeToPhase`,
  `statusTextFor`, `canSend` — keyboard, idempotency, and status helpers.
- `clamp`, `bubbleMetrics` — bubble placement bounds (spec §6.1).

## Verification

```bash
npm run typecheck   # tsc --noEmit
npm run build       # tsc -p tsconfig.build.json
npm test            # vitest run
node -e "import('./dist/index.js').then(m => console.log(Object.keys(m)))"
```

## Theme screenshots

Baseline screenshots must pin an explicit theme: `data-theme="light"` for
light captures, `data-theme="dark"` for dark captures with a matching
fixture page background (never a dark bubble on a white page). Relying on
the viewer's `prefers-color-scheme` (`system`) is not reproducible across
machines.
