import { ApiError, currentWorkspaceId, request, workspaceHeaders } from './api';
import type { ContextProfile, TextAttachmentInput } from './contextApi';
import type { ChatMessage } from './types';

export type ConversationExecutionStatus = 'queued' | 'running' | 'completed' | 'failed' | 'stopped' | 'interrupted' | 'expired';
export interface ConversationExecution {
  id: string; conversationId: string; userMessageId: string; assistantMessageId?: string | null;
  status: ConversationExecutionStatus; attemptNumber: number; version?: number; createdAt: string; startedAt?: string | null;
  completedAt?: string | null; updatedAt: string; lastActivityAt?: string | null; activity?: string | null;
  partialContent: string; error?: string | null; failureStage?: string | null; providerResponseId?: string | null;
  usage?: { inputTokens?: number | null; outputTokens?: number | null; totalTokens?: number | null; [key: string]: unknown } | null;
}
export interface ConversationExecutionSnapshot { execution: ConversationExecution; user?: ChatMessage | null; assistant?: ChatMessage | null }
export interface ConversationExecutionReceipt extends ConversationExecutionSnapshot { user: ChatMessage }
export interface ConversationExecutionRequest { content: string; includeRelated: boolean; requestId: string; contextProfile?: ContextProfile; attachments?: TextAttachmentInput[]; unified: boolean }
export const isExecutionActive = (execution: ConversationExecution) => execution.status === 'queued' || execution.status === 'running';

export const conversationExecutionsApi = {
  list: (conversationId: string, signal?: AbortSignal) => request<ConversationExecution[]>(`/conversations/${conversationId}/executions`, { signal }),
  read: (conversationId: string, executionId: string, signal?: AbortSignal) => request<ConversationExecutionSnapshot>(`/conversations/${conversationId}/executions/${executionId}`, { signal }),
  start: (conversationId: string, body: ConversationExecutionRequest, workspaceId = currentWorkspaceId()) => request<ConversationExecutionReceipt>(`/conversations/${conversationId}/executions`, { method: 'POST', body: JSON.stringify(body) }, workspaceId),
  retry: (conversationId: string, userMessageId: string, requestId: string) => request<ConversationExecutionReceipt>(`/conversations/${conversationId}/messages/${userMessageId}/retry`, { method: 'POST', body: JSON.stringify({ requestId }) }),
  stop: (conversationId: string, executionId: string) => request<ConversationExecution>(`/conversations/${conversationId}/executions/${executionId}/stop`, { method: 'POST', body: '{}' }),
};

// Fetch preserves workspace authorization headers; native EventSource cannot set them.
// Each event is a complete durable snapshot, so reconnecting never duplicates deltas.
export async function watchConversationExecution(conversationId: string, executionId: string, signal: AbortSignal, onSnapshot: (snapshot: ConversationExecutionSnapshot) => void) {
  const workspaceId = currentWorkspaceId();
  const response = await fetch(`/api/conversations/${conversationId}/executions/${executionId}/events`, {
    headers: { Accept: 'text/event-stream', ...workspaceHeaders(workspaceId) }, signal, cache: 'no-store',
  });
  if (!response.ok) {
    const problem = await response.json().catch(() => null) as { detail?: string; title?: string } | null;
    throw new ApiError(problem?.detail || problem?.title || `Live updates are unavailable (${response.status}).`, response.status);
  }
  if (!response.body) throw new Error('The connection did not provide live updates.');
  const reader = response.body.getReader(), decoder = new TextDecoder();
  let buffer = '', data: string[] = [], event = '';
  function line(value: string) {
    if (value === '') {
      if (data.length && (!event || event === 'snapshot')) onSnapshot(JSON.parse(data.join('\n')) as ConversationExecutionSnapshot);
      data = []; event = ''; return;
    }
    if (value.startsWith('data:')) data.push(value.slice(5).replace(/^ /, ''));
    else if (value.startsWith('event:')) event = value.slice(6).trim();
  }
  try {
    while (!signal.aborted) {
      const chunk = await reader.read();
      buffer += decoder.decode(chunk.value, { stream: !chunk.done });
      let end: number;
      while ((end = buffer.indexOf('\n')) >= 0) { line(buffer.slice(0, end).replace(/\r$/, '')); buffer = buffer.slice(end + 1); }
      if (chunk.done) { if (buffer) line(buffer.replace(/\r$/, '')); line(''); return; }
    }
  } finally { await reader.cancel().catch(() => {}); reader.releaseLock(); }
}
