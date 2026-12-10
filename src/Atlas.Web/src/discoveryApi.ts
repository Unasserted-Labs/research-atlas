import { request } from './api';
import type { ChatMessage } from './types';

export type DiscoveryEvidenceKind = 'webSupported' | 'savedEvidence' | 'generalExplanation';
export interface DiscoverySource { id: string; title: string; url: string; excerpt: string; retrievedAt: string; provenance: 'webSearch' }
export interface DiscoveryConcept {
  id: string; title: string; explanation: string; question: string; whyItMatters: string; relatedNodeId: string | null;
  sourceIds: string[]; savedSourceIds: string[]; evidenceKind: DiscoveryEvidenceKind;
  saved: { nodeId: string; findingId: string; sourceIds: string[]; savedAt: string } | null;
  investigation: { campaignId: string; nodeId: string; taskId: string; startedAt: string } | null;
}
export interface ConversationDiscovery {
  originConversationId: string; originMessageId: string; answerKind: DiscoveryEvidenceKind;
  sources: DiscoverySource[]; concepts: DiscoveryConcept[]; notices: string[];
}
export interface DiscoveryActionResult { message: ChatMessage; concept: DiscoveryConcept; reused: boolean; campaignId?: string | null; nodeId: string; findingId?: string | null; taskId?: string | null }
export const discoveryApi = {
  act: (conversationId: string, messageId: string, conceptId: string, action: 'save' | 'investigate', nodeId?: string) => request<DiscoveryActionResult>(`/conversations/${encodeURIComponent(conversationId)}/messages/${encodeURIComponent(messageId)}/discoveries/${encodeURIComponent(conceptId)}/${action}`, { method: 'POST', body: JSON.stringify({ nodeId }) }),
};
