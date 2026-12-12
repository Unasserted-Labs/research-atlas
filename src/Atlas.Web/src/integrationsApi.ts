import { request } from './api';
import type { ContextProfile } from './contextApi';
export type AgentCapability = 'readSpecialists' | 'read' | 'requestResearch' | 'submitEvidence' | 'submitImport' | 'controlAtlas';
export interface AgentStatus { agentListenerEnabled: boolean; agentUrl: string; executablePath: string; capabilities: AgentCapability[]; listenerError?: string | null }
export interface AgentGrant { id: string; workspaceId: string; scopeNodeId: string; name: string; capabilities: AgentCapability[]; createdAt: string; lastUsedAt: string | null; revokedAt: string | null; workspaceName: string; scopeNodeTitle: string; workspaceArchived: boolean; scopeArchived: boolean; authorityScope: 'installation' | 'scoped' }
export interface CreatedAgentGrant { grant: AgentGrant; token: string; configuration: { mcpServers: Record<string, { command: string; args: string[]; env: Record<string,string> }> } }
export type AgentSubmissionKind = 'investigation' | 'evidence' | 'import' | 'campaign' | 'experiment';
export interface AgentSubmission { id: string; grantId: string; scopeNodeId: string; kind: AgentSubmissionKind; status: string; createdAt: string; updatedAt: string; proposalId: string | null; importId: string | null; findingId: string | null; error: string | null; title: string; preview: string; resultNodeId?: string | null; campaignId?: string | null }
interface AgentPayload { idempotencyKey: string; nodeId?: string | null }
export interface AgentCampaignBudget { maxModelCalls: number; maxResearchCalls: number; maxTasks: number; maxDurationMinutes: number }
export interface AgentCampaignPayload extends AgentPayload { title: string; objective: string; budget: AgentCampaignBudget; contextProfile?: ContextProfile }
export interface AgentExperimentPayload extends AgentPayload { title: string; question: string; setup: string; procedure: string; expectedOutcome: string; observedOutcome: string; outcome: 'passed' | 'failed' | 'inconclusive'; artifactUrls: string[]; codeRevision?: string | null; limitations?: string | null; campaignId?: string | null; experimentId?: string | null; milestoneId?: string | null }
export interface AgentInvestigationPayload extends AgentPayload { title: string; question: string; rationale: string }
export interface AgentEvidencePayload extends AgentPayload { title: string; text: string; kind: string; url?: string | null }
export interface AgentImportPayload extends AgentPayload { fileName: string; markdown: string; instructions?: string | null }
export interface AgentSubmissionDetail { request: AgentSubmission; payload: AgentCampaignPayload | AgentExperimentPayload | AgentInvestigationPayload | AgentEvidencePayload | AgentImportPayload; notice: string }
const post = <T>(path: string, body: unknown = {}) => request<T>(path, { method: 'POST', body: JSON.stringify(body) });
export const integrationsApi = {
  status: (signal?: AbortSignal) => request<AgentStatus>('/integrations/status', { signal }, null),
  grants: (signal?: AbortSignal) => request<AgentGrant[]>('/integrations/grants', { signal }, null),
  create: (name: string, scopeNodeId: string, capabilities: AgentCapability[], workspaceId: string) => request<CreatedAgentGrant>('/integrations/grants', { method: 'POST', body: JSON.stringify({ name, scopeNodeId, capabilities, workspaceId }) }, null),
  update: (id: string, capabilities: AgentCapability[], location?: { workspaceId: string; scopeNodeId: string }) => request<AgentGrant>(`/integrations/grants/${encodeURIComponent(id)}`, { method: 'PATCH', body: JSON.stringify({ capabilities, ...location }) }, null),
  revoke: (id: string) => request<AgentGrant>(`/integrations/grants/${encodeURIComponent(id)}/revoke`, { method: 'POST', body: '{}' }, null),
  submissions: (signal?: AbortSignal) => request<AgentSubmission[]>('/integrations/requests', { signal }),
  submission: (id: string, signal?: AbortSignal) => request<AgentSubmissionDetail>(`/integrations/requests/${encodeURIComponent(id)}`, { signal }),
  decide: (id: string, approve: boolean) => post<AgentSubmission>(`/integrations/requests/${encodeURIComponent(id)}/decision`, { approve }),
};
