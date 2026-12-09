import { test, expect } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';

test('create workspace, research, approve a branch, narrow chat, and restore persisted history', async ({ page, request }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.goto('/');
  await expect(page.getByRole('button', { name: 'Create workspace' })).toBeVisible();
  await page.getByLabel('Workspace name').fill('Agentic Research Lab');
  await page.getByLabel('How should Atlas approach your research?').fill('Prefer primary sources. Distinguish observed evidence from inference. Focus on reproducible agent-assisted research.');
  await page.getByRole('button', { name: 'Create workspace' }).click();
  await expect(page.getByRole('heading', { name: 'Your research, connected.' })).toBeVisible();
  await expect(page.getByText('DEMO · ILLUSTRATIVE CONTENT')).toBeVisible();
  await expect(page.getByRole('button', { name: 'All research', exact: false })).toBeVisible();
  if (process.env.ATLAS_SCREENSHOT_DIR) {
    mkdirSync(process.env.ATLAS_SCREENSHOT_DIR, { recursive: true });
    await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'workspace-desktop.png'), fullPage: true });
  }
  await page.getByRole('button', { name: 'New research topic' }).click();
  await page.getByLabel('Topic name').fill('Context retrieval experiment');
  await page.getByLabel('What do you want to understand?').fill('How can scoped retrieval preserve relevant evidence without exceeding context budgets?');
  // Explicit creation with the checked research option authorizes this one job.
  await page.getByRole('button', { name: 'Create topic', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Context retrieval experiment', exact: true })).toBeVisible();
  let state = await (await request.get('/api/state')).json();
  const topic = state.nodes.find((node: any) => node.title === 'Context retrieval experiment');
  if (!state.jobs.some((job: any) => job.nodeId === topic.id)) {
    await page.getByRole('button', { name: 'Start research', exact: true }).click();
  }
  await expect.poll(async () => {
    const current = await (await request.get('/api/state')).json();
    return current.jobs.find((job: any) => job.nodeId === topic.id)?.status;
  }).toBe('completed');
  await page.getByRole('tab', { name: /Proposals/ }).click();
  await expect(page.getByRole('button', { name: 'Approve research' }).first()).toBeVisible();
  state = await (await request.get('/api/state')).json();
  const before = state.nodes.length;
  await page.getByRole('button', { name: 'Approve research' }).first().click();
  await expect.poll(async () => (await (await request.get('/api/state')).json()).nodes.length).toBe(before + 1);
  state = await (await request.get('/api/state')).json();
  const child = state.nodes.find((node: any) => node.parentId === topic.id);
  await expect.poll(async () => {
    const current = await (await request.get('/api/state')).json();
    return current.jobs.find((job: any) => job.nodeId === child.id)?.status;
  }).toBe('completed');
  await page.getByLabel('Filter proposals').selectOption('all');
  await page.getByRole('button', { name: 'Open research branch' }).first().click();
  await expect(page.getByRole('heading', { name: child.title, exact: true })).toBeVisible();
  const composer = page.getByRole('textbox', { name: `Ask about ${child.title}` });
  await composer.fill('What evidence belongs to this branch?');
  await page.getByRole('button', { name: 'Send message' }).click();
  await expect(page.getByText('Illustrative demo — no AI call.')).toBeVisible();
  const messages = await (await request.get(`/api/nodes/${child.id}/messages`)).json();
  expect(messages).toHaveLength(2);
  expect(messages[1].scopeNodeIds).toContain(child.id);
  expect(messages[1].scopeNodeIds).not.toContain(topic.id);
  await page.reload();
  await expect(page.getByText('What evidence belongs to this branch?', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'All research', exact: false }).click();
  await expect(page.getByRole('textbox', { name: `Ask about ${state.workspace.name}` })).toBeVisible();
  await expect(page.getByText('What evidence belongs to this branch?', { exact: true })).toHaveCount(0);
  const beforeChatProposal = await (await request.get('/api/state')).json();
  await page.getByRole('textbox', { name: `Ask about ${state.workspace.name}` }).fill('Research evidence retrieval in agentic systems');
  await page.getByRole('button', { name: 'Send message' }).click();
  await expect.poll(async () => {
    const current = await (await request.get('/api/state')).json();
    return current.proposals.filter((proposal: any) => proposal.parentNodeId === state.workspace.rootNodeId).length;
  }).toBe(1);
  const afterChatProposal = await (await request.get('/api/state')).json();
  expect(afterChatProposal.nodes.length).toBe(beforeChatProposal.nodes.length);
  expect(afterChatProposal.jobs.length).toBe(beforeChatProposal.jobs.length);
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Model connection', exact: true }).click();
  await expect(page.getByLabel('Model provider')).toHaveValue('demo');
  await page.getByRole('button', { name: 'Done', exact: true }).click();
  const exported = await (await request.get('/api/export')).json();
  expect(JSON.stringify(exported)).toContain('What evidence belongs to this branch?');
  expect(errors).toEqual([]);
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(page.getByRole('button', { name: 'Open topic navigation' })).toBeVisible();
  await page.getByRole('button', { name: 'Open scoped chat' }).click();
  await expect(page.getByRole('textbox', { name: `Ask about ${state.workspace.name}` })).toBeVisible();
  await expect.poll(async () => { const box = await page.locator('.chat-wrapper').boundingBox(); return !!box && Math.abs(box.x) < 1 && Math.abs(box.width - 390) < 1; }).toBeTruthy();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'workspace-mobile.png'), fullPage: true });
});
