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
    await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'workspace-desktop.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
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
  const pendingBeforeSave = await page.locator('.proposal-card').count();
  const savedTitle = await page.locator('.proposal-card h3').first().innerText();
  await page.getByRole('button', { name: 'Save for later', exact: true }).first().click();
  await expect(page.locator('.proposal-card')).toHaveCount(pendingBeforeSave - 1);
  await expect(page.locator('.proposal-card h3').filter({ hasText: savedTitle })).toHaveCount(0);
  await page.getByRole('tab', { name: /Saved for later/ }).click();
  await expect(page.locator('.proposal-card h3')).toHaveText(savedTitle);
  await page.getByRole('button', { name: 'Return to review', exact: true }).click();
  await expect(page.locator('.proposal-card')).toHaveCount(0);
  await page.getByRole('tab', { name: /Awaiting review/ }).click();
  await expect(page.locator('.proposal-card')).toHaveCount(pendingBeforeSave);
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
  await page.getByRole('tab', { name: /^Approved/ }).click();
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
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'workspace-mobile.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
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
  await expect(page.getByRole('heading', { name: 'Proposed research tree' })).toBeVisible({ timeout: 15000 });
  const originalPlan = imported.plan.nodes.find((node: any) => node.title === 'Imported research study');
  expect(originalPlan).toBeTruthy();
  const destination = page.getByLabel('Destination for Imported research study');
  if (!await destination.isVisible()) await page.getByRole('button', { name: 'Review Imported research study', exact: true }).click();
  await destination.selectOption(existing.id);
  expect(await page.locator('.import-note .markdown').first().evaluate(element => parseFloat(getComputedStyle(element).fontSize))).toBeGreaterThanOrEqual(14);
  await page.getByLabel('Include Discarded scratchpad', { exact: true }).uncheck();
  await page.getByRole('button', { name: 'Original', exact: true }).click();
  await expect(page.getByLabel('Original Markdown with line numbers')).toContainText('SECRET_UNSELECTED_BRANCH');
  await page.getByRole('button', { name: 'Close original', exact: true }).click();
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'import-review-desktop.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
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
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'import-mobile.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
  expect(errors).toEqual([]);
});

test('use readable themes, zoom the map, and manage isolated workspaces and intact branches', async ({ page, request }) => {
  test.setTimeout(120000);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const workspaces = await (await request.get('/api/workspaces')).json();
  const original = workspaces[0] || await (await request.post('/api/workspaces', { data: { name: 'Original research', seedExample: false } })).json();
  await page.goto('/');
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('button', { name: /Dark Dark canvas/ }).click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
  await page.getByRole('button', { name: 'Done', exact: true }).click();
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('button', { name: /System Follow your device/ }).click();
  await page.emulateMedia({ colorScheme: 'light' });
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
  await page.emulateMedia({ colorScheme: 'dark' });
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
  await page.getByRole('button', { name: /Light White canvas/ }).click();
  await page.getByRole('button', { name: 'Done', exact: true }).click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
  const readable = await page.locator('.chat-composer textarea').evaluate(element => parseFloat(getComputedStyle(element).fontSize));
  expect(readable).toBeGreaterThanOrEqual(15);

  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.getByRole('button', { name: 'New workspace', exact: true }).click();
  await page.getByLabel('Workspace name', { exact: true }).fill('Research lab');
  await page.getByLabel('Research instructions', { exact: true }).fill('Keep experiments attached to concepts.');
  await page.getByRole('button', { name: 'Create workspace', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Switch workspace' })).toContainText('Research lab');
  const workspace = (await (await request.get('/api/workspaces')).json()).find((item: any) => item.name === 'Research lab');
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const state = async () => (await request.get('/api/state', { headers })).json();
  expect((await state()).nodes).toHaveLength(1);
  expect((await request.get('/api/state')).status()).toBe(409);
  await page.getByRole('button', { name: 'New research topic' }).click();
  await page.getByLabel('Topic name', { exact: true }).fill('Task scheduling');
  await page.getByRole('combobox', { name: 'Category', exact: true }).selectOption('problem');
  await page.getByLabel('What do you want to understand?').fill('How should independent investigations share resources?');
  await page.getByRole('checkbox', { name: /Start researching immediately/ }).uncheck();
  await page.getByRole('button', { name: 'Create topic', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Task scheduling', exact: true })).toBeVisible();
  const scheduling = (await state()).nodes.find((node: any) => node.title === 'Task scheduling');
  const architecture = await (await request.post('/api/nodes', { headers, data: { parentId: workspace.rootNodeId, title: 'Research architecture', question: 'Which boundaries should agents respect?', runResearch: false } })).json();
  const latency = await (await request.post('/api/nodes', { headers, data: { parentId: scheduling.id, title: 'Retrieval latency', question: 'How quickly can relevant sources be retrieved?', runResearch: false } })).json();
  const navigation = page.getByRole('navigation', { name: 'Research tree', exact: true });
  await navigation.getByRole('button', { name: 'Retrieval latency', exact: true }).click();
  await page.getByRole('button', { name: 'Edit research question', exact: true }).click();
  await page.getByRole('button', { name: /Add note or experiment/ }).click();
  await page.getByRole('combobox', { name: 'Note type', exact: true }).selectOption('experiment');
  await page.getByLabel('Note content', { exact: true }).fill('EXPERIMENT_IDENTITY: retrieval latency fell after four iterations.');
  await page.getByRole('button', { name: 'Save note', exact: true }).click();
  await expect(page.locator('.evidence-view')).toContainText('EXPERIMENT_IDENTITY');
  await page.getByRole('textbox', { name: 'Ask about Retrieval latency', exact: true }).fill('What did this experiment establish?');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  await expect(page.getByText('Illustrative demo — no AI call.', { exact: true })).toBeVisible();
  const finding = (await state()).nodes.find((node: any) => node.id === latency.id).findings[0];
  await navigation.getByRole('button', { name: 'Actions for Task scheduling', exact: true }).click();
  await page.getByRole('button', { name: /Move branch/ }).click();
  await page.getByLabel('New parent topic', { exact: true }).selectOption(architecture.id);
  await page.getByRole('button', { name: 'Move branch', exact: true }).click();
  await expect.poll(async () => (await state()).nodes.find((node: any) => node.id === latency.id).depth).toBe(3);
  expect((await state()).nodes.find((node: any) => node.id === scheduling.id).parentId).toBe(architecture.id);
  await expect(page.getByText('What did this experiment establish?', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Manage research', exact: true }).click();
  await page.getByRole('button', { name: 'Change history', exact: true }).click();
  await page.getByRole('button', { name: 'Undo change', exact: true }).first().click();
  await expect.poll(async () => (await state()).nodes.find((node: any) => node.id === scheduling.id).parentId).toBe(workspace.rootNodeId);
  expect((await state()).nodes.find((node: any) => node.id === latency.id).findings[0]).toEqual(finding);

  await navigation.getByRole('button', { name: 'Actions for Research architecture', exact: true }).click();
  await page.getByRole('button', { name: /Connect knowledge/ }).click();
  await page.getByRole('button', { name: 'Existing evidence', exact: true }).click();
  await page.getByLabel('Evidence to associate', { exact: true }).selectOption('finding:' + finding.id);
  await page.getByRole('button', { name: 'Add connection', exact: true }).click();
  await expect(page.locator('.associated-evidence-card')).toContainText('EXPERIMENT_IDENTITY');
  expect((await state()).evidenceLinks[0].findingId).toBe(finding.id);
  await navigation.getByRole('button', { name: 'Actions for Task scheduling', exact: true }).click();
  await page.getByRole('button', { name: /Archive branch/ }).click();
  await page.getByRole('button', { name: 'Archive branch', exact: true }).click();
  await expect(navigation.getByRole('button', { name: 'Retrieval latency', exact: true })).toHaveCount(0);
  await page.getByRole('button', { name: 'Manage research', exact: true }).click();
  await page.getByRole('button', { name: 'Restore branch', exact: true }).click();
  await expect(navigation.getByRole('button', { name: 'Retrieval latency', exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'All research' }).click();
  const canvas = page.getByLabel('Research tree canvas', { exact: true });
  const bounds = (await canvas.boundingBox())!;
  const beforeCamera = await page.locator('.graph-stage').getAttribute('style');
  await page.mouse.move(bounds.x + bounds.width * 0.6, bounds.y + bounds.height * 0.45);
  await page.mouse.wheel(0, -220);
  await expect.poll(() => page.locator('.graph-stage').getAttribute('style')).not.toBe(beforeCamera);
  const zoomedCamera = await page.locator('.graph-stage').getAttribute('style');
  await page.waitForResponse(response => response.url().endsWith('/api/state') && response.ok());
  await expect(page.locator('.graph-stage')).toHaveAttribute('style', zoomedCamera!);
  await page.getByRole('button', { name: 'Fit tree to view', exact: true }).click();
  await navigation.getByRole('button', { name: 'Retrieval latency', exact: true }).click();
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.locator('.workspace-list-select').filter({ hasText: original.name }).click();
  await expect(navigation.getByRole('button', { name: 'Retrieval latency', exact: true })).toHaveCount(0);
  await expect(page.getByText('What did this experiment establish?', { exact: true })).toHaveCount(0);
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.locator('.workspace-list-select').filter({ has: page.getByText('Research lab', { exact: true }) }).click();
  await expect(page.getByRole('heading', { name: 'Retrieval latency', exact: true })).toBeVisible();
  await expect(page.getByText('What did this experiment establish?', { exact: true })).toBeVisible();
  await page.reload();
  await expect(page.getByRole('button', { name: 'Switch workspace' })).toContainText('Research lab');
  await expect(page.getByRole('heading', { name: 'Retrieval latency', exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.getByRole('button', { name: 'Rename Research lab', exact: true }).click();
  await page.getByLabel('Workspace name', { exact: true }).fill('Research laboratory');
  await page.getByRole('button', { name: 'Save workspace name', exact: true }).click();
  await page.getByRole('button', { name: 'Archive Research laboratory', exact: true }).click();
  await page.getByLabel('Show archived workspaces', { exact: true }).check();
  await page.getByRole('button', { name: 'Restore Research laboratory', exact: true }).click();
  await page.getByRole('button', { name: 'Done', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Switch workspace' })).toContainText('Research laboratory');
  expect((await state()).jobs).toHaveLength(0);
  expect(errors).toEqual([]);
});

test('review organization, undo it, and restore an exported workspace through the browser', async ({ page, request }) => {
  test.setTimeout(90000);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Organization review', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const state = async () => (await request.get('/api/state', { headers })).json();
  const scheduling = await (await request.post('/api/nodes', { headers, data: { parentId: workspace.rootNodeId, title: 'Task scheduling', question: 'Compare scheduling policies.', runResearch: false } })).json();
  const architecture = await (await request.post('/api/nodes', { headers, data: { parentId: workspace.rootNodeId, title: 'Research architecture', question: 'Compare orchestration boundaries.', runResearch: false } })).json();
  await request.post('/api/nodes/' + scheduling.id + '/notes', { headers, data: { kind: 'decision', text: 'ORIGINAL_EVIDENCE: keep the scheduler configurable.' } });
  const before = await state();
  await page.goto('/');
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.locator('.workspace-list-select').filter({ hasText: 'Organization review' }).click();
  await page.getByRole('button', { name: 'Reorganize research', exact: true }).click();
  await page.getByLabel('Organization instructions', { exact: true }).fill('Group these under a common discipline and retain the evidence.');
  await page.getByRole('button', { name: 'Preview organization', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Proposed conceptual parents', exact: false })).toBeVisible({ timeout: 15000 });
  expect((await state()).nodes).toEqual(before.nodes);
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'v02-organization-review.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
  await page.getByRole('button', { name: 'Apply organization', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Organization applied', exact: true })).toBeVisible();
  const organized = await state();
  expect(organized.nodes.find((node: any) => node.id === scheduling.id).parentId).not.toBe(workspace.rootNodeId);
  expect(organized.nodes.find((node: any) => node.id === scheduling.id).findings).toEqual(before.nodes.find((node: any) => node.id === scheduling.id).findings);
  await page.getByRole('button', { name: 'Undo organization', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Preview organization', exact: true })).toBeVisible();
  expect((await state()).nodes.find((node: any) => node.id === scheduling.id).parentId).toBe(workspace.rootNodeId);
  expect((await state()).nodes.find((node: any) => node.id === architecture.id).parentId).toBe(workspace.rootNodeId);
  const exported = await (await request.get('/api/export', { headers })).json();
  expect(exported.formatVersion).toBe(2);
  await page.getByRole('button', { name: 'Restore backup', exact: true }).click();
  await page.getByLabel('Choose workspace backup', { exact: true }).setInputFiles({ name: 'organization-backup.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(exported)) });
  await page.getByRole('button', { name: 'Validate backup', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Backup validated', exact: true })).toBeVisible();
  await page.getByLabel('Restored workspace name', { exact: true }).fill('Restored laboratory');
  await page.getByRole('button', { name: 'Restore new workspace', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Switch workspace' })).toContainText('Restored laboratory');
  const restoredWorkspace = (await (await request.get('/api/workspaces')).json()).find((item: any) => item.name === 'Restored laboratory');
  expect(restoredWorkspace.id).not.toBe(workspace.id);
  const restored = await (await request.get('/api/state', { headers: { 'X-Atlas-Workspace': restoredWorkspace.id } })).json();
  const restoredScheduling = restored.nodes.find((node: any) => node.title === scheduling.title);
  expect(restoredScheduling.id).not.toBe(scheduling.id);
  expect(restoredScheduling.findings[0].text).toBe(before.nodes.find((node: any) => node.id === scheduling.id).findings[0].text);
  expect(restored.jobs).toHaveLength(0);
  await page.getByRole('navigation', { name: 'Research tree', exact: true }).getByRole('button', { name: scheduling.title, exact: true }).click();
  await page.getByRole('tab', { name: /^Evidence/ }).click();
  await expect(page.locator('.evidence-view')).toContainText('ORIGINAL_EVIDENCE');
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('button', { name: /Dark Dark canvas/ }).click();
  await page.getByRole('button', { name: 'Done', exact: true }).click();
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'v02-dark-evidence.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
  await page.setViewportSize({ width: 390, height: 844 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  await page.getByRole('button', { name: 'Open topic navigation', exact: true }).click();
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Your workspaces', exact: true })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'v02-mobile-workspaces.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
  expect(errors).toEqual([]);
});

test('collapse navigation, resize chat accessibly, and expand compact scope details', async ({ page, request }) => {
  test.setTimeout(90000);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Layout research', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const question = 'Which retrieval strategies improve a research assistant’s answers while preserving useful source context?';
  await request.post('/api/nodes', { headers, data: { parentId: workspace.rootNodeId, title: 'Retrieval strategies', question, runResearch: false } });
  await page.goto('/');
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.locator('.workspace-list-select').filter({ hasText: 'Layout research' }).click();
  await page.getByRole('navigation', { name: 'Research tree', exact: true }).getByRole('button', { name: 'Retrieval strategies', exact: true }).click();
  const header = page.getByRole('region', { name: 'Current research scope', exact: true });
  await expect(page.getByRole('heading', { name: 'Retrieval strategies', exact: true })).toBeVisible();
  expect((await header.boundingBox())!.height).toBeLessThan(90);
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'layout-default.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
  await expect(page.getByText(question, { exact: true })).toBeHidden();
  await page.getByRole('button', { name: 'Show research details', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Hide research details' })).toHaveAttribute('aria-expanded', 'true');
  await expect(page.getByText(question, { exact: true })).toBeVisible();
  expect(await page.locator('.topic-description').evaluate(element => parseFloat(getComputedStyle(element).fontSize))).toBeGreaterThanOrEqual(14);
  await page.getByRole('button', { name: 'Hide research details', exact: true }).click();

  const mainBefore = (await page.locator('.main-panel').boundingBox())!.width;
  await page.getByRole('button', { name: 'Collapse topic navigation', exact: true }).click();
  await expect(page.locator('.sidebar')).toBeHidden();
  expect((await page.locator('.main-panel').boundingBox())!.width).toBeGreaterThan(mainBefore + 200);
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'layout-navigation-collapsed.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
  await page.reload();
  await expect(page.getByRole('button', { name: 'Expand topic navigation', exact: true })).toBeVisible();
  await expect(page.locator('.sidebar')).toBeHidden();
  await expect(page.getByRole('heading', { name: 'Retrieval strategies', exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Expand topic navigation', exact: true }).click();
  await expect(page.locator('.sidebar')).toBeVisible();

  const divider = page.getByRole('separator', { name: 'Resize research chat', exact: true });
  await expect(divider).toHaveAttribute('aria-orientation', 'vertical');
  const start = Number(await divider.getAttribute('aria-valuenow'));
  const bounds = (await divider.boundingBox())!;
  await page.mouse.move(bounds.x + bounds.width / 2, bounds.y + bounds.height * 0.45);
  await page.mouse.down();
  await page.mouse.move(bounds.x - 150, bounds.y + bounds.height * 0.45, { steps: 8 });
  await page.mouse.up();
  await expect.poll(async () => Number(await divider.getAttribute('aria-valuenow'))).toBeGreaterThan(start + 140);
  const dragged = Number(await divider.getAttribute('aria-valuenow'));
  expect(Math.abs((await page.locator('.chat-wrapper').boundingBox())!.width - dragged)).toBeLessThan(2);
  await divider.focus();
  await page.keyboard.press('ArrowLeft');
  await expect(divider).toHaveAttribute('aria-valuenow', String(dragged + 20));
  await page.keyboard.press('Shift+ArrowRight');
  const preferred = dragged - 30;
  await expect(divider).toHaveAttribute('aria-valuenow', String(preferred));
  await page.reload();
  await expect(divider).toHaveAttribute('aria-valuenow', String(preferred));
  await divider.focus();
  await page.keyboard.press('End');
  const expanded = Number(await divider.getAttribute('aria-valuenow'));
  expect(expanded).toBe(Number(await divider.getAttribute('aria-valuemax')));
  await page.setViewportSize({ width: 1180, height: 900 });
  await expect(divider).toHaveAttribute('aria-valuemax', '544');
  await expect.poll(async () => Number(await divider.getAttribute('aria-valuenow'))).toBe(Number(await divider.getAttribute('aria-valuemax')));
  expect((await page.locator('.main-panel').boundingBox())!.width).toBeGreaterThanOrEqual(378);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  await page.setViewportSize({ width: 1536, height: 1000 });
  await expect(divider).toHaveAttribute('aria-valuenow', String(expanded));
  await divider.focus();
  await page.keyboard.press('Enter');
  await expect(divider).toHaveAttribute('aria-valuenow', '400');
  expect(errors).toEqual([]);
});

test('focus chat preserves its scope, draft, history, reading position, and mobile return path', async ({ page, request }) => {
  test.setTimeout(90000);
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.emulateMedia({ reducedMotion: 'reduce' });
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Focused reading', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const topic = await (await request.post('/api/nodes', { headers, data: { parentId: workspace.rootNodeId, title: 'Evidence quality', question: 'How should an assistant distinguish evidence from inference?', runResearch: false } })).json();
  for (let index = 0; index < 4; index++) {
    const content = `Reading note ${index + 1}. ` + 'Compare source coverage, uncertainty, reproducibility, and the difference between an observation and a proposed explanation. '.repeat(6);
    const response = await request.post(`/api/nodes/${topic.id}/messages`, { headers, data: { content } });
    expect(response.ok()).toBeTruthy();
  }
  await page.goto('/');
  await page.getByRole('button', { name: 'Switch workspace', exact: true }).click();
  await page.locator('.workspace-list-select').filter({ hasText: 'Focused reading' }).click();
  await page.getByRole('navigation', { name: 'Research tree', exact: true }).getByRole('button', { name: 'Evidence quality', exact: true }).click();
  await expect(page.locator('.chat-message')).toHaveCount(8);
  const composer = page.getByRole('textbox', { name: 'Ask about Evidence quality', exact: true });
  const draft = 'Keep this unfinished question while I change the layout.';
  await composer.fill(draft);
  const composerElement = await composer.elementHandle();
  const messages = page.locator('.chat-messages');
  await messages.evaluate(element => { element.scrollTop = 240; });
  const originalScroll = await messages.evaluate(element => element.scrollTop);
  expect(originalScroll).toBeGreaterThan(100);
  await page.getByRole('button', { name: 'Focus research chat', exact: true }).click();
  await expect(page.locator('.app-shell')).toHaveClass(/chat-focused/);
  await expect(page.locator('.main-panel')).toBeHidden();
  await expect(page.locator('.sidebar')).toBeHidden();
  await expect(composer).toHaveValue(draft);
  await expect(page.locator('.chat-message')).toHaveCount(8);
  expect(await composerElement!.evaluate(element => element === document.querySelector('#chat-input'))).toBeTruthy();
  await expect(page.locator('.scope-selector')).toContainText('Evidence quality');
  const focusBounds = (await page.locator('.chat-wrapper').boundingBox())!;
  expect(Math.abs(focusBounds.x)).toBeLessThan(1);
  expect(Math.abs(focusBounds.width - 1536)).toBeLessThan(1);
  if (process.env.ATLAS_SCREENSHOT_DIR) await page.screenshot({ path: resolve(process.env.ATLAS_SCREENSHOT_DIR, 'layout-focused-chat.png'), fullPage: false, animations: 'disabled', timeout: 30000 });
  await page.keyboard.press('Escape');
  await expect(page.locator('.app-shell')).not.toHaveClass(/chat-focused/);
  await expect(composer).toHaveValue(draft);
  await expect.poll(() => messages.evaluate(element => element.scrollTop)).toBeCloseTo(originalScroll, 0);
  expect(await composerElement!.evaluate(element => element === document.querySelector('#chat-input'))).toBeTruthy();

  await page.getByRole('button', { name: 'Focus research chat', exact: true }).click();
  await page.getByRole('button', { name: 'Exit chat focus', exact: true }).click();
  await expect(composer).toHaveValue(draft);
  await page.setViewportSize({ width: 390, height: 844 });
  await page.getByRole('button', { name: 'Open scoped chat', exact: true }).click();
  await expect(composer).toBeVisible();
  await page.getByRole('button', { name: 'Focus research chat', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Exit chat focus', exact: true })).toBeVisible();
  await expect(composer).toHaveValue(draft);
  await page.getByRole('button', { name: 'Exit chat focus', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Close chat', exact: true })).toBeVisible();
  await expect(composer).toHaveValue(draft);
  await page.getByRole('button', { name: 'Close chat', exact: true }).click();
  await page.getByRole('button', { name: 'Open topic navigation', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Switch workspace', exact: true })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
  expect(errors).toEqual([]);
});
