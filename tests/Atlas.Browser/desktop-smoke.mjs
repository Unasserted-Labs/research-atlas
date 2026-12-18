import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readdir, readFile, rm } from 'node:fs/promises';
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
  // Run the shipped app without a developer's Git installation on PATH.
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^(path$|git_)/i.test(key)));
  env.PATH = process.platform === 'win32' ? path.join(process.env.SystemRoot, 'System32') : path.join(dir, 'empty-bin');
  env.Integrations__AgentPort = '0';
  await mkdir(path.join(dir, 'empty-bin'));
  async function open(check) {
    const client = await electron.launch({
      executablePath, timeout: 45_000,
      args: ['--user-data-dir=' + path.join(dir, 'profile'), '--data-dir', path.join(dir, 'data'), '--port', String(port),
        ...(process.platform === 'linux' && !process.env.DISPLAY ? ['--ozone-platform=headless', '--disable-gpu'] : [])],
      env,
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
      assert.deepEqual(await page.evaluate(() => Object.keys(window.atlasDesktop)), ['chooseFolder']);
      await check(page, client);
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
  const folder = path.join(dir, 'Garden Planner');
  const config = path.join(folder, '.codex', 'config.toml');
  await mkdir(folder);
  const lesson = 'Use double buffering for synchronous updates.';
  await open(async (page, client) => {
    // Exercise the production preload, IPC validation and form. Only the OS dialog is replaced.
    await client.evaluate(({dialog, BrowserWindow}, folder) => {
      const answers = [folder, null, folder];
      dialog.showOpenDialog = async (parent, options) => {
        if (parent !== BrowserWindow.getAllWindows()[0] || options.properties.join(',') !== 'openDirectory')
          throw new Error('Expected a folder dialog attached to the ATLAS window.');
        const next = answers.shift();
        return {canceled: !next, filePaths: next ? [next] : []};
      };
    }, folder);
    const browse = page.getByRole('button', {name:'Browse for project folder'});
    const input = page.getByLabel('Project folder', {exact: true});
    const name = page.getByLabel('Project name');
    await browse.click();
    await expect(input).toHaveValue(folder);
    await expect(name).toHaveValue('Garden Planner');
    await name.fill('Simulation');
    await input.fill('keep on cancel');
    await browse.click();
    await expect(browse).toBeEnabled();
    await expect(input).toHaveValue('keep on cancel');
    await browse.click();
    await expect(input).toHaveValue(folder);
    await expect(name).toHaveValue('Simulation');
    await expect(page.getByRole('checkbox', {name:'Set up Codex Desktop'})).toBeChecked();
    await page.getByRole('button', {name:'Connect project'}).click();
    await expect(page.getByRole('heading', {name:'MCP and hooks installed'})).toBeVisible();
    await expect(page.getByLabel('ATLAS_PROJECT_TOKEN')).toHaveCount(0);
    const toml = await readFile(config, 'utf8');
    assert.ok(toml.includes('[mcp_servers.atlas_project]'));
    assert.ok(toml.includes('[[hooks.UserPromptSubmit]]'));
    assert.doesNotMatch(toml, /ATLAS_PROJECT_TOKEN|atlas_project_[\w-]{43}/);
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
    await expect(page.getByRole('button', {name:'Worktree'})).toHaveCount(0);
    await page.getByRole('button', {name:'History', exact:true}).click();
    await expect(page.getByRole('button', {name:'Inspect checkpoint'})).toBeVisible();
    await page.getByRole('button', {name:'Codex Desktop', exact:true}).click();
    await expect(page.getByRole('heading', {name:'MCP and hooks installed'})).toBeVisible();
    await page.getByRole('button', {name:'Remove ATLAS entries'}).click();
    await expect(page.getByRole('button', {name:'Set up Codex Desktop'})).toBeVisible();
  });
  assert.deepEqual(await readdir(folder), []);
});
