import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';

async function openConnections(page: Page) {
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('navigation', { name: 'Settings sections', exact: true }).getByRole('button', { name: 'Connections', exact: true }).click();
}

test('manage one instance connection across workspaces and change its default without replacing the token', async ({ page, request }) => {
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const original = await (await request.post('/api/workspaces', { data: { name: 'Original MCP workspace', seedExample: false } })).json();
  const additional = await (await request.post('/api/workspaces', { data: { name: 'Additional MCP workspace', seedExample: false } })).json();
  const originalHeaders = { 'X-Atlas-Workspace': original.id }, additionalHeaders = { 'X-Atlas-Workspace': additional.id };
  const topic = await (await request.post('/api/nodes', { headers: additionalHeaders, data: {
    parentId: additional.rootNodeId, title: 'Material structure', question: 'How do bonded structures fail?', runResearch: false,
  } })).json();
  const connected = await (await request.post('/api/integrations/grants', { headers: originalHeaders, data: {
    name: 'Shared coding assistant', scopeNodeId: original.rootNodeId, capabilities: ['controlAtlas'],
  } })).json();
  const scoped = await (await request.post('/api/integrations/grants', { headers: originalHeaders, data: {
    name: 'Original scoped reader', scopeNodeId: original.rootNodeId, capabilities: ['read'],
  } })).json();
  const agentUrl = connected.configuration.mcpServers.researchAtlas.env.ATLAS_AGENT_URL;
  const agentHeaders = { Authorization: `Bearer ${connected.token}` };
  await page.addInitScript(id => localStorage.setItem('atlas.workspace', id), additional.id);
  await page.goto('/research');
  await openConnections(page);
  await expect(page.getByRole('heading', { name: 'Connections for this Atlas instance', exact: true })).toBeVisible();
  await expect(page.locator('.agent-boundary-note')).toContainText('Switching workspaces in the browser does not change');
  const fullRow = page.locator(`[data-grant-id="${connected.grant.id}"]`);
  const scopedRow = page.locator(`[data-grant-id="${scoped.grant.id}"]`);
  await expect(fullRow).toContainText('Full control across all Atlas workspaces');
  await expect(fullRow.locator('.agent-grant-location')).toContainText(`Saved default: ${original.name}`);
  await expect(scopedRow).toContainText(`Scoped access in ${original.name}`);
  await expect(scopedRow).not.toContainText('Archived research scope');

  await fullRow.getByRole('button', { name: 'Edit permissions for Shared coding assistant', exact: true }).click();
  const editor = fullRow.getByRole('group', { name: 'Permissions for Shared coding assistant', exact: true });
  await expect(editor.getByLabel('Connection workspace', { exact: true })).toHaveValue(original.id);
  await editor.getByLabel('Connection workspace', { exact: true }).selectOption(additional.id);
  await editor.getByLabel('Agent research scope', { exact: true }).selectOption(topic.id);
  const updateResponse = page.waitForResponse(response => new URL(response.url()).pathname === `/api/integrations/grants/${connected.grant.id}` && response.request().method() === 'PATCH');
  await editor.getByRole('button', { name: 'Save permissions', exact: true }).click();
  const updated = await updateResponse; expect(updated.ok()).toBeTruthy();
  expect(updated.request().postDataJSON()).toMatchObject({ workspaceId: additional.id, scopeNodeId: topic.id });
  await expect(fullRow.locator('.agent-grant-location')).toContainText(`Saved default: ${additional.name} / ${topic.title}`);
  await expect(page.locator('.agent-settings').getByRole('status')).toContainText('no client configuration change is needed');
  const info = await request.get(`${agentUrl}/agent/v1/info`, { headers: agentHeaders });
  expect(info.ok()).toBeTruthy(); expect((await info.json()).scopeNodeId).toBe(topic.id);

  await scopedRow.getByRole('button', { name: 'Edit permissions for Original scoped reader', exact: true }).click();
  const scopedEditor = scopedRow.getByRole('group', { name: 'Permissions for Original scoped reader', exact: true });
  await expect(scopedEditor.getByLabel('Connection workspace', { exact: true })).toHaveCount(0);
  await expect(scopedEditor).toContainText(`Scoped access stays within ${original.name}`);
  await scopedEditor.getByRole('button', { name: 'Cancel', exact: true }).click();
  await page.getByRole('button', { name: 'Done', exact: true }).click();
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.locator('.workspace-list-select').filter({ hasText: original.name }).click();
  await openConnections(page);
  await expect(fullRow.locator('.agent-grant-location')).toContainText(`Saved default: ${additional.name} / ${topic.title}`);
  await expect(scopedRow.locator('.agent-grant-location')).toContainText(`Allowed location: ${original.name}`);

  // Creating from global Settings chooses its location explicitly, independently of the browser workspace.
  await page.getByRole('button', { name: 'New connection', exact: true }).click();
  await page.getByLabel('Agent connection name', { exact: true }).fill('Reader for the additional workspace');
  await page.getByLabel('Connection workspace', { exact: true }).selectOption(additional.id);
  await expect(page.getByLabel('Agent research scope', { exact: true })).toBeEnabled();
  await page.getByLabel('Agent research scope', { exact: true }).selectOption(topic.id);
  const creationResponse = page.waitForResponse(response => new URL(response.url()).pathname === '/api/integrations/grants' && response.request().method() === 'POST');
  await page.getByRole('button', { name: 'Create connection', exact: true }).click();
  const creation = await creationResponse; expect(creation.ok()).toBeTruthy();
  const newConnection = await creation.json();
  expect(newConnection.grant).toMatchObject({ workspaceId: additional.id, scopeNodeId: topic.id, authorityScope: 'scoped', capabilities: ['read'] });
  await page.getByRole('button', { name: 'I’ve saved the connection', exact: true }).click();
  await expect(page.locator(`[data-grant-id="${newConnection.grant.id}"]`)).toContainText(`Allowed location: ${additional.name} / ${topic.title}`);

  // Revocation is also instance-wide, even when its saved default is in another workspace.
  await fullRow.getByRole('button', { name: 'Revoke Shared coding assistant', exact: true }).click();
  await expect(fullRow).toHaveCount(0);
  expect((await request.get(`${agentUrl}/agent/v1/info`, { headers: agentHeaders })).status()).toBe(401);
  const remaining = await (await request.get('/api/integrations/grants')).json();
  expect(remaining.find((item: any) => item.id === scoped.grant.id)).toMatchObject({ workspaceId: original.id, scopeNodeId: original.rootNodeId, capabilities: ['read'] });
  expect(errors).toEqual([]);
});
