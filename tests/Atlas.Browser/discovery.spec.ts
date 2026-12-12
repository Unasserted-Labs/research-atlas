import { test, expect } from '@playwright/test';

test('explore an idea in chat, keep the draft, save evidence, and explicitly investigate from a side discussion', async ({ page, request }) => {
  test.setTimeout(120000);
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Conversational source discovery', seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const state = async () => (await request.get('/api/state', { headers })).json();
  const campaigns = async () => (await request.get('/api/campaigns', { headers })).json();
  await page.addInitScript(id => localStorage.setItem('atlas.workspace', id), workspace.id);
  await page.goto('/research');
  await page.locator('#chat-input').fill('How can we preserve citation identity when organizing a research archive?');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  const answer = page.locator('.chat-message.assistant').first();
  await expect(answer.locator('.discovery-concept-reference')).toHaveCount(2);
  await expect(answer.locator('.discovery-source-references')).toHaveCount(0);
  expect((await state()).nodes).toHaveLength(1); expect((await state()).proposals).toHaveLength(0); expect(await campaigns()).toHaveLength(0);

  await answer.getByRole('button', { name: 'Stable source identifiers', exact: true }).click();
  const concept = answer.locator('.discovery-concept-card');
  await expect(concept).toContainText('General explanation');
  await expect(concept.getByRole('button', { name: 'Compare', exact: true })).toBeVisible();
  const draft = 'Keep this unfinished question while I explore the idea.';
  await page.locator('#chat-input').fill(draft);
  await concept.getByRole('button', { name: 'Explain', exact: true }).click();
  await expect(page.locator('.chat-message.assistant')).toHaveCount(2);
  await expect(page.getByLabel('Response in progress')).toHaveCount(0);
  await expect(page.locator('#chat-input')).toHaveValue(draft);
  expect((await state()).nodes).toHaveLength(1); expect(await campaigns()).toHaveLength(0);

  await concept.getByText('Keep this idea or investigate further', { exact: true }).click();
  await concept.getByRole('button', { name: 'Save finding', exact: true }).click();
  await expect(concept).toContainText('Saved as a finding.');
  const saved = await state(); expect(saved.nodes).toHaveLength(1);
  const findings = saved.nodes.flatMap((node: any) => node.findings); expect(findings).toHaveLength(1);
  expect(findings[0].confidence).toBe('low'); expect(await campaigns()).toHaveLength(0);
  const original = (await (await request.get('/api/conversations', { headers })).json())[0];
  const messages = await (await request.get(`/api/conversations/${original.id}/messages`, { headers })).json();
  const discovered = messages.find((message: any) => message.role === 'assistant');
  const conceptId = discovered.discovery.concepts[0].id;
  const repeated = await request.post(`/api/conversations/${original.id}/messages/${discovered.id}/discoveries/${conceptId}/save`, { headers, data: {} });
  expect(repeated.ok()).toBeTruthy(); expect((await repeated.json()).reused).toBe(true);
  expect((await state()).nodes.flatMap((node: any) => node.findings)).toHaveLength(1);

  await concept.getByRole('button', { name: 'Side discussion', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Back to parent chat', exact: true })).toBeVisible();
  await expect(page.locator('.discovery-concept-reference').first()).toBeVisible();
  const sideAnswer = page.locator('.chat-message.assistant').first();
  await sideAnswer.getByRole('button', { name: 'Stable source identifiers', exact: true }).click();
  await sideAnswer.getByText('Keep this idea or investigate further', { exact: true }).click();
  await expect(sideAnswer).toContainText('Saved as a finding.');
  await sideAnswer.getByRole('button', { name: 'Investigate this idea', exact: true }).click();
  await expect(sideAnswer).toContainText('Investigation started.');
  await expect.poll(async () => (await campaigns()).length).toBe(1);
  expect((await state()).nodes).toHaveLength(2);
  await page.reload();
  await expect(page.getByRole('button', { name: 'Back to parent chat', exact: true })).toBeVisible();
  await page.locator('.chat-message.assistant').first().getByRole('button', { name: 'Stable source identifiers', exact: true }).click();
  await page.locator('.chat-message.assistant').first().getByText('Keep this idea or investigate further', { exact: true }).click();
  await expect(page.locator('.chat-message.assistant').first()).toContainText('Investigation started.');
  expect(await campaigns()).toHaveLength(1);
  expect(errors).toEqual([]);
});

test('inspect and copy conversation source provenance from a recorded response without exposing unsafe links', async ({ page, request }) => {
  // Rendering fixture only: this does not claim that the demo provider performed a live search.
  const workspace = await (await request.post('/api/workspaces', { data: { name: 'Recorded discovery source rendering', seedExample: false } })).json();
  await page.addInitScript(id => {
    localStorage.setItem('atlas.workspace', id);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText: async (text: string) => { (window as any).copiedDiscovery = text; } } });
  }, workspace.id);
  await page.route('**/api/conversations/*/messages', async route => {
    if (route.request().method() !== 'GET') return route.continue();
    const response = await route.fetch(); const result = await response.json();
    const assistant = result.find((message: any) => message.role === 'assistant');
    if (!assistant) return route.fulfill({ response, json: result });
    assistant.discovery = {
      originConversationId: assistant.conversationId, originMessageId: assistant.id, answerKind: 'webSupported',
      concepts: [], notices: ['Recorded response used to test source presentation.'], sources: [
        { id: 'recorded-prov', title: 'W3C PROV overview', url: 'https://www.w3.org/TR/prov-overview/', excerpt: 'Recorded citation fixture for inspecting a provenance reference.', retrievedAt: '2026-01-01T12:00:00Z', provenance: 'webSearch' },
        { id: 'unsafe-fixture', title: 'Unsafe source fixture', url: 'javascript:alert(1)', excerpt: '', retrievedAt: '2026-01-01T12:00:00Z', provenance: 'webSearch' },
      ],
    };
    await route.fulfill({ response, json: result });
  });
  await page.goto('/research');
  await page.locator('#chat-input').fill('Explain provenance for a research archive.');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  const answer = page.locator('.chat-message.assistant').last();
  await expect(answer.locator('.discovery-source-references button')).toHaveCount(1);
  await answer.getByRole('button', { name: /W3C PROV overview/ }).click();
  await expect(page.getByRole('dialog')).toContainText('Returned by web search');
  await expect(page.getByRole('dialog').getByRole('link')).toHaveAttribute('href', 'https://www.w3.org/TR/prov-overview/');
  await expect(page.getByRole('dialog')).toContainText('Recorded citation fixture');
  await page.getByRole('button', { name: 'Done', exact: true }).click();
  await answer.getByRole('button', { name: 'Copy message', exact: true }).click();
  const copied = await page.evaluate(() => (window as any).copiedDiscovery);
  expect(copied).toContain('https://www.w3.org/TR/prov-overview/'); expect(copied).toContain('returned by web search');
  expect(copied).not.toContain('javascript:');
});
