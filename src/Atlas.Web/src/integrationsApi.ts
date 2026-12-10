import { request } from './api';
export type AgentCapability = 'read' | 'requestResearch' | 'submitEvidence' | 'submitImport';
export interface AgentStatus { agentListenerEnabled: boolean; agentUrl: string; executablePath: string; capabilities: AgentCapability[]; listenerError?: string | null }
export interface AgentGrant { id: string; workspaceId: string; scopeNodeId: string; name: string; capabilities: AgentCapability[]; createdAt: string; lastUsedAt: string | null; revokedAt: string | null }
export interface CreatedAgentGrant { grant: AgentGrant; token: string; configuration: { mcpServers: Record<string, { command: string; args: string[]; env: Record<string,string> }> } }
export interface AgentSubmission { id: string; grantId: string; scopeNodeId: string; kind: 'investigation' | 'evidence' | 'import'; status: string; createdAt: string; updatedAt: string; proposalId: string | null; importId: string | null; findingId: string | null; error: string | null; title: string; preview: string; resultNodeId?: string | null }
export interface AgentSubmissionDetail { request: AgentSubmission; payload: { title?: string; question?: string; rationale?: string; text?: string; kind?: string; url?: string | null; fileName?: string; markdown?: string; instructions?: string | null }; notice: string }
const post = <T>(path: string, body: unknown = {}) => request<T>(path, { method: 'POST', body: JSON.stringify(body) });
export const integrationsApi = {
  status: (signal?: AbortSignal) => request<AgentStatus>('/integrations/status', { signal }),
  grants: (signal?: AbortSignal) => request<AgentGrant[]>('/integrations/grants', { signal }),
  create: (name: string, scopeNodeId: string, capabilities: AgentCapability[]) => post<CreatedAgentGrant>('/integrations/grants', { name, scopeNodeId, capabilities }),
  revoke: (id: string) => post<AgentGrant>(`/integrations/grants/${encodeURIComponent(id)}/revoke`),
  submissions: (signal?: AbortSignal) => request<AgentSubmission[]>('/integrations/requests', { signal }),
  submission: (id: string, signal?: AbortSignal) => request<AgentSubmissionDetail>(`/integrations/requests/${encodeURIComponent(id)}`, { signal }),
  decide: (id: string, approve: boolean) => post<AgentSubmission>(`/integrations/requests/${encodeURIComponent(id)}/decision`, { approve }),
};
