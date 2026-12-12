import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';
import { _electron as electron, expect } from '@playwright/test';

async function freePort() {
  const listener = createServer();
  await new Promise((resolve, reject) => listener.once('error', reject).listen(0, '127.0.0.1', resolve));
  const { port } = listener.address();
  await new Promise(resolve => listener.close(resolve));
  return port;
}

test('packaged desktop starts its own Atlas, isolates links, retains knowledge and releases its port', { timeout: 150_000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'atlas desktop '));
  t.after(() => rm(dir, { recursive: true, force: true, maxRetries: 5 }));
  const port = await freePort();
  const origin = 'http://127.0.0.1:' + port;
  const executablePath = path.resolve(import.meta.dirname, '../../artifacts/desktop',
    'AtlasDesktop-' + process.platform + '-x64', process.platform === 'win32' ? 'AtlasDesktop.exe' : 'AtlasDesktop');
  async function open(check) {
    const client = await electron.launch({
      executablePath, timeout: 45_000,
      args: ['--user-data-dir=' + path.join(dir, 'profile'), '--data-dir', path.join(dir, 'data'), '--port', String(port),
        ...(process.platform === 'linux' && !process.env.DISPLAY ? ['--ozone-platform=headless', '--disable-gpu'] : [])],
      env: { ...process.env, Research__Provider: 'demo', OpenAI__ApiKey: '', OPENAI_API_KEY: '', Omnigraph__Url: '' },
    });
    try {
      const page = await client.firstWindow({ timeout: 30_000 });
      await page.waitForURL(origin + '/', { timeout: 45_000 });
      await expect(page.getByRole('textbox', { name: 'Message Atlas' })).toBeVisible();
      assert.equal(await page.evaluate(() => typeof window.require), 'undefined');
      const prefs = await client.evaluate(({ BrowserWindow }) => {
        const settings = BrowserWindow.getAllWindows()[0].webContents.getLastWebPreferences();
        return [settings.sandbox, settings.contextIsolation, settings.nodeIntegration];
      });
      assert.deepEqual(prefs, [true, true, false]);
      await check(page, client);
    } finally {
      await client.close();
    }
    for (let i = 0; i < 100; ++i) {
      try { await fetch(origin + '/api/library', { signal: AbortSignal.timeout(500) }); }
      catch (error) { if (error.cause?.code === 'ECONNREFUSED') return; }
      await delay(100);
    }
    assert.fail('Closing the desktop did not stop its local backend.');
  }
  await open(async (page, client) => {
    const input = page.getByRole('textbox', { name: 'Message Atlas' });
    await input.fill('Research cellular automata.');
    await input.press('Enter');
    await expect(page.getByRole('button', { name: /Saved cellular automata · v1/ })).toBeVisible();
    await client.evaluate(({ shell }) => {
      shell.openExternal = async url => { globalThis.openedUrl = url; };
    });
    await page.getByRole('button', { name: 'Settings', exact: true }).click();
    await page.getByLabel('Model provider').selectOption('chatgpt');
    await page.getByRole('link', { name: 'Continue in browser' }).click();
    await expect.poll(() => client.evaluate(() => globalThis.openedUrl)).toBe(origin + '/?connect=chatgpt');
    assert.equal(client.windows().length, 1);
    assert.equal(page.url(), origin + '/');
    await page.getByRole('button', { name: 'Done', exact: true }).click();
    await page.getByRole('link', { name: 'Research workspaces' }).click();
    await page.waitForURL(origin + '/research');
  });
  await open(async page => {
    await page.getByRole('button', { name: 'Specialists', exact: true }).click();
    await expect(page.getByRole('heading', { name: 'cellular automata', exact: true })).toBeVisible();
    await page.getByLabel('Implementation task').fill('Build a sparse solver');
    await page.getByRole('button', { name: 'Prepare context' }).click();
    await page.getByRole('button', { name: 'Copy context' }).click();
    await expect(page.getByRole('button', { name: 'Copied' })).toBeVisible();
  });
});
