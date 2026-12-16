import { execFileSync } from 'node:child_process';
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

test('packaged desktop starts its own Atlas, isolates the renderer, retains knowledge and releases its port', { timeout: 150_000 }, async t => {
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
      env: { ...process.env, Integrations__AgentPort: '0' },
    });
    try {
      const page = await client.firstWindow({ timeout: 30_000 });
      await page.waitForURL(origin + '/', { timeout: 45_000 });
      assert.equal(await page.evaluate(() => typeof window.require), 'undefined');
      const prefs = await client.evaluate(({ BrowserWindow }) => {
        const settings = BrowserWindow.getAllWindows()[0].webContents.getLastWebPreferences();
        return [settings.sandbox, settings.contextIsolation, settings.nodeIntegration];
      });
      assert.deepEqual(prefs, [true, true, false]);
      await check(page);
    } finally {
      await client.close();
    }
    for (let i = 0; i < 100; ++i) {
      try { await fetch(origin + '/api/projects', { signal: AbortSignal.timeout(500) }); }
      catch (error) { if (error.cause?.code === 'ECONNREFUSED') return; }
      await delay(100);
    }
    assert.fail('Closing the desktop did not stop its local backend.');
  }
  const checkout = path.join(dir, 'checkout');
  execFileSync('git', ['init', '--quiet', checkout]);
  const lesson = 'Use double buffering for synchronous updates.';
  await open(async page => {
    await page.getByLabel('Project name').fill('Simulation');
    await page.getByLabel('Absolute path to Git root').fill(checkout);
    await page.getByRole('button', {name:'Connect project'}).click();
    await page.getByRole('button', {name:'I’ve saved the token'}).click();
    await page.getByRole('button', {name:'Expertise', exact:true}).click();
    await page.getByRole('button', {name:'Add lesson'}).click();
    await page.getByLabel('Specialist', {exact:true}).fill('Cellular automata');
    await page.getByRole('textbox', {name:'Lesson', exact:true}).fill(lesson);
    await page.getByRole('button', {name:'Save checkpoint'}).click();
    await expect(page.getByRole('article')).toContainText(lesson);
  });
  await open(async page => {
    await expect(page.getByRole('heading', {name:'Simulation'})).toBeVisible();
    await expect(page.getByRole('article')).toContainText(lesson);
    await page.getByRole('button', {name:'History', exact:true}).click();
    await expect(page.getByRole('button', {name:'Inspect checkpoint'})).toBeVisible();
  });
});
