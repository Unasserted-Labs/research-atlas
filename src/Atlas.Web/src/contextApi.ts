import { request, workspaceHeaders } from './api';

export const MAX_MESSAGE_CHARACTERS = 100_000;
export const MAX_ATTACHMENT_BYTES = 1024 * 1024;
export const MAX_ATTACHMENTS = 4;
export type ContextProfile = 'auto' | 'economy' | 'balanced' | 'extended' | 'maximum';
export interface TextAttachmentInput { fileName: string; content: string; mediaType: string }
export interface ChatAttachment { id: string; fileName: string; mediaType: string; byteCount: number; characterCount: number; sha256: string }
export interface ContextProfileInfo { id: ContextProfile; label: string; inputTokenBudget: number; available: boolean; detail: string }
export interface ContextProfiles {
  profiles: ContextProfileInfo[]; providerModel: string; modelContextTokens: number | null; outputReserveTokens: number;
  estimateNotice: string; maxMessageCharacters: number; maxAttachmentBytes: number; maxAttachments: number;
}
export interface AttachmentCoverage { id?: string; fileName: string; bytes: number; totalCharacters: number; includedCharacters: number; truncated: boolean }
export interface ContextReport {
  profile: ContextProfile; inputTokenBudget: number; estimatedInputTokens: number; systemReserveTokens: number;
  currentMessageTokens: number; instructionsTokens: number; knowledgeTokens: number; historyTokens: number;
  memoryTokens: number; attachmentTokens: number; historyMessagesIncluded: number; historyMessagesOmitted: number;
  toolReserveTokens?: number; outputReserveTokens?: number;
  knowledgeTruncated: boolean; memoryUsed: boolean; attachments: AttachmentCoverage[]; notices: string[]; fits: boolean;
  actualInputTokens?: number | null; actualOutputTokens?: number | null;
  retrievalCount?: number; modelRequests?: number;
}
export interface ConversationMemory { status: 'missing' | 'fresh' | 'stale'; content: string; coveredMessages: number; createdAt?: string; provider?: string; model?: string }
export interface MessageContextInput { content: string; includeRelated?: boolean; contextProfile?: ContextProfile; attachments?: TextAttachmentInput[] }
export const contextApi = {
  profiles: (signal?: AbortSignal) => request<ContextProfiles>('/context/profiles', { signal }),
  preview: (id: string, body: MessageContextInput, signal?: AbortSignal) => request<ContextReport>(`/conversations/${id}/context-preview`, { method: 'POST', body: JSON.stringify(body), signal }),
  memory: (id: string, signal?: AbortSignal) => request<ConversationMemory>(`/conversations/${id}/memory`, { signal }),
  compact: (id: string) => request<{ status: string; summary: { content: string; coveredMessages: number; createdAt: string; provider: string; model: string }; usage: { inputTokens?: number | null; outputTokens?: number | null } }>(`/conversations/${id}/compact`, { method: 'POST', body: '{}' }),
  attachment: async (conversationId: string, attachment: ChatAttachment) => {
    const response = await fetch(`/api/conversations/${encodeURIComponent(conversationId)}/attachments/${encodeURIComponent(attachment.id)}`, { headers: workspaceHeaders() });
    if (!response.ok) throw new Error('Could not download the saved attachment. Please try again.');
    return response.blob();
  },
};

export function approximateTokens(text: string) { return Math.ceil(new TextEncoder().encode(text).length / 3); }
export function bytesLabel(bytes: number) { return bytes >= 1024 * 1024 ? `${(bytes / (1024 * 1024)).toFixed(1)} MiB` : bytes >= 1024 ? `${(bytes / 1024).toFixed(1)} KiB` : `${bytes} bytes`; }
export function textAttachment(fileName: string, content: string): TextAttachmentInput {
  const extension = fileName.toLowerCase().split('.').pop();
  if (!['md', 'markdown', 'txt', 'json'].includes(extension || '')) throw new Error('Attach a Markdown (.md), plain text (.txt), or JSON (.json) file.');
  if (new TextEncoder().encode(content).length > MAX_ATTACHMENT_BYTES) throw new Error(`${fileName} is larger than 1 MiB. Split the document into smaller files; its text has not been changed.`);
  if (!content.trim()) throw new Error(`${fileName} is empty.`);
  return { fileName, content, mediaType: extension === 'json' ? 'application/json' : extension === 'txt' ? 'text/plain' : 'text/markdown' };
}
export async function readTextAttachment(file: File): Promise<TextAttachmentInput> {
  if (file.size > MAX_ATTACHMENT_BYTES) throw new Error(`${file.name} is larger than 1 MiB. Split the document into smaller files.`);
  let content: string;
  try { content = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(await file.arrayBuffer()); }
  catch { throw new Error(`${file.name} is not valid UTF-8 text. Save it as UTF-8 and attach it again.`); }
  return textAttachment(file.name, content);
}
