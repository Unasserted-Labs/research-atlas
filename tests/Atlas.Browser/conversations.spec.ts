import { browseTopic, showMapChat } from './navigation';
import { test, expect } from '@playwright/test';
import type { APIRequestContext, Page } from '@playwright/test';
import { readFileSync, mkdirSync } from 'node:fs';
import { resolve } from 'node:path';

test.use({ timezoneId: 'America/Phoenix' });

async function sendAndAwaitSavedReply(page: Page, request: APIRequestContext, workspaceId: string, prompt: string, button = 'Send message') {
  if (button === 'Send message') {
    // Typing creates the empty draft chat asynchronously. Wait until that identity
    // is selected and its initial history is ready before pressing Send.
    await expect(page.locator('.conversation-link[aria-current="page"]')).toHaveCount(1);
    await expect(page.locator('#chat-input')).toBeEnabled();
    await expect(page.locator('.chat-loading')).toHaveCount(0);
  }
  const send = page.getByRole('button', { name: button, exact: true });
  await expect(send).toBeEnabled();
  const accepted = page.waitForResponse(response => response.request().method() === 'POST'
    && /^\/api\/conversations\/[^/]+\/executions$/.test(new URL(response.url()).pathname), { timeout: 10000 });
  await send.click();
  const response = await accepted;
  expect(response.ok(), `Conversation submission: ${await response.text()}`).toBeTruthy();
  const receipt = await response.json();
  expect(receipt.user.content).toBe(prompt);
  expect(receipt.execution.conversationId).toBeTruthy();
  const path = `/api/conversations/${receipt.execution.conversationId}/executions/${receipt.execution.id}`;
  let saved = receipt, readFailure = '';
  await expect.poll(async () => {
    const current = await request.get(path, { headers: { 'X-Atlas-Workspace': workspaceId } });
    if (!current.ok()) { readFailure = `Execution lookup returned ${current.status()}: ${await current.text()}`; return 'readFailed'; }
    saved = await current.json();
    return saved.execution.status;
  }, { timeout: 20000, message: 'The accepted response must reach a saved terminal state.' })
    .toMatch(/^(completed|failed|stopped|interrupted|expired|readFailed)$/);
  expect(readFailure).toBe('');
  expect(saved.execution.status, `Response failed at ${saved.execution.failureStage || 'unknown stage'}: ${saved.execution.error || 'no error reported'}`).toBe('completed');
  expect(saved.assistant?.id).toBeTruthy();
  const rendered = button === 'Send question' ? page.locator('.proposal-discussion .chat-message.assistant')
    : page.locator(`.chat-message.assistant[data-message-id="${saved.assistant.id}"]`);
  await expect(rendered, 'Render the completed saved response.').toBeVisible();
}

test('keep independent Ask chats scoped, editable, copyable, and portable while browsing knowledge', async ({ page, request, context }) => {
  test.setTimeout(90000);
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces', {data:{name:'Independent learning conversations',seedExample:false}})).json();
  const headers = {'X-Atlas-Workspace':workspace.id};
  const topic = await (await request.post('/api/nodes',{headers,data:{parentId:workspace.rootNodeId,title:'Source evaluation',question:'How can an assistant assess source quality?',runResearch:false}})).json();
  await page.addInitScript(id => localStorage.setItem('atlas.workspace', id), workspace.id);
  await page.goto('/research');
  await expect(page.getByRole('group', { name: 'Conversation mode' })).toHaveCount(0);
  await expect(page.locator('.main-panel')).toBeHidden();
  await expect(page.getByRole('heading',{name:'What are you trying to figure out?',exact:true})).toBeVisible();
  await expect.poll(async () => (await (await request.get('/api/conversations',{headers})).json()).length).toBe(0);
  const prompt = 'Explain the saved knowledge about source evaluation before suggesting any work.';
  await page.getByRole('textbox',{name:`Ask about ${workspace.name}`,exact:true}).fill(prompt);
  await sendAndAwaitSavedReply(page, request, workspace.id, prompt);
  await expect(page.locator('.chat-message.assistant')).toHaveCount(1);
  const chats = await (await request.get('/api/conversations',{headers})).json();
  expect(chats).toHaveLength(1); expect(chats[0].mode).toBe('ask');
  const afterAsk = await (await request.get('/api/state',{headers})).json();
  expect(afterAsk.jobs).toHaveLength(0); expect(afterAsk.proposals).toHaveLength(0);
  const draft = 'Preserve this question while I explore the knowledge map.';
  await page.locator('#chat-input').fill(draft);
  await page.getByRole('button',{name:'Map',exact:true}).click();
  await browseTopic(page, topic.title);
  await showMapChat(page);
  await expect(page.locator('.scope-selector')).toContainText('Entire workspace');
  await expect(page.locator('#chat-input')).toHaveValue(draft);
  await page.getByRole('button',{name:'Focus research chat',exact:true}).click();
  await expect(page.locator('#chat-input')).toHaveValue(draft);
  await page.keyboard.press('Escape');
  await expect(page.locator('#chat-input')).toHaveValue(draft);
  await page.getByRole('button',{name:'Chat',exact:true}).click();
  const settings = page.getByRole('button',{name:'Chat details',exact:true});
  await settings.click();
  await page.getByLabel('Chat title', {exact:true}).fill('Learning about source quality');
  await page.getByRole('checkbox',{name:/Entire workspace/}).uncheck();
  await page.getByRole('checkbox',{name:/Source evaluation Includes/}).check();
  await page.getByRole('button',{name:'Save chat',exact:true}).click();
  await expect(page.locator('.scope-selector')).toContainText(topic.title);
  await expect(page.locator('#chat-input')).toHaveValue(draft);
  await page.getByRole('button',{name:'New chat',exact:true}).click();
  await expect(page.locator('.chat-message')).toHaveCount(0);
  await expect(page.getByRole('group', { name: 'Conversation mode' })).toHaveCount(0);
  expect((await (await request.get('/api/conversations',{headers})).json())).toHaveLength(1);
  await page.locator('#chat-input').fill('Explain uncertainty in research evidence.');
  await sendAndAwaitSavedReply(page, request, workspace.id, 'Explain uncertainty in research evidence.');
  await expect(page.locator('.chat-message.assistant')).toHaveCount(1);
  await expect.poll(async () => (await (await request.get('/api/conversations',{headers})).json()).length).toBe(2);
  await page.getByRole('button',{name:'Open chat: Learning about source quality',exact:true}).click();
  await expect(page.locator('.chat-message.user')).toContainText(prompt);
  await expect(page.locator('.scope-selector')).toContainText(topic.title);
  await context.grantPermissions(['clipboard-read','clipboard-write']);
  await page.locator('.chat-message.user').getByRole('button',{name:'Copy message',exact:true}).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toContain(prompt);
  await page.getByRole('button',{name:'Conversation actions',exact:true}).click();
  await page.getByRole('button',{name:'Copy whole chat',exact:true}).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toContain('# Learning about source quality');
  await page.getByRole('button',{name:'Conversation actions',exact:true}).click();
  const downloadPromise = page.waitForEvent('download');
  await page.getByRole('button',{name:'Export JSON',exact:true}).click();
  const download = await downloadPromise;
  const exported = JSON.parse(readFileSync((await download.path())!, 'utf8'));
  expect(exported.conversation.id).toBe(chats[0].id);
  expect(exported.messages.some((message:any) => message.content === prompt)).toBeTruthy();
  await page.reload();
  await expect(page.locator('.chat-message.user')).toContainText(prompt);
  await expect(page.locator('.scope-selector')).toContainText(topic.title);
  if (process.env.ATLAS_SCREENSHOT_DIR) { mkdirSync(process.env.ATLAS_SCREENSHOT_DIR,{recursive:true}); await page.screenshot({path:resolve(process.env.ATLAS_SCREENSHOT_DIR,'v04-primary-chat.png'),animations:'disabled',timeout:30000}); }
  expect(errors).toEqual([]);
});

test('inspect persisted approval references and discuss a proposal in Ask mode without starting research', async ({ page, request }) => {
  test.setTimeout(90000);
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  const workspace = await (await request.post('/api/workspaces',{data:{name:'Informed approval decisions',seedExample:false}})).json();
  const headers = {'X-Atlas-Workspace':workspace.id};
  const original = await (await request.post('/api/conversations',{headers,data:{mode:'research'}})).json();
  await request.post(`/api/conversations/${original.id}/messages`,{headers,data:{content:'Research citation provenance for a literature review assistant.'}});
  const proposal = (await (await request.get('/api/state',{headers})).json()).proposals[0];
  await page.addInitScript(id => localStorage.setItem('atlas.workspace',id), workspace.id);
  await page.goto('/research');
  await page.locator('#chat-input').fill('What needs approval?');
  await sendAndAwaitSavedReply(page, request, workspace.id, 'What needs approval?');
  await expect(page.locator('.chat-message.assistant')).toHaveCount(1);
  const approvalReference = page.locator('.chat-message.assistant').last().getByRole('button',{name:new RegExp(proposal.title)});
  await expect(approvalReference).toBeVisible();
  await approvalReference.click();
  const inspector = page.getByRole('dialog');
  await expect(inspector).toContainText('Awaiting review · just now');
  await expect(inspector.locator('.review-age')).toHaveAttribute('title',/Waiting for review since/);
  await expect(inspector).toContainText('What researching it could produce');
  await inspector.getByRole('tab',{name:'Discuss before deciding',exact:true}).click();
  await inspector.getByRole('textbox',{name:'Ask about this proposal',exact:true}).fill('Explain why this concept is relevant and what accepting it would authorize.');
  await sendAndAwaitSavedReply(page, request, workspace.id, 'Explain why this concept is relevant and what accepting it would authorize.', 'Send question');
  await expect(inspector.locator('.chat-message.assistant')).toHaveCount(1);
  let current = await (await request.get('/api/state',{headers})).json();
  expect(current.jobs).toHaveLength(0); expect(current.proposals).toHaveLength(1); expect(current.proposals[0].status).toBe('pending');
  let chats = await (await request.get('/api/conversations',{headers})).json();
  const discussion = chats.find((chat:any) => chat.proposalId === proposal.id);
  expect(discussion.mode).toBe('ask');
  await inspector.getByRole('button',{name:'Done',exact:true}).click();
  await approvalReference.click();
  await inspector.getByRole('tab',{name:'Discuss before deciding',exact:true}).click();
  await expect(inspector.locator('.chat-message.assistant')).toHaveCount(1);
  chats = await (await request.get('/api/conversations',{headers})).json();
  expect(chats.filter((chat:any) => chat.proposalId === proposal.id)).toHaveLength(1);
  await inspector.getByRole('tab',{name:'Review proposal',exact:true}).click();
  await inspector.getByRole('button',{name:'Save for later',exact:true}).click();
  await expect.poll(async () => (await (await request.get('/api/state',{headers})).json()).proposals[0].status).toBe('deferred');
  await inspector.getByRole('button',{name:'Return to review',exact:true}).click();
  await expect.poll(async () => (await (await request.get('/api/state',{headers})).json()).proposals[0].status).toBe('pending');
  current = await (await request.get('/api/state',{headers})).json();
  expect(Date.parse(current.proposals[0].reviewRequestedAt)).toBeGreaterThanOrEqual(Date.parse(proposal.createdAt));
  if (process.env.ATLAS_SCREENSHOT_DIR) { mkdirSync(process.env.ATLAS_SCREENSHOT_DIR,{recursive:true}); await page.screenshot({path:resolve(process.env.ATLAS_SCREENSHOT_DIR,'v04-proposal-inspector.png'),animations:'disabled',timeout:30000}); }
  await inspector.getByRole('button',{name:'Done',exact:true}).click();
  await page.getByRole('button',{name:'Conversation actions',exact:true}).click();
  const downloadPromise = page.waitForEvent('download');
  await page.getByRole('button',{name:'Export Markdown',exact:true}).click();
  const exported = readFileSync((await (await downloadPromise).path())!, 'utf8');
  expect(exported).toContain(proposal.id); expect(exported).toContain(proposal.title);
  expect(errors).toEqual([]);
});
