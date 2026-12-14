#!/usr/bin/env node
/**
 * Packaging smoke test for OpenConnect npm packages (#170).
 *
 * Packs all four workspace packages (`client-ts`, `composer`, `navigator`,
 * `navigator-react`), verifies each tarball contains the declared `files`
 * entries, installs the packed tarballs into a clean temporary ESM project,
 * and imports every public entry point including `@openconnect/client/vad`
 * and `@openconnect/composer/react`.
 */

import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const REPO_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");

const PACKAGES = [
  {
    dir: "packages/client-ts",
    name: "@openconnect/client",
    requiredTarballPaths: ["package/dist/index.js", "package/dist/index.d.ts", "package/dist/vad.js", "package/dist/vad.d.ts", "package/README.md"],
  },
  {
    dir: "packages/composer",
    name: "@openconnect/composer",
    requiredTarballPaths: ["package/dist/index.js", "package/dist/index.d.ts", "package/dist/react.js", "package/dist/react.d.ts", "package/src/styles.css", "package/README.md"],
  },
  {
    dir: "packages/navigator",
    name: "@openconnect/navigator",
    requiredTarballPaths: ["package/dist/index.js", "package/dist/index.d.ts", "package/src/styles.css", "package/README.md"],
  },
  {
    dir: "packages/navigator-react",
    name: "@openconnect/navigator-react",
    requiredTarballPaths: ["package/dist/index.js", "package/dist/index.d.ts", "package/README.md"],
  },
];

function run(cmd, args, cwd) {
  return execFileSync(cmd, args, {
    cwd,
    encoding: "utf8",
    stdio: ["ignore", "pipe", "pipe"],
  });
}

const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), "openconnect-npm-smoke-"));
const tarballDir = path.join(tmpRoot, "tarballs");
const consumerDir = path.join(tmpRoot, "consumer");
fs.mkdirSync(tarballDir, { recursive: true });
fs.mkdirSync(consumerDir, { recursive: true });

try {
  const tarballs = [];

  for (const pkg of PACKAGES) {
    const pkgDir = path.join(REPO_ROOT, pkg.dir);
    assert.ok(fs.existsSync(path.join(pkgDir, "dist")), `${pkg.dir}/dist missing — run npm run build first`);

    const packOut = run("npm", ["pack", "--pack-destination", tarballDir, "--json"], pkgDir);
    const parsed = JSON.parse(packOut);
    assert.ok(Array.isArray(parsed) && parsed.length === 1, `Unexpected npm pack output for ${pkg.name}`);
    const filename = parsed[0].filename;
    const tarballPath = path.join(tarballDir, filename);
    assert.ok(fs.existsSync(tarballPath), `Packed tarball missing: ${tarballPath}`);

    const entries = new Set(
      run("tar", ["-tzf", tarballPath], tarballDir)
        .split(/\r?\n/)
        .map((line) => line.trim())
        .filter(Boolean),
    );

    for (const req of pkg.requiredTarballPaths) {
      assert.ok(entries.has(req), `${pkg.name} tarball (${filename}) missing expected file: ${req}`);
    }
    console.log(`PACK OK: ${pkg.name} -> ${filename} (${entries.size} files)`);
    tarballs.push(tarballPath);
  }

  // Create clean ESM consumer project and install the packed tarballs + react peer dependency.
  fs.writeFileSync(
    path.join(consumerDir, "package.json"),
    JSON.stringify(
      {
        name: "openconnect-npm-smoke-consumer",
        private: true,
        type: "module",
      },
      null,
      2,
    ),
    "utf8",
  );

  // Copy react from packages/navigator-react/node_modules so this smoke test works offline
  // without needing a separate registry download of react.
  const reactSrc = path.join(REPO_ROOT, "packages/navigator-react/node_modules/react");
  assert.ok(fs.existsSync(reactSrc), "packages/navigator-react/node_modules/react missing — run npm ci first");

  run("npm", ["install", "--no-audit", "--no-fund", "--offline", "--ignore-scripts", "--legacy-peer-deps", ...tarballs], consumerDir);
  const consumerReactDir = path.join(consumerDir, "node_modules/react");
  if (!fs.existsSync(consumerReactDir)) {
    fs.cpSync(reactSrc, consumerReactDir, { recursive: true });
  }

  const smokeScript = `
import assert from "node:assert/strict";
import * as client from "@openconnect/client";
import * as vad from "@openconnect/client/vad";
import * as composer from "@openconnect/composer";
import * as composerReact from "@openconnect/composer/react";
import * as navigator from "@openconnect/navigator";
import * as navigatorReact from "@openconnect/navigator-react";

assert.equal(typeof client.OpenConnectClient, "function");
assert.ok(Object.keys(vad).length > 0, "@openconnect/client/vad should export symbols");
assert.equal(typeof composer.createMiniComposer, "function");
assert.equal(typeof composerReact.MiniComposer, "function");
assert.equal(typeof composerReact.OpenConnectProvider, "function");
assert.equal(typeof navigator.createOpenConnectNavigator, "function");
assert.equal(typeof navigatorReact.OpenConnectNavigatorProvider, "function");
console.log("CONSUMER IMPORT SMOKE PASSED: all 6 entry points loaded cleanly.");
`;

  fs.writeFileSync(path.join(consumerDir, "smoke.mjs"), smokeScript, "utf8");
  const smokeOut = run("node", ["smoke.mjs"], consumerDir);
  process.stdout.write(smokeOut);
} finally {
  fs.rmSync(tmpRoot, { recursive: true, force: true });
}
