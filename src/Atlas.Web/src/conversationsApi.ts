import { request, workspaceHeaders, serverDate, safeUrl } from './api';
import type { ChatMessage, Proposal, ResearchActivity, ResearchNode, Scope, Source } from './types';
import type { ContextProfile, TextAttachmentInput } from './contextApi';

export type ConversationMode = 'ask' | 'research';
export interface Conversation {
  id: string; workspaceId: string; title: string; mode: ConversationMode; scopeNodeIds: string[];
  proposalId?: string | null; legacyNodeId?: string | null; createdAt: string; updatedAt: string; archivedAt?: string | null; contextProfile?: ContextProfile;
  parentConversationId?: string | null; originMessageId?: string | null;
}
export interface ConversationSettings { title?: string; mode?: ConversationMode; scopeNodeIds?: string[]; archived?: boolean; contextProfile?: ContextProfile }
export const conversationsApi = {
  read: (id: string) => request<Conversation>(`/conversations/${id}`),
  list: (signal?: AbortSignal) => request<Conversation[]>('/conversations', { signal }),
  create: (body: ConversationSettings & { proposalId?: string }) => request<Conversation>('/conversations', { method: 'POST', body: JSON.stringify(body) }),
  update: (id: string, body: ConversationSettings) => request<Conversation>(`/conversations/${id}`, { method: 'PATCH', body: JSON.stringify(body) }),
  messages: (id: string, signal?: AbortSignal) => request<ChatMessage[]>(`/conversations/${id}/messages`, { signal }),
  send: (id: string, content: string, includeRelated: boolean, requestId: string, contextProfile?: ContextProfile, attachments?: TextAttachmentInput[]) => request<{ user: ChatMessage; assistant: ChatMessage }>(`/conversations/${id}/messages`, { method: 'POST', body: JSON.stringify({ content, includeRelated, requestId, contextProfile, attachments, unified: true }) }),
  branch: (id: string, body: { title?: string; scopeNodeIds?: string[]; messageId?: string }) => request<Conversation>(`/conversations/${id}/branches`, { method: 'POST', body: JSON.stringify(body) }),
  shareToParent: (id: string, messageId: string, requestId: string) => request<{ conversationId: string; message: ChatMessage; reused: boolean }>(`/conversations/${id}/share-to-parent`, { method: 'POST', body: JSON.stringify({ messageId, requestId }) }),
  researchAction: (id: string, messageId: string, dismiss = false) => request<{ message: ChatMessage; research: import('./campaignsApi').CampaignDetail | null; reused: boolean }>(`/conversations/${id}/messages/${messageId}/research-action`, { method: 'POST', body: JSON.stringify({ dismiss }) }),
  scope: (id: string, includeRelated: boolean, signal?: AbortSignal) => request<Scope>(`/conversations/${id}/scope?includeRelated=${includeRelated}`, { signal }),
  activity: (id: string, signal?: AbortSignal) => request<ResearchActivity[]>(`/conversations/${id}/activity`, { signal }),
  export: async (id: string, format: 'md' | 'json') => {
    const response = await fetch(`/api/conversations/${id}/export?format=${format}`, { headers: workspaceHeaders() });
    if (!response.ok) throw new Error('Could not export this conversation. Please try again.');
    return response.blob();
  },
};
export function scopeTitle(ids: string[], nodes: ResearchNode[]) {
  if (!ids.length || ids.some(id => nodes.find(node => node.id === id)?.kind === 'workspace')) return 'Entire workspace';
  const titles = ids.map(id => nodes.find(node => node.id === id)?.title || 'Archived topic');
  return titles.length > 1 ? `${titles[0]} + ${titles.length - 1} more` : titles[0];
}
export function messageMarkdown(message: ChatMessage, sources: Source[], proposals: Proposal[], campaignScopes: {id:string;title:string;status:string}[] = []) {
  const references = message.citations.map(id => sources.find(source => source.id === id)).filter((source): source is Source => !!source);
  const approvals = (message.proposalIds || []).map(id => proposals.find(proposal => proposal.id === id)).filter((proposal): proposal is Proposal => !!proposal);
  const areas = (message.campaignScopeIds || []).map(id => { const scope = campaignScopes.find(item=>item.id===id); return `- ${scope?.title || 'Research area'}${scope ? ` — ${scope.status}` : ''}\n  Research area reference: ${id}`; });
  const discovered = message.discovery?.sources.filter(source => safeUrl(source.url) && !references.some(reference => reference.url === source.url)) || [];
  const concepts = message.discovery?.concepts || [];
  return `${message.content}${references.length ? `\n\nSources\n${references.map(source => `- [${source.title}](${source.url})${source.origin === 'conversation-web' ? ' (saved from a conversation web lookup)' : source.origin && source.origin !== 'web' ? ' (unverified source pointer / imported record)' : ''}`).join('\n')}` : ''}${discovered.length ? `\n\nConversation web sources\n${discovered.map(source => `- [${source.title}](${source.url}) — returned by web search`).join('\n')}` : ''}${concepts.length ? `\n\nIdeas to explore\n${concepts.map(concept => `- **${concept.title}**: ${concept.explanation}${concept.question ? `\n  Question: ${concept.question}` : ''}`).join('\n')}` : ''}${approvals.length ? `\n\nResearch proposals\n${approvals.map(proposal => `- ${proposal.title} — ${proposal.status}\n  Question: ${proposal.question}\n  Proposal reference: ${proposal.id}`).join('\n')}` : ''}${areas.length ? `\n\nResearch areas\n${areas.join('\n')}` : ''}`;
}
export async function copyText(text: string) {
  if (navigator.clipboard?.writeText) return navigator.clipboard.writeText(text);
  const input = document.createElement('textarea'); input.value = text; input.style.position = 'fixed'; input.style.opacity = '0'; document.body.append(input); input.select();
  const success = document.execCommand('copy'); input.remove(); if (!success) throw new Error('Copy is unavailable. Export this conversation instead.');
}
export function downloadBlob(blob: Blob, filename: string) { const url = URL.createObjectURL(blob); const link = document.createElement('a'); link.href = url; link.download = filename; link.click(); setTimeout(() => URL.revokeObjectURL(url), 1000); }
export function relativeAge(date: string, now = Date.now()) {
  const minutes = Math.max(0, Math.floor((now - serverDate(date).getTime()) / 60000));
  if (minutes < 1) return 'just now';
  if (minutes < 60) return `${minutes} ${minutes === 1 ? 'minute' : 'minutes'}`;
  const hours = Math.floor(minutes / 60); if (hours < 24) return `${hours} ${hours === 1 ? 'hour' : 'hours'}`;
  const days = Math.floor(hours / 24); return `${days} ${days === 1 ? 'day' : 'days'}`;
}
