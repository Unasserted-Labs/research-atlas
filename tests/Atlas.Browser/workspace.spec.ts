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

test('import a Markdown handoff, review associations, apply once, and resume a scoped conversation', async ({ page, request }) => {
  test.setTimeout(90000);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  let state = await (await request.get('/api/state')).json();
  if (!state.workspace) state = await (await request.post('/api/setup', { data: { name: 'Import research', instructions: 'Preserve decisions and uncertainty.', seedExample: false } })).json();
  const rootId = state.workspace.rootNodeId;
  const existing = await (await request.post('/api/nodes', { data: {
    parentId: rootId, title: 'Imported research study', question: 'How should a research agent organize evidence?', runResearch: false,
  } })).json();
  const markdown = [
    '# Imported research study',
    '',
    'Goal: build a research workflow with configurable context budgets.',
    '',
    '## Research planning',
    '',
    'Decision: keep context budgets configurable rather than fixing them permanently.',
    '',
    '### Evidence retrieval',
    '',
    'Known failure: repeated searches retrieve duplicate evidence.',
    '',
    'Rejected approach: repeating every search discarded useful prior evidence.',
    '',
    'Open question: how can scoped retrieval preserve useful prior evidence without duplication?',
    '',
    'Source pointer (not independently verified): https://example.org/research-notes',
    '',
    '## Discarded scratchpad',
    '',
    'SECRET_UNSELECTED_BRANCH: these unrelated notes must stay outside accepted research.',
    '',
  ].join('\n');
  state = await (await request.get('/api/state')).json();
  const beforeNodes = state.nodes.length, beforeJobs = state.jobs.length;
  await page.goto('/');
  await page.getByRole('button', { name: 'Import research', exact: true }).first().click();
  await page.getByLabel('Choose research document').setInputFiles({ name: 'research-handoff.md', mimeType: 'text/markdown', buffer: Buffer.from(markdown) });
  await expect(page.getByText('research-handoff.md', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Analyze import', exact: true }).click();
  let imported: any;
  await expect.poll(async () => {
    const all = await (await request.get(`/api/imports?nodeId=${rootId}`)).json();
    imported = all.find((item: any) => item.fileName === 'research-handoff.md');
    return imported?.status;
  }).toBe('ready');
  imported = await (await request.get(`/api/imports/${imported.id}`)).json();
  expect(imported.plan.nodes.length).toBeGreaterThanOrEqual(4);
  state = await (await request.get('/api/state')).json();
  expect(state.nodes.length).toBe(beforeNodes);
  expect(state.jobs.length).toBe(beforeJobs);
  await expect(page.getByRole('heading', { name: 'Proposed research tree' })).toBeVisible();
  const originalPlan = imported.plan.nodes.find((node: any) => node.title === 'Imported research study');
  expect(originalPlan).toBeTruthy();
  const destination = page.getByLabel('Destination for Imported research study');
  if (!await destination.isVisible()) await page.getByRole('button', { name: 'Review Imported research study', exact: true }).click();
  await destination.selectOption(existing.id);
  await page.getByLabel('Include Discarded scratchpad', { exact: true }).uncheck();
  await page.getByRole('button', { name: 'Original', exact: true }).click();
  await expect(page.getByLabel('Original Markdown with line numbers')).toContainText('SECRET_UNSELECTED_BRANCH');
  await page.getByRole('button', { name: 'Close original', exact: true }).click();
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'import-review-desktop.png'), fullPage: true });
  await page.getByRole('button', { name: 'Apply selected branches', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Your research is connected.' })).toBeVisible();
  state = await (await request.get('/api/state')).json();
  expect(state.jobs.length).toBe(beforeJobs);
  expect(state.nodes.filter((node: any) => node.title === 'Imported research study')).toHaveLength(1);
  expect(state.nodes.some((node: any) => node.title === 'Discarded scratchpad')).toBeFalsy();
  const structural = state.nodes.find((node: any) => node.title === 'Research planning');
  const relaxation = state.nodes.find((node: any) => node.title === 'Evidence retrieval');
  expect(structural.parentId).toBe(existing.id);
  expect(relaxation.parentId).toBe(structural.id);
  expect(structural.findings.some((finding: any) => finding.kind === 'decision')).toBeTruthy();
  expect(relaxation.findings.some((finding: any) => finding.kind === 'rejectedApproach')).toBeTruthy();
  const acceptedEvidence = JSON.stringify(state.nodes.flatMap((node: any) => [...node.findings, ...node.sources]));
  expect(acceptedEvidence).not.toContain('SECRET_UNSELECTED_BRANCH');
  expect(JSON.stringify(state.nodes.map((node: any) => ({ summary: node.summary, question: node.question })))).not.toContain('SECRET_UNSELECTED_BRANCH');
  expect(relaxation.sources.some((source: any) => source.origin === 'importedMarkdown' && source.importId === imported.id && source.startLine > 0)).toBeTruthy();
  expect(state.proposals.some((proposal: any) => proposal.parentNodeId === relaxation.id && proposal.status === 'pending')).toBeTruthy();
  const sourceResponse = await request.get(`/api/imports/${imported.id}/source`);
  expect(await sourceResponse.text()).toBe(markdown);
  const appliedNodes = state.nodes.length;
  // Import the same content through the paste path, under a different filename.
  await page.getByRole('button', { name: 'Import research', exact: true }).first().click();
  await page.getByRole('tab', { name: 'Paste Markdown', exact: true }).click();
  await page.getByLabel('Document name', { exact: true }).fill('same-research-again.md');
  await page.getByLabel('Research Markdown', { exact: true }).fill(markdown);
  await page.getByRole('button', { name: 'Analyze import', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Your research is connected.' })).toBeVisible();
  expect((await (await request.get('/api/state')).json()).nodes.length).toBe(appliedNodes);
  const imports = await (await request.get(`/api/imports?nodeId=${rootId}`)).json();
  expect(imports.filter((item: any) => item.id === imported.id)).toHaveLength(1);
  expect(imports.some((item: any) => item.fileName === 'same-research-again.md')).toBeFalsy();
  await page.locator('.import-applied-banner').getByRole('button', { name: /Evidence retrieval/ }).click();
  await expect(page.getByRole('heading', { name: 'Evidence retrieval', exact: true })).toBeVisible();
  await page.getByRole('textbox', { name: 'Ask about Evidence retrieval' }).fill('Where did we leave off, and which approach was rejected?');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  await expect.poll(async () => (await (await request.get(`/api/nodes/${relaxation.id}/messages`)).json()).length).toBe(2);
  const messages = await (await request.get(`/api/nodes/${relaxation.id}/messages`)).json();
  expect(messages[1].scopeNodeIds).toEqual([relaxation.id]);
  await page.getByRole('button', { name: 'All research', exact: false }).click();
  await page.getByRole('tab', { name: 'Imports', exact: true }).click();
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(page.getByRole('heading', { name: 'Bring the work you’ve already done.' })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'import-mobile.png'), fullPage: true });
  expect(errors).toEqual([]);
});
