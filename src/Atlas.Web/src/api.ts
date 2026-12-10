import type { AppState, ChatMessage, DecisionResponse, ResearchActivity, ResearchJob, ResearchNode, Scope, Workspace } from './types';

export class ApiError extends Error {
  constructor(message: string, public status: number) { super(message); this.name = 'ApiError'; }
}
let activeWorkspaceId: string | null = null;
export function activateWorkspace(id: string | null) { activeWorkspaceId = id; }
export function currentWorkspaceId() { return activeWorkspaceId; }
export function workspaceHeaders(workspaceId = activeWorkspaceId): Record<string, string> { return workspaceId ? { 'X-Atlas-Workspace': workspaceId } : {}; }
export async function request<T>(path: string, init: RequestInit = {}, workspaceId: string | null = activeWorkspaceId): Promise<T> {
  const global = /^\/(?:workspaces(?:\/|$)|provider(?:\/|$)|restore(?:\/|$))/.test(path);
  const response = await fetch(`/api${path}`, { ...init, headers: { 'Content-Type': 'application/json', ...(global ? {} : workspaceHeaders(workspaceId)), ...init.headers } });
  if (!response.ok) {
    const body = await response.json().catch(() => null) as { detail?: string; title?: string } | null;
    throw new ApiError(body?.detail || body?.title || `Request failed (${response.status})`, response.status);
  }
  if (response.status === 204) return undefined as T;
  return await response.json() as T;
}
const post = <T>(path: string, body: unknown = {}) => request<T>(path, { method: 'POST', body: JSON.stringify(body) });
export const api = {
  state: (signal?: AbortSignal, workspaceId = activeWorkspaceId) => request<AppState>('/state', { signal }, workspaceId),
  setup: (body: { name: string; instructions: string; seedExample: boolean }) => post<AppState>('/setup', body),
  workspace: (body: { name: string; instructions: string }) => request<Workspace>('/workspace', { method: 'PATCH', body: JSON.stringify(body) }),
  createNode: (body: { parentId: string; title: string; question: string; runResearch: boolean; category?: string }) => post<ResearchNode>('/nodes', body),
  editNode: (id: string, body: {title: string; question: string; category?: string; expectedVersion?: number}) => request<ResearchNode>(`/nodes/${id}`, { method: 'PATCH', body: JSON.stringify(body) }),
  messages: (id: string, signal?: AbortSignal) => request<ChatMessage[]>(`/nodes/${id}/messages`, { signal }),
  send: (id: string, content: string, includeRelated = false, requestId = crypto.randomUUID()) => post<{ user: ChatMessage; assistant: ChatMessage }>(`/nodes/${id}/messages`, { content, includeRelated, requestId }),
  scope: (id: string, signal?: AbortSignal, includeRelated = false) => request<Scope>(`/nodes/${id}/scope?includeRelated=${includeRelated}`, { signal }),
  research: (id: string, originConversationNodeId = id, originMessageId?: string) => post<ResearchJob>(`/nodes/${id}/research`, { originConversationNodeId, originMessageId, requestId: crypto.randomUUID() }),
  assess: (id: string, objective?: string, requestId = crypto.randomUUID()) => post<ResearchJob>(`/nodes/${id}/assess`, { objective, requestId }),
  activity: (id: string, signal?: AbortSignal) => request<ResearchActivity[]>(`/nodes/${id}/activity`, { signal }),
  decide: (id: string, decision: 'approve' | 'reject' | 'defer' | 'pending') => post<DecisionResponse>(`/proposals/${id}/decision`, { decision }),
  cancel: (id: string) => post<ResearchJob>(`/jobs/${id}/cancel`),
};
export const errorMessage = (error: unknown) => error instanceof Error ? error.message : 'Something went wrong. Please try again.';
export function safeUrl(url: string): string | undefined {
  // Only our saved import originals are allowed as local reference links.
  if (/^\/api\/imports\/[0-9a-f-]{36}\/source(?:\?(?:startLine|endLine)=[1-9][0-9]*(?:&(?:startLine|endLine)=[1-9][0-9]*)?)?$/i.test(url)) return url;
  try { const result = new URL(url); return ['http:', 'https:'].includes(result.protocol) ? result.href : undefined; } catch { return undefined; }
}
export function nodeScope(nodes: ResearchNode[], rootId: string): ResearchNode[] {
  const selected = new Set([rootId]);
  let changed = true;
  while (changed) { changed = false; for (const node of nodes) if (node.parentId && selected.has(node.parentId) && !selected.has(node.id)) { selected.add(node.id); changed = true; } }
  return nodes.filter(node => selected.has(node.id));
}
export function nodePath(nodes: ResearchNode[], id: string): ResearchNode[] {
  const result: ResearchNode[] = []; const seen = new Set<string>(); let node = nodes.find(n => n.id === id);
  while (node && !seen.has(node.id)) { result.unshift(node); seen.add(node.id); node = nodes.find(n => n.id === node!.parentId); }
  return result;
}

// SQLite timestamps retain UTC semantics even when JSON omits an explicit offset.
export function serverDate(value: string) { return new Date(/(?:[zZ]|[+-]\d{2}:\d{2})$/.test(value) ? value : `${value}Z`); }
