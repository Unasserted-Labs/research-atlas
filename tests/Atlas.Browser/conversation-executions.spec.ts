import { expect, test } from '@playwright/test';
import type { APIRequestContext, Page } from '@playwright/test';

// These fixtures exercise the browser's lifecycle and observation connection. The
// backend suite separately checks real worker persistence and provider streaming.
async function executionFixture(page: Page, request: APIRequestContext, name: string) {
  const workspace = await (await request.post('/api/workspaces', { data: { name, seedExample: false } })).json();
  const headers = { 'X-Atlas-Workspace': workspace.id };
  const conversation = await (await request.post('/api/conversations', { headers, data: { title: name, mode: 'ask' } })).json();
  await page.addInitScript(({ workspaceId, conversationId }) => {
    localStorage.setItem('atlas.workspace', workspaceId);
    localStorage.setItem(`atlas.conversation.${workspaceId}`, conversationId);
  }, { workspaceId: workspace.id, conversationId: conversation.id });
  const messages: any[] = [], executions: any[] = [], submissions: any[] = [], retries: any[] = [], stops: string[] = [], subscriptions: string[] = [];
  let disconnect = false;
  const requestReceipts = new Map<string, any>();
  const latest = () => executions.at(-1);
  const receipt = (execution: any) => ({ execution, user: messages.find(message => message.id === execution.userMessageId), assistant: messages.find(message => message.id === execution.assistantMessageId) || null });
  const change = (values: Record<string, unknown>) => { Object.assign(latest(), values, { updatedAt: new Date().toISOString() }); };
  function attempt(user: any) {
    const now = new Date().toISOString();
    const execution = { id: crypto.randomUUID(), conversationId: conversation.id, userMessageId: user.id, assistantMessageId: null,
      attemptNumber: executions.filter(item => item.userMessageId === user.id).length + 1, status: 'running', createdAt: now, startedAt: now,
      completedAt: null, updatedAt: now, lastActivityAt: now, activity: 'Waiting for the model', partialContent: '', error: null, failureStage: null, providerResponseId: 'fixture-response', usage: null };
    user.responseStatus = 'pending'; executions.push(execution); return execution;
  }
  function complete(content: string) {
    const now = new Date().toISOString(), execution = latest(), user = messages.find(message => message.id === execution.userMessageId);
    const assistant = { id: crypto.randomUUID(), conversationId: conversation.id, nodeId: workspace.rootNodeId, role: 'assistant', content, createdAt: now, citations: [], scopeNodeIds: [workspace.rootNodeId], replyToMessageId: user.id };
    user.responseStatus = 'completed'; messages.push(assistant);
    change({ status: 'completed', completedAt: now, assistantMessageId: assistant.id, activity: 'Completed', usage: { inputTokens: 20, outputTokens: 30, totalTokens: 50 } });
  }
  await page.route(`**/api/conversations/${conversation.id}/messages`, route => route.fulfill({ json: messages }));
  await page.route(`**/api/conversations/${conversation.id}/executions**`, async route => {
    const url = new URL(route.request().url()), method = route.request().method();
    if (url.pathname.endsWith('/events')) {
      subscriptions.push(route.request().headers()['x-atlas-workspace']);
      if (disconnect) return route.abort('connectionreset');
      const executionId = url.pathname.split('/').at(-2), execution = executions.find(item => item.id === executionId);
      return route.fulfill({ contentType: 'text/event-stream', body: `: keepalive\r\n\r\nevent: snapshot\r\ndata: ${JSON.stringify(receipt(execution))}\r\n\r\n` });
    }
    if (url.pathname.endsWith('/stop')) {
      const executionId = url.pathname.split('/').at(-2), execution = executions.find(item => item.id === executionId);
      stops.push(executionId!); Object.assign(execution, { status: 'stopped', completedAt: new Date().toISOString(), updatedAt: new Date().toISOString(), activity: 'Stopped' });
      return route.fulfill({ json: execution });
    }
    if (method === 'POST') {
      const body = route.request().postDataJSON(); submissions.push(body);
      const existing = requestReceipts.get(body.requestId); if (existing) return route.fulfill({ status: 202, json: existing });
      const user = { id: crypto.randomUUID(), conversationId: conversation.id, nodeId: workspace.rootNodeId, role: 'user', content: body.content, createdAt: new Date().toISOString(), citations: [], scopeNodeIds: [workspace.rootNodeId], responseStatus: 'pending', clientRequestId: body.requestId };
      messages.push(user); const result = receipt(attempt(user)); requestReceipts.set(body.requestId, result);
      return route.fulfill({ status: 202, json: result });
    }
    if (url.pathname.endsWith('/executions')) return route.fulfill({ json: executions });
    return route.fulfill({ json: receipt(latest()) });
  });
  await page.route(`**/api/conversations/${conversation.id}/messages/*/retry`, async route => {
    const body = route.request().postDataJSON(), userMessageId = new URL(route.request().url()).pathname.split('/').at(-2);
    retries.push({ ...body, userMessageId });
    const existing = requestReceipts.get(body.requestId); if (existing) return route.fulfill({ status: 202, json: existing });
    const result = receipt(attempt(messages.find(message => message.id === userMessageId))); requestReceipts.set(body.requestId, result);
    await route.fulfill({ status: 202, json: result });
  });
  await page.goto('/research');
  await expect(page.locator('#chat-input')).toBeEnabled();
  return { workspace, conversation, messages, executions, submissions, retries, stops, subscriptions, latest, change, complete, disconnect: (value: boolean) => { disconnect = value; } };
}

test('observe a long response, stream readable drafts, and reattach after leaving or reloading the chat', async ({ page, request }) => {
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const fixture = await executionFixture(page, request, 'A long research conversation');
  await page.locator('#chat-input').fill('Compare approaches to believable structural fracture.');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toBeVisible();
  expect(fixture.submissions).toHaveLength(1);
  await expect(page.locator('#chat-input')).toHaveValue('');
  const fourMinutesAgo = new Date(Date.now() - 240_000).toISOString();
  fixture.change({ createdAt: fourMinutesAgo, startedAt: fourMinutesAgo, lastActivityAt: fourMinutesAgo });
  await expect(page.getByLabel('Elapsed time')).toContainText('4m');
  await expect(page.getByLabel('Response in progress')).toContainText('You can keep waiting or stop the response.');
  await expect(page.getByRole('button', { name: 'Retry response', exact: true })).toHaveCount(0);
  fixture.change({ activity: 'Writing the answer', lastActivityAt: new Date().toISOString(), partialContent: 'A **bond graph** can represent a connected structure.' });
  await expect(page.getByLabel('Draft response')).toContainText('A bond graph can represent a connected structure.');
  await expect(page.locator('.chat-message.assistant')).toHaveCount(0);
  await page.getByRole('button', { name: 'New chat', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toHaveCount(0);
  await page.getByRole('button', { name: `Open chat: ${fixture.conversation.title}`, exact: true }).click();
  await expect(page.getByLabel('Draft response')).toContainText('bond graph');
  await page.reload();
  await expect(page.getByLabel('Draft response')).toContainText('bond graph');
  await expect(page.locator('.chat-message.user')).toHaveCount(1);
  expect(fixture.submissions).toHaveLength(1); expect(fixture.stops).toHaveLength(0);
  fixture.complete('A bond graph is one useful approach; compare it with prefractured rigid clusters.');
  await expect(page.locator('.chat-message.assistant')).toContainText('prefractured rigid clusters');
  await expect(page.getByLabel('Response in progress')).toHaveCount(0);
  await expect(page.locator('#chat-input')).toBeEnabled();
  expect(fixture.subscriptions.every(id => id === fixture.workspace.id)).toBe(true);
  expect(errors).toEqual([]);
});

test('retry the saved question, stop explicitly, and regenerate while preserving earlier attempts and answers', async ({ page, request }) => {
  const fixture = await executionFixture(page, request, 'Recoverable conversation attempts');
  await page.locator('#chat-input').fill('How do forces propagate through structural bonds?');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toBeVisible();
  fixture.change({ status: 'failed', completedAt: new Date().toISOString(), partialContent: 'This is an incomplete draft.', error: 'The provider disconnected before completing the response.', failureStage: 'providerStream' });
  await expect(page.getByRole('button', { name: 'Retry response', exact: true })).toBeVisible();
  await page.reload();
  await expect(page.getByText('The provider disconnected before completing the response.').first()).toBeVisible();
  await page.getByText('Response details', { exact: true }).click();
  await page.getByText('Saved draft · incomplete and unverified', { exact: true }).click();
  await expect(page.locator('.execution-saved-partial')).toContainText('This is an incomplete draft.');
  await page.getByRole('button', { name: 'Retry response', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toBeVisible();
  await expect(page.locator('.chat-message.user')).toHaveCount(1);
  expect(fixture.retries).toHaveLength(1); expect(fixture.retries[0].userMessageId).toBe(fixture.messages[0].id);
  await page.getByRole('button', { name: 'Stop response', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Retry response', exact: true })).toBeVisible();
  expect(fixture.stops).toHaveLength(1); expect(fixture.executions.map(item => item.status)).toEqual(['failed', 'stopped']);
  await page.getByRole('button', { name: 'Retry response', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toBeVisible();
  fixture.complete('A first complete answer about transmitting forces.');
  fixture.messages.at(-1).researchAction = { kind: 'startResearch', scopeNodeId: fixture.workspace.rootNodeId, objective: 'Investigate a suggested follow-up', status: 'pending' };
  await expect(page.locator('.chat-message.assistant')).toHaveCount(1);
  await page.locator('.chat-message.assistant').getByLabel('Message actions', { exact: true }).click();
  await page.getByRole('button', { name: 'Regenerate response', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toBeVisible();
  await expect(page.locator('.chat-message.assistant')).toContainText('A first complete answer');
  fixture.complete('An alternative complete answer about transmitting forces.');
  await expect(page.locator('.chat-message.assistant')).toHaveCount(2);
  await expect(page.locator('.chat-message.user')).toHaveCount(1);
  expect(fixture.submissions).toHaveLength(1); expect(fixture.retries).toHaveLength(3);
  expect(fixture.executions.map(item => item.attemptNumber)).toEqual([1, 2, 3, 4]);
});

test('a broken observation connection reconnects without starting another response', async ({ page, request }) => {
  const fixture = await executionFixture(page, request, 'Reconnect without repeating work');
  await page.locator('#chat-input').fill('Explain why a slow response can still be useful.');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toBeVisible();
  fixture.disconnect(true);
  await expect(page.getByLabel('Response in progress')).toContainText('Reconnecting to live updates.');
  expect(fixture.submissions).toHaveLength(1); expect(fixture.retries).toHaveLength(0);
  await expect(page.getByRole('button', { name: 'Stop response', exact: true })).toBeEnabled();
  fixture.disconnect(false); fixture.complete('The completed response arrived after reconnecting.');
  await expect(page.locator('.chat-message.assistant')).toContainText('after reconnecting');
  expect(fixture.submissions).toHaveLength(1); expect(fixture.stops).toHaveLength(0);
});

test('hydrate a completed attempt atomically when transcript and execution reads straddle completion', async ({ page, request }) => {
  const fixture = await executionFixture(page, request, 'Completion across parallel reads');
  await page.locator('#chat-input').fill('Preserve the final response when the history request is older than the status request.');
  await page.getByRole('button', { name: 'Send message', exact: true }).click();
  await expect(page.getByLabel('Response in progress')).toBeVisible();
  fixture.disconnect(true);
  fixture.complete('The final answer must arrive with the completed status.');

  // Keep returning the history from immediately before the final commit while
  // the list already reports completion. Only the atomic snapshot has both.
  await page.route(`**/api/conversations/${fixture.conversation.id}/messages`, route => route.fulfill({ json: fixture.messages.filter(message => message.role === 'user') }));
  let releaseSnapshot!: () => void;
  const gate = new Promise<void>(resolve => { releaseSnapshot = resolve; });
  let snapshotReads = 0;
  await page.route(`**/api/conversations/${fixture.conversation.id}/executions/${fixture.latest().id}`, async route => {
    snapshotReads++;
    await gate;
    await route.fulfill({ json: { execution: fixture.latest(), user: fixture.messages[0], assistant: fixture.messages.at(-1) } });
  });
  try {
    await page.reload();
    await expect.poll(() => snapshotReads).toBeGreaterThan(0);
    await expect(page.locator('.chat-message.assistant')).toHaveCount(0);
    await expect(page.locator('#chat-input')).toBeDisabled();
    releaseSnapshot();
    await expect(page.locator('.chat-message.assistant')).toContainText('The final answer must arrive with the completed status.');
    await expect(page.locator('#chat-input')).toBeEnabled();
    await expect(page.locator('.chat-message.user')).toHaveCount(1);
    expect(fixture.submissions).toHaveLength(1); expect(fixture.retries).toHaveLength(0);
  } finally { releaseSnapshot(); }
});
