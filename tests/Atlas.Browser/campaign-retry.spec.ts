import { test, expect } from '@playwright/test';
import { randomUUID } from 'node:crypto';

test('retry one eligible investigation and retain its earlier failure while other work stays stopped', async ({ page, request }) => {
  test.setTimeout(90000);
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Selected investigation retry', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const chat = await (await request.post('/api/conversations', { headers, data: { mode: 'research' } })).json();
  const created = await (await request.post('/api/campaigns', { headers, data: {
    conversationId: chat.id, scopeNodeId: workspace.rootNodeId, objective: 'Compare practical source verification methods.',
  } })).json();
  const endpoint = `/api/campaigns/${created.campaign.id}`;
  const read = async () => (await request.get(endpoint, { headers })).json();
  await expect.poll(async () => (await read()).campaign.status, { timeout: 20000 }).toBe('awaitingApproval');
  expect((await request.post(`${endpoint}/control`, { headers, data: { action: 'pause', expectedVersion: created.campaign.version } })).ok()).toBeTruthy();
  const area = (await read()).scopes[0];
  expect((await request.post(`${endpoint}/scopes/${area.id}/decision`, { headers, data: { decision: 'approve' } })).ok()).toBeTruthy();

  // Use an explicit UI fixture: provider failures and retry scheduling are covered by API tests.
  // The actual campaign remains paused, so this test cannot dispatch research or change its allowance.
  const fixture = await read();
  const now = new Date().toISOString();
  const task = { ...fixture.tasks[0], status: 'failed', startedAt: now, completedAt: now,
    question: 'Selected failed investigation', error: 'Evidence validation failed: no source-backed finding.' };
  const completed = { ...task, id: randomUUID(), status: 'completed', error: null, question: 'Previously completed investigation' };
  const previousObjective = { ...task, id: randomUUID(), objectiveVersion: fixture.campaign.version - 1, question: 'Earlier objective failure' };
  const neverStarted = { ...task, id: randomUUID(), status: 'cancelled', startedAt: null, question: 'Unstarted cancelled investigation' };
  const interrupted = { ...task, id: randomUUID(), status: 'cancelled', question: 'Interrupted investigation' };
  const queuedSibling = { ...task, id: randomUUID(), status: 'queued', startedAt: null, error: null, question: 'Unstarted sibling remains queued' };
  const deferredArea = { ...fixture.scopes[0], id: randomUUID(), status: 'deferred' };
  const unapproved = { ...task, id: randomUUID(), scopeId: deferredArea.id, question: 'Unapproved area failure' };
  fixture.campaign.status = 'failed'; fixture.campaign.error = task.error;
  fixture.campaign.provider = 'chatgpt'; fixture.campaign.model = 'earlier-model';
  fixture.providerSelection = { currentProvider: 'chatgpt', currentModel: 'selected-model', configured: true, selectionChanged: true, canContinueWithCurrent: true };
  fixture.accounting.recentInvocations = [
    { id: randomUUID(), purpose: 'investigation', operation: 'Earlier investigator', provider: 'chatgpt', model: 'earlier-model', researchEnabled: true, outcome: 'failed', createdAt: now },
    { id: randomUUID(), purpose: 'planning', operation: 'Legacy planning', provider: null, model: null, researchEnabled: false, outcome: 'completed', createdAt: now },
  ];
  fixture.scopes.push(deferredArea);
  fixture.tasks = [task, completed, previousObjective, neverStarted, interrupted, unapproved, queuedSibling];
  fixture.retries = [];
  let submitted: unknown, stopped: unknown;
  await page.route('**/api/campaigns**', async route => {
    const url = new URL(route.request().url());
    if (url.pathname === `${endpoint}/retry/stop` && route.request().method() === 'POST') {
      stopped = route.request().postDataJSON();
      fixture.retries[0].status = 'cancelled'; fixture.retries[0].completedAt = new Date().toISOString();
      fixture.campaign.status = 'paused';
      await route.fulfill({ json: fixture }); return;
    }
    if (url.pathname === `${endpoint}/retry` && route.request().method() === 'POST') {
      submitted = route.request().postDataJSON();
      fixture.retries.push({
        id: randomUUID(), campaignId: fixture.campaign.id, scopeId: task.scopeId, taskId: task.id,
        objectiveVersion: fixture.campaign.version, status: 'queued', previousStatus: task.status,
        previousSummary: task.summary, previousError: task.error, previousStartedAt: now, previousCompletedAt: now,
        previousFindingIds: [], previousSourceIds: [], previousReusedFindingIds: [], previousReusedSourceIds: [],
        previousContextTruncated: false, previousInputTokens: null, previousOutputTokens: null,
        previousObservedSearchCalls: null, investigationOperationId: null, reviewId: null, followUpProposal: '',
        createdAt: now, completedAt: null,
      });
      fixture.campaign.status = 'queued'; fixture.campaign.error = null;
      fixture.tasks[0] = { ...task, status: 'queued', error: null, startedAt: null, completedAt: null };
      await route.fulfill({ json: fixture }); return;
    }
    if (url.pathname === endpoint) { await route.fulfill({ json: fixture }); return; }
    if (url.pathname === '/api/campaigns') { await route.fulfill({ json: [fixture.campaign] }); return; }
    await route.continue();
  });
  await page.addInitScript(({ workspaceId, conversationId }) => {
    localStorage.setItem('atlas.workspace', workspaceId);
    localStorage.setItem(`atlas.conversation.${workspaceId}`, conversationId);
  }, { workspaceId: workspace.id, conversationId: chat.id });
  await page.goto('/research');
  const card = page.locator('.chat-pane .campaign-card');
  await expect(card.locator('.campaign-provider-selection')).toContainText('Resume and retry use selected-model (chatgpt)');
  await expect(card.locator('.campaign-provider-selection')).toContainText('previous execution selected earlier-model');
  await card.getByRole('button', { name: 'Show what Atlas did', exact: true }).click();
  await card.locator('.campaign-accounting-details > summary').filter({ hasText: 'Usage by purpose' }).click();
  await card.locator('.campaign-call-records > summary').click();
  await expect(card.locator('.campaign-call-provider').first()).toContainText('Provider: chatgpt · Model: earlier-model');
  await expect(card.locator('.campaign-call-provider').last()).toContainText('were not recorded for this earlier call');
  await expect(card.locator('.campaign-call-records')).not.toContainText('selected-model');
  const selected = card.locator(`[data-task-id="${task.id}"]`);
  await selected.locator('summary').click();
  await expect(selected).toContainText(task.error);
  await expect(selected).toContainText('leaves other investigations stopped');
  for (const excluded of [completed, previousObjective, neverStarted, unapproved, queuedSibling]) {
    const investigation = card.locator(`[data-task-id="${excluded.id}"]`);
    await investigation.locator(':scope > summary').click();
    await expect(investigation).toHaveAttribute('open', '');
    await expect(investigation.getByRole('button', { name: 'Retry this investigation', exact: true })).toHaveCount(0);
  }
  const interruptedInvestigation = card.locator(`[data-task-id="${interrupted.id}"]`);
  await interruptedInvestigation.locator(':scope > summary').click();
  await expect(interruptedInvestigation.getByRole('button', { name: 'Retry this investigation', exact: true })).toBeVisible();
  await selected.getByRole('button', { name: 'Retry this investigation', exact: true }).click();
  await expect.poll(() => submitted).toEqual({ expectedVersion: fixture.campaign.version, scopeId: task.scopeId, taskId: task.id });
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(card).toContainText('Other investigations remain stopped.');
  await expect(card.getByRole('button', { name: 'End focused retry', exact: true })).toHaveCount(0);
  await expect(selected.getByRole('region', { name: 'Previous investigation attempts' })).toContainText(task.error);
  await expect(card.getByRole('button', { name: 'Retry this investigation', exact: true })).toHaveCount(0);
  await expect(card.locator(`[data-task-id="${completed.id}"]`)).toContainText('completed');

  fixture.campaign.status = 'failed'; fixture.retries[0].status = 'failed';
  fixture.tasks[0] = { ...task, error: 'The selected retry also failed.' };
  await page.reload();
  await expect(card).toContainText('This campaign is restricted to one investigation and its assessment.');
  await expect(card).not.toContainText('Retrying one investigation');
  await expect(card).toContainText('Ending the focused retry keeps this campaign paused.');
  await card.getByRole('button', { name: 'End focused retry', exact: true }).click();
  await expect.poll(() => stopped).toEqual({ expectedVersion: fixture.campaign.version, retryId: fixture.retries[0].id });
  await expect(card.locator('.campaign-status')).toContainText('Paused');
  await expect(card.getByRole('region', { name: 'Focused investigation retry' })).toHaveCount(0);
  await expect(card.getByRole('button', { name: 'Resume research', exact: true })).toBeVisible();
  await card.getByRole('button', { name: 'Show what Atlas did', exact: true }).click();
  await selected.locator('summary').click();
  await expect(selected.getByRole('region', { name: 'Previous investigation attempts' })).toContainText(task.error);
  await expect(card.locator(`[data-task-id="${queuedSibling.id}"]`)).toContainText('queued');

  fixture.campaign.status = 'cancelled';
  await page.reload();
  await card.getByRole('button', { name: 'Show what Atlas did', exact: true }).click();
  for (const investigation of await card.locator('.campaign-task').all()) {
    await investigation.locator(':scope > summary').click();
    await expect(investigation).toHaveAttribute('open', '');
  }
  await expect(card.getByRole('button', { name: 'Retry this investigation', exact: true })).toHaveCount(0);
  expect(errors).toEqual([]);
});
