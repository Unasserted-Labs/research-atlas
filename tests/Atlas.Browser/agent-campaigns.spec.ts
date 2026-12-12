import { test, expect } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';

test.use({ timezoneId: 'America/Phoenix' });

test('review an agent objective, open its campaign, and retain a failed prototype report without restarting research', async ({ page, request }) => {
  test.setTimeout(150000);
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Coding agent research handoff', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const grantResponse = await request.post('/api/integrations/grants', { headers, data: { name: 'Prototype assistant', scopeNodeId: workspace.rootNodeId, capabilities: ['read', 'requestResearch', 'submitEvidence'] } });
  expect(grantResponse.ok()).toBeTruthy();
  const grant = await grantResponse.json();
  const agentUrl = grant.configuration.mcpServers.researchAtlas.env.ATLAS_AGENT_URL;
  const agentHeaders = { Authorization: `Bearer ${grant.token}` };
  const campaigns = async () => (await request.get('/api/campaigns', { headers })).json();
  const state = async () => (await request.get('/api/state', { headers })).json();
  const objective = 'Compare the smallest designs for a restart-safe local job queue. Establish how to retain queued work and avoid duplicate completed work; identify one concrete prototype.';
  const submission = await request.post(`${agentUrl}/agent/v1/campaigns`, { headers: agentHeaders, data: { idempotencyKey: 'queue-objective-' + workspace.id, title: 'Restart-safe local job queue', objective, budget: { maxModelCalls: 6, maxResearchCalls: 3, maxTasks: 4, maxDurationMinutes: 10 } } });
  expect(submission.ok()).toBeTruthy();
  const pending = await submission.json();
  expect(pending.status).toBe('pendingReview'); expect(pending.campaignId).toBeNull();
  expect(await campaigns()).toHaveLength(0);
  expect(await (await request.get('/api/conversations', { headers })).json()).toHaveLength(0);

  await page.addInitScript(id => localStorage.setItem('atlas.workspace', id), workspace.id);
  await page.goto('/research');
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Connections', exact: true }).click();
  await page.getByRole('tab', { name: /^Submissions/ }).click();
  const row = page.locator('.agent-submission-row').filter({ hasText: 'Restart-safe local job queue' });
  await expect(row).toContainText('Research objective'); await expect(row.locator('time')).toContainText(/Awaiting review · \d+s ago/);
  await row.click();
  const review = page.locator('.agent-submission-review');
  await expect(review).toContainText(objective);
  await expect(review.locator('.agent-campaign-budget > div').filter({ hasText: 'Model calls' }).locator('dd')).toHaveText('6');
  await expect(review.locator('.agent-campaign-budget > div').filter({ hasText: 'Research calls' }).locator('dd')).toHaveText('3');
  await expect(review.locator('.agent-campaign-budget > div').filter({ hasText: 'Routine tasks' }).locator('dd')).toHaveText('4');
  await expect(review.locator('.agent-campaign-budget > div').filter({ hasText: 'Active time' }).locator('dd')).toHaveText('10 min');
  await expect(review.locator('.agent-campaign-budget > div').filter({ hasText: 'Context per model request' }).locator('dd')).toContainText('Automatic');
  await expect(review).toContainText('authorizes initial planning');
  expect(await campaigns()).toHaveLength(0);
  if (process.env.ATLAS_SCREENSHOT_DIR) { mkdirSync(process.env.ATLAS_SCREENSHOT_DIR, { recursive: true }); await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'v04-agent-research-review.png'), animations: 'disabled', timeout: 30000 }); }
  await review.getByRole('button', { name: 'Accept and plan research', exact: true }).click();
  await review.getByRole('button', { name: 'Open research campaign', exact: true }).click();
  await expect(page.locator('.chat-pane')).toBeVisible();
  await expect.poll(async () => (await campaigns())[0]?.status, { timeout: 20000 }).toBe('awaitingApproval');
  const campaign = (await campaigns())[0];
  expect(campaign.contextProfile).toBe('auto');
  expect(await campaigns()).toHaveLength(1);
  const conversation = await (await request.get('/api/conversations/' + campaign.conversationId, { headers })).json();
  expect(conversation.title).toBe('Restart-safe local job queue'); expect(conversation.mode).toBe('research');
  const card = page.locator('.chat-pane .campaign-card');
  await expect(card).toHaveAttribute('data-campaign-id', campaign.id);
  await card.getByRole('button', { name: 'Why this area?' }).click();
  const areaReview = page.getByRole('dialog');
  await areaReview.getByRole('button', { name: 'Approve area', exact: true }).click();
  await areaReview.getByRole('button', { name: 'Close', exact: true }).click();
  await expect.poll(async () => (await campaigns())[0]?.status, { timeout: 25000 }).toBe('needsExperiment');
  const beforeExperiment = (await campaigns())[0]; expect(beforeExperiment.modelCallsUsed).toBeGreaterThan(0);

  const experiment = { idempotencyKey: 'queue-experiment-' + workspace.id, campaignId: campaign.id, nodeId: workspace.rootNodeId,
    title: 'Prototype report: replay duplicated completed work', question: 'Does completed work remain completed after restart?',
    setup: 'A synthetic queue with three jobs in a disposable database.', procedure: 'Complete two jobs, stop the process, restart it, and compare executed job identifiers.',
    expectedOutcome: 'Pass if only the remaining job executes. Fail if a completed identifier executes again.',
    observedOutcome: 'One completed job ran again after restart. FINAL_OBSERVATION: replay is not yet safe.', outcome: 'failed',
    limitations: 'One controlled restart on one machine; no production workload measurements.', codeRevision: 'synthetic-prototype-revision-001',
    artifactUrls: ['https://example.org/artifacts/queue-replay-report'] };
  const report = await request.post(`${agentUrl}/agent/v1/experiments`, { headers: agentHeaders, data: experiment }); expect(report.ok()).toBeTruthy();
  const reportRequest = await report.json(); expect(reportRequest.status).toBe('pendingReview');
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Connections', exact: true }).click();
  await page.getByRole('tab', { name: /^Submissions/ }).click();
  await page.locator('.agent-submission-row').filter({ hasText: experiment.title }).click();
  await expect(review.locator('.agent-experiment-outcome')).toContainText('Failed'); await expect(review.locator('.agent-experiment-outcome')).toContainText('Unverified report');
  for (const field of [experiment.question, experiment.setup, experiment.procedure, experiment.expectedOutcome, experiment.observedOutcome, experiment.limitations, experiment.codeRevision]) await expect(review).toContainText(field);
  await expect(review.getByRole('link', { name: experiment.artifactUrls[0], exact: true })).toHaveAttribute('href', experiment.artifactUrls[0]);
  await expect(review).toContainText('does not fetch artifacts, execute code, validate this outcome, or resume research');
  if (process.env.ATLAS_SCREENSHOT_DIR) { await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'v04-agent-experiment-review.png'), animations: 'disabled', timeout: 30000 }); }
  await review.getByRole('button', { name: 'Accept experiment record', exact: true }).click();
  await expect(review.getByRole('button', { name: 'Open research campaign', exact: true })).toBeVisible();
  await review.getByRole('button', { name: 'Open research campaign', exact: true }).click();
  await expect(card.locator('.campaign-evidence-notice')).toContainText('1 accepted experiment awaiting evaluation');
  await card.getByRole('button', { name: 'Show what Atlas did', exact: true }).click();
  await card.getByText('Experiment handoff · 1 report', { exact: true }).click();
  await expect(card.locator('[data-receipt-status="accepted"]')).toContainText(experiment.title);
  await expect(card.locator('[data-receipt-status="accepted"]')).toContainText('Accepted · awaiting evaluation');
  await card.getByRole('button', { name: 'Open saved experiment', exact: true }).click();
  await expect(page.locator('.evidence-view')).toContainText('Agent-reported experiment; not independently verified');
  await expect(page.locator('.evidence-view')).toContainText('FINAL_OBSERVATION: replay is not yet safe.');
  const saved = await state();
  const finding = saved.nodes.flatMap((node: any) => node.findings).find((item: any) => item.text.includes(experiment.codeRevision));
  expect(finding.kind).toBe('experiment'); expect(finding.confidence).toBe('low');
  const afterExperiment = (await campaigns())[0];
  expect(afterExperiment.status).toBe('needsExperiment'); expect(afterExperiment.modelCallsUsed).toBe(beforeExperiment.modelCallsUsed);

  const declined = await request.post(`${agentUrl}/agent/v1/experiments`, { headers: agentHeaders, data: { ...experiment, idempotencyKey: 'declined-report-' + workspace.id, title: 'Unnecessary duplicate prototype report' } }); expect(declined.ok()).toBeTruthy();
  const declinedRequest = await declined.json();
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Connections', exact: true }).click();
  await page.getByRole('tab', { name: /^Submissions/ }).click();
  await page.locator('.agent-submission-row').filter({ hasText: 'Unnecessary duplicate prototype report' }).click();
  await review.getByRole('button', { name: 'Reject submission', exact: true }).click();
  await expect(review.locator('.agent-submission-meta')).toContainText('Rejected');
  expect((await (await request.get(`${agentUrl}/agent/v1/requests/${declinedRequest.id}`, { headers: agentHeaders })).json()).status).toBe('rejected');
  expect((await state()).nodes.flatMap((node: any) => node.findings).filter((item: any) => item.text.includes(experiment.codeRevision))).toHaveLength(1);
  await page.setViewportSize({ width: 390, height: 844 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  expect(errors).toEqual([]);
});
