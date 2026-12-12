import { test, expect } from '@playwright/test';

test('show a testable brief and advance a milestone without replacing the objective or approved areas', async ({ page, request }) => {
  test.setTimeout(120000);
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Research milestone continuity', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const conversation = await (await request.post('/api/conversations', { headers, data: { title: 'Archive provenance', mode: 'research' } })).json();
  const objective = 'Establish a practical way to retain reliable citation provenance as a research archive grows.';
  const created = await (await request.post('/api/campaigns', { headers, data: { conversationId: conversation.id, scopeNodeId: workspace.rootNodeId, objective } })).json();
  const read = async () => (await request.get(`/api/campaigns/${created.campaign.id}`, { headers })).json();
  await expect.poll(async () => (await read()).campaign.status, { timeout: 20000 }).toBe('awaitingApproval');
  for (const scope of (await read()).scopes.filter((item: any) => item.status === 'pending')) {
    expect((await request.post(`/api/campaigns/${created.campaign.id}/scopes/${scope.id}/decision`, { headers, data: { decision: 'approve' } })).ok()).toBeTruthy();
  }
  await expect.poll(async () => (await read()).campaign.status, { timeout: 25000 }).toBe('needsExperiment');
  const before = await read(); expect(before.lifecycle.experiments.length).toBeGreaterThan(0);
  const approvedIds = before.scopes.filter((scope: any) => scope.status === 'approved').map((scope: any) => scope.id);
  const reviewIds = before.reviews.map((review: any) => review.id);

  await page.addInitScript(({ workspaceId, conversationId }) => {
    localStorage.setItem('atlas.workspace', workspaceId); localStorage.setItem(`atlas.conversation.${workspaceId}`, conversationId);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText: async (text: string) => { (window as any).copiedExperiment = text; } } });
  }, { workspaceId: workspace.id, conversationId: conversation.id });
  await page.goto('/research');
  const card = page.locator('.chat-pane .campaign-card');
  await card.getByRole('button', { name: 'Show what Atlas did', exact: true }).click();
  await expect(card.getByRole('region', { name: 'What produced this brief' })).toBeVisible();
  const specification = card.locator('.campaign-experiment-specification').first();
  await specification.locator('summary').click();
  await expect(specification).toContainText('Success criteria');
  await expect(specification).toContainText('Failure criteria');
  await expect(specification).toContainText('Measurements to collect');
  await specification.getByRole('button', { name: 'Copy experiment brief', exact: true }).click();
  const copied = await page.evaluate(() => (window as any).copiedExperiment);
  expect(copied).toContain('Experiment reference:'); expect(copied).toContain('## Success criteria');

  await card.getByText('Milestones and research decisions', { exact: true }).click();
  await card.getByRole('button', { name: 'Set the next milestone', exact: true }).click();
  const milestoneTitle = 'Preserve references across an archive reorganization';
  await card.getByLabel('Milestone title', { exact: true }).fill(milestoneTitle);
  await card.getByLabel('Milestone question', { exact: true }).fill('Can a source retain its identity after a document moves to another topic?');
  await card.getByLabel('Milestone success criteria', { exact: true }).fill('A controlled move preserves every original citation and flags any missing reference.');
  await card.getByRole('button', { name: 'Save milestone and reassess', exact: true }).click();
  await expect(card.getByRole('region', { name: 'Current research direction' })).toContainText(milestoneTitle);
  await expect.poll(async () => (await read()).reviews.some((review: any) => !reviewIds.includes(review.id) && ['completed', 'partial'].includes(review.status)), { timeout: 25000 }).toBeTruthy();
  const after = await read();
  expect(after.campaign.objective).toBe(objective); expect(after.campaign.version).toBe(before.campaign.version);
  expect(after.lifecycle.milestones.some((item: any) => item.id === after.lifecycle.currentMilestoneId && item.title === milestoneTitle)).toBeTruthy();
  expect(after.scopes.filter((scope: any) => scope.status === 'approved').map((scope: any) => scope.id)).toEqual(expect.arrayContaining(approvedIds));
  expect(after.lifecycle.nextAction.rationale).toBeTruthy();
  await expect(card.getByRole('region', { name: 'What produced this brief' })).toContainText('No newly completed investigation informed this review.');
  await page.reload();
  await expect(card.getByRole('region', { name: 'Current research direction' })).toContainText(milestoneTitle);

  const targetExperiment = after.lifecycle.experiments.find((item: any) => item.milestoneId === after.lifecycle.currentMilestoneId);
  expect(targetExperiment).toBeTruthy();
  const grant = await (await request.post('/api/integrations/grants', { headers, data: {
    name: 'Milestone measurement assistant', scopeNodeId: workspace.rootNodeId, capabilities: ['read', 'submitEvidence'],
  } })).json();
  const agentUrl = grant.configuration.mcpServers.researchAtlas.env.ATLAS_AGENT_URL;
  const reportResponse = await request.post(`${agentUrl}/agent/v1/experiments`, { headers: { Authorization: `Bearer ${grant.token}` }, data: {
    idempotencyKey: `milestone-result-${workspace.id}`, campaignId: created.campaign.id, nodeId: targetExperiment.nodeId,
    experimentId: targetExperiment.id, milestoneId: after.lifecycle.currentMilestoneId,
    title: 'Synthetic archive-move measurement', question: targetExperiment.question, setup: targetExperiment.setup, procedure: targetExperiment.procedure,
    expectedOutcome: targetExperiment.successCriteria, observedOutcome: 'RESULT_FIXTURE: one citation was lost in the controlled move. The submitted pass claim needs evaluation.', outcome: 'passed',
    codeRevision: 'synthetic-measurement-001', limitations: 'Synthetic browser regression report; no real archive benchmark was run.', artifactUrls: ['https://example.org/archive-move-fixture'],
  } });
  expect(reportResponse.ok()).toBeTruthy();
  const submitted = await reportResponse.json();
  expect((await request.post(`/api/integrations/requests/${submitted.id}/decision`, { headers, data: { approve: true } })).ok()).toBeTruthy();
  await expect.poll(async () => (await read()).lifecycle.results.length).toBe(1);
  await card.getByRole('button', { name: 'Show what Atlas did', exact: true }).click();
  const resultCard = card.locator(`[data-experiment-id="${targetExperiment.id}"]`);
  await resultCard.locator('summary').click();
  await expect(resultCard).toContainText('Agent-reported outcome: Passed');
  await expect(resultCard).toContainText('Unverified report');
  await expect(resultCard).toContainText('RESULT_FIXTURE: one citation was lost');
  await expect(resultCard.locator('.campaign-report-assessment')).toContainText('awaiting evaluation against the experiment criteria');
  await card.getByRole('button', { name: 'Resume research', exact: true }).click();
  await expect.poll(async () => (await read()).evidenceReceipts.find((receipt: any) => receipt.requestId === submitted.id)?.evaluatedAt, { timeout: 25000 }).toBeTruthy();
  await expect(resultCard.locator('.campaign-report-assessment')).not.toContainText('awaiting evaluation');
  await expect(resultCard).toContainText('Agent-reported outcome: Passed');
  await expect(resultCard).toContainText('Unverified report');
  expect(errors).toEqual([]);
});
