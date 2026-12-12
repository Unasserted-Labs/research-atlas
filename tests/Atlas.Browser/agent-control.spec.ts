import { test, expect } from '@playwright/test';

test('enable full Atlas control on an existing connection and return it to scoped access', async ({ page, request }) => {
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Delegated research settings', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const response = await request.post('/api/integrations/grants', { headers, data: {
    name: 'Trusted prototype assistant', scopeNodeId: workspace.rootNodeId, capabilities: ['read'],
  } });
  expect(response.ok()).toBeTruthy();
  const connection = await response.json();
  const agentUrl = connection.configuration.mcpServers.researchAtlas.env.ATLAS_AGENT_URL;
  const agentHeaders = { Authorization: `Bearer ${connection.token}` };
  const grants = async () => (await request.get('/api/integrations/grants', { headers })).json();
  const info = async () => (await request.get(`${agentUrl}/agent/v1/info`, { headers: agentHeaders })).json();
  await page.addInitScript(id => localStorage.setItem('atlas.workspace', id), workspace.id);
  await page.goto('/research');
  async function openConnections() {
    await page.getByRole('button', { name: 'Settings', exact: true }).click();
    await page.getByRole('navigation', { name: 'Settings sections', exact: true }).getByRole('button', { name: 'Connections', exact: true }).click();
  }
  await openConnections();
  const row = page.locator(`[data-grant-id="${connection.grant.id}"]`);
  await row.getByRole('button', { name: 'Edit permissions for Trusted prototype assistant', exact: true }).click();
  const editor = row.getByRole('group', { name: 'Permissions for Trusted prototype assistant', exact: true });
  await expect(editor.getByRole('checkbox', { name: 'Full Atlas control', exact: true })).not.toBeChecked();
  await editor.getByRole('checkbox', { name: 'Full Atlas control', exact: true }).check();
  await expect(editor).toContainText('every workspace, including private conversations and global settings');
  await expect(editor).toContainText('accept its own submitted measurements');
  await expect(editor.getByRole('checkbox', { name: 'Read saved research', exact: true })).toBeChecked();
  await expect(editor.getByRole('checkbox', { name: 'Read saved research', exact: true })).toBeDisabled();
  await editor.getByRole('button', { name: 'Save permissions', exact: true }).click();
  await expect(row).toContainText('Full control across all Atlas workspaces');
  await expect(page.locator('.agent-settings').getByRole('status')).toContainText('existing token continues to work');
  expect((await info()).capabilities).toContain('controlAtlas');
  expect((await grants())[0].id).toBe(connection.grant.id);

  await page.reload();
  await openConnections();
  await expect(row).toContainText('Full Atlas control');
  await row.getByRole('button', { name: 'Edit permissions for Trusted prototype assistant', exact: true }).click();
  await editor.getByRole('checkbox', { name: 'Full Atlas control', exact: true }).uncheck();
  for (const name of ['Suggest research', 'Submit evidence for review', 'Submit research handoffs'])
    await editor.getByRole('checkbox', { name, exact: true }).uncheck();
  await editor.getByRole('button', { name: 'Save permissions', exact: true }).click();
  await expect(row).toContainText('Read saved research');
  await expect(row).not.toContainText('Full Atlas control');
  expect((await info()).capabilities).toEqual(['read']);
  expect((await grants())[0].scopeNodeId).toBe(workspace.rootNodeId);
});
