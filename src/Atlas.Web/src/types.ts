export interface Workspace { id: string; rootNodeId: string; name: string; instructions: string; createdAt: string; structureVersion: number; archivedAt: string | null }
export interface Finding { id: string; nodeId: string; text: string; sourceIds: string[]; confidence: 'high' | 'medium' | 'low'; createdAt: string; kind?: string; importId?: string | null; startLine?: number | null; endLine?: number | null }
export interface Source { id: string; nodeId: string; title: string; url: string; excerpt: string; retrievedAt: string; origin?: 'web' | 'importedMarkdown' | 'importedCitation'; importedAt?: string | null; importId?: string | null; startLine?: number | null; endLine?: number | null }
export type NodeCategory = 'topic' | 'domain' | 'problem' | 'methodFamily' | 'method' | 'investigation';
export interface ResearchNode { id: string; workspaceId: string; category: NodeCategory; archivedAt: string | null; budgetRootId?: string; parentId: string | null; title: string; question: string; summary: string; kind: 'workspace' | 'topic'; status: 'idle' | 'queued' | 'researching' | 'complete' | 'failed'; depth: number; createdAt: string; updatedAt: string; findings: Finding[]; sources: Source[] }
export interface Proposal { origin?: 'source' | 'inferred' | 'suggested'; id: string; parentNodeId: string; title: string; question: string; rationale: string; status: 'pending' | 'approved' | 'rejected' | 'deferred'; createdAt: string; nodeId: string | null }
export interface ResearchJob { id: string; nodeId: string; status: 'queued' | 'running' | 'completed' | 'failed' | 'cancelled'; createdAt: string; startedAt: string | null; completedAt: string | null; error: string | null; provider: string }
export interface ProviderInfo { mode: 'demo' | 'openai' | 'chatgpt'; label: string; configured: boolean; detail: string; model: string }
export interface AppState { workspace: Workspace | null; nodes: ResearchNode[]; proposals: Proposal[]; jobs: ResearchJob[]; provider: ProviderInfo; nodeRelations?: NodeRelation[]; evidenceLinks?: EvidenceLink[] }
export interface ChatMessage { id: string; nodeId: string; role: 'user' | 'assistant'; content: string; createdAt: string; citations: string[]; scopeNodeIds: string[] }
export interface Scope { nodeIds: string[]; ancestorIds: string[]; findingCount: number; sourceCount: number; truncated: boolean }
export interface DecisionResponse { proposal: Proposal; node: ResearchNode | null; job: ResearchJob | null }

export interface NodeRelation { id: string; workspaceId?: string; fromNodeId: string; toNodeId: string; kind: string; notes: string; createdAt: string; archivedAt?: string | null }
export interface EvidenceLink { id: string; workspaceId?: string; nodeId: string; findingId?: string | null; sourceId?: string | null; notes: string; createdAt?: string; archivedAt?: string | null }
