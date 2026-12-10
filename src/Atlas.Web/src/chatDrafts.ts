import type { ContextProfile, TextAttachmentInput } from './contextApi';

export interface ChatDraft { content: string; attachments: TextAttachmentInput[]; profile: ContextProfile }
// Drafts stay in this browser tab when the user changes chats or workspaces. They are
// not research records and are sent to the server only by an explicit action.
const drafts = new Map<string, ChatDraft>();
export function readChatDraft(key: string) { return drafts.get(key); }
export function rememberChatDraft(key: string, draft: ChatDraft) {
  if (!draft.content && !draft.attachments.length) drafts.delete(key);
  else drafts.set(key, draft);
}
export function forgetChatDraft(key: string) { drafts.delete(key); }
