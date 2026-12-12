import { test, expect } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';

test('research in chat, inspect pinned history, prepare a task and ask without publication', async ({page, request}) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.goto('/');
  const input = page.getByRole('textbox', {name: 'Message Atlas'});
  const send = async (text: string) => {
    await input.fill(text);
    await input.press('Enter');
  };
  async function capture(name: string) {
    if (!process.env.ATLAS_SCREENSHOT_DIR) return;
    mkdirSync(process.env.ATLAS_SCREENSHOT_DIR, {recursive: true});
    await page.screenshot({path: resolve(process.env.ATLAS_SCREENSHOT_DIR, name + '.png'), animations: 'disabled'});
  }
  await expect(input).toBeVisible();
  await capture('specialist-chat');
  await send('Research computational matter simulation.');
  await expect(page.getByRole('button', {name: /Saved computational matter simulation · v1/})).toBeVisible();
  await send('Research granular matter.');
  await expect(page.getByRole('button', {name: /Saved granular matter · v1/})).toBeVisible();
  await send('Research cellular automata.');
  await expect(page.getByRole('button', {name: /Saved cellular automata · v1/})).toBeVisible();
  await send('Remember these benchmark results: synthetic fixture 12 ms.');
  await page.getByRole('button', {name: /Saved cellular automata · v2/}).click();
  await expect(page.getByRole('heading', {name: 'Added in v2'})).toBeVisible();
  await expect(page.locator('.sp-original').filter({hasText: 'synthetic fixture 12 ms'})).toBeVisible();
  await page.getByLabel('Revision', {exact: true}).selectOption({label: 'v1'});
  await expect(page.getByText(/Pinned parent/)).toBeVisible();
  await expect(page.locator('.sp-original')).not.toContainText('12 ms');
  await capture('specialist-history');
  await page.getByLabel('Implementation task').fill('Build the chunked solver');
  await page.getByRole('button', {name: 'Prepare context'}).click();
  await expect(page.locator('section pre')).toContainText('granular matter');
  await expect(page.locator('section pre')).not.toContainText('12 ms');
  await page.getByRole('button', {name: 'Chat with v1'}).click();
  await send('What did we learn about chunks?');
  await expect(page.locator('.sp-turn .sp-meta')).toContainText('ask · completed');
  await expect(page.locator('.sp-turn')).toHaveCount(1);
  await page.reload();
  await page.getByRole('navigation', {name: 'Atlas'}).getByText('Activity').click();
  await page.locator('.sp-event').filter({hasText: 'What did we learn about chunks?'}).getByRole('button').click();
  await expect(page.getByText(/Pinned · cellular automata · v1/)).toBeVisible();
  const data = await (await request.get('/api/library')).json();
  expect(data.specialists.find((s: {name: string}) => s.name === 'cellular automata').version).toBe(2);
  expect(errors).toEqual([]);
});

test('import an existing topic with a decision, then return to the intact workspace', async ({page, request}) => {
  const workspace = await (await request.post('/api/workspaces', {data: {name: 'SorcerySandbox fixture', seedExample: false}})).json();
  const headers = {'X-Atlas-Workspace': workspace.id};
  const topic = await (await request.post('/api/nodes', {headers, data: {parentId: workspace.rootNodeId, title: 'Material point method', question: 'Which scheme?', runResearch: false}})).json();
  const note = await request.post('/api/nodes/' + topic.id + '/notes', {headers, data: {kind: 'decision', text: 'Synthetic decision to defer implicit integration.'}});
  expect(note.ok()).toBeTruthy();
  await page.addInitScript(id => localStorage.setItem('atlas.workspace', id), workspace.id);
  await page.goto('/');
  await page.getByRole('button', {name: 'Settings', exact: true}).click();
  await page.getByRole('button', {name: 'Data', exact: true}).click();
  await expect(page.getByRole('link', {name: 'Download knowledge as JSON'})).toBeVisible();
  await page.getByRole('button', {name: 'Done', exact: true}).click();
  await page.getByRole('button', {name: 'Specialists', exact: true}).click();
  await page.getByRole('button', {name: 'Import a topic'}).click();
  await page.getByRole('combobox', {name: 'Research topic', exact: true}).selectOption(topic.id);
  await page.getByRole('button', {name: 'Import into library'}).click();
  await expect(page.locator('.sp-claim')).toContainText('defer implicit integration');
  await expect(page.getByRole('heading', {name: 'Material point method'})).toBeVisible();
  await page.getByRole('link', {name: 'Research workspaces'}).click();
  await expect(page.getByRole('button', {name: 'Switch workspace'})).toContainText(workspace.name);
  expect((await (await request.get('/api/state', {headers})).json()).nodes.find((n: {id: string}) => n.id === topic.id).findings).toHaveLength(1);
});
