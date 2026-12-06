import assert from 'node:assert/strict';
import test from 'node:test';
import { FakeElement, installFakeDom } from './fake-dom.js';
import { install } from './fixtures.js';
import { getState, isRepositoryOnly, visibleServers } from '../state.js';

test('Check visible continues after a rejected request and names both kinds of failure', async () => {
  const root = installFakeDom();
  const listeners = new Map();
  root.addEventListener = (name, listener) => listeners.set(name, listener);
  document.getElementById = () => root;
  document.addEventListener = () => {};
  document.documentElement = new FakeElement('html');
  globalThis.HTMLElement = FakeElement;
  globalThis.window = { addEventListener() {}, setTimeout() {} };

  install();
  const fixture = globalThis.__kyttoStub;
  delete globalThis.__kyttoStub;
  const state = await fixture('state.get');
  const calls = [];
  globalThis.webkit = { messageHandlers: { kytto: {
    async postMessage({ command, payload }) {
      if (command === 'health.check') {
        calls.push(payload.serverID);
        if (calls.length === 1) {
          return JSON.stringify({ ok: false, error: { code: 'appState', message: 'Server disappeared' } });
        }
        const status = calls.length === 2 ? 'failed' : 'healthy';
        return JSON.stringify({ ok: true, data: { health: { status }, state } });
      }
      const data = await fixture(command, payload);
      return JSON.stringify({ ok: true, data });
    },
  } } };

  await import('../main.js');
  for (let attempt = 0; attempt < 100 && getState().phase === 'loading'; attempt += 1) {
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
  assert.equal(getState().phase, 'ready');
  const servers = visibleServers().filter((server) => !isRepositoryOnly(server));
  assert.ok(servers.length > 2);

  const button = root.querySelector('[data-action="check-visible"]');
  assert.ok(button);
  await listeners.get('click')({ target: { closest: () => button } });

  assert.deepEqual(calls, servers.map(({ id }) => id));
  const { kind, message } = getState().notice;
  assert.equal(kind, 'warning');
  assert.ok(message.startsWith(`Checked ${servers.length - 1} visible servers.`));
  assert.ok(message.includes(`Could not complete the check for ${servers[0].name}.`));
  assert.ok(message.includes(`Failed health checks: ${servers[1].name}.`));
  assert.equal(getState().healthProgress, null);
  assert.equal(getState().checking.size, 0);
});
