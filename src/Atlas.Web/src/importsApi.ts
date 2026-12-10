import type { NodeCategory } from './types';
import { ApiError, request, workspaceHeaders } from './api';

export interface ImportNote { kind: string; text: string; startLine: number; endLine: number; sourceUrls: string[] }
export interface ImportFollowUp { origin?: 'source' | 'inferred'; title: string; question: string; rationale: string; startLine: number; endLine: number }
export interface ImportPlanNode { category?: NodeCategory; key: string; parentKey: string | null; existingNodeId: string | null; title: string; question: string; summary: string; notes: ImportNote[]; followUps: ImportFollowUp[] }
export interface ImportPlan { summary: string; resumeBrief: string; nodes: ImportPlanNode[]; warnings: string[] }
export type ImportStatus = 'queued' | 'analyzing' | 'ready' | 'applied' | 'failed' | 'cancelled';
export interface ImportSummary { id: string; targetNodeId: string; fileName: string; status: ImportStatus; provider: string; model: string; completedSteps: number; totalSteps: number; characterCount: number; lineCount: number; createdAt: string; updatedAt: string; error: string | null }
export interface ImportInstructionRevision { version: number; attempt: number; instructions: string; createdAt: string }
export interface ImportDetail extends ImportSummary { plan: ImportPlan | null; appliedNodeIds: string[]; instructions: string; instructionsVersion: number; instructionsHistory?: ImportInstructionRevision[] | null }
export interface ImportNodeChoice { category?: NodeCategory; key: string; included: boolean; title: string; existingNodeId: string | null }
const post = <T>(path: string, body: unknown = {}) => request<T>(path, { method: 'POST', body: JSON.stringify(body) });
export const importsApi = {
  list: (nodeId: string, signal?: AbortSignal) => request<ImportSummary[]>(`/imports?nodeId=${encodeURIComponent(nodeId)}`, { signal }),
  detail: (id: string, signal?: AbortSignal) => request<ImportDetail>(`/imports/${encodeURIComponent(id)}`, { signal }),
  create: (targetNodeId: string, fileName: string, markdown: string, instructions = '') => post<ImportDetail>('/imports', { targetNodeId, fileName, markdown, instructions }),
  apply: (id: string, nodes: ImportNodeChoice[]) => post<ImportDetail>(`/imports/${encodeURIComponent(id)}/apply`, { nodes }),
  cancel: (id: string) => post<ImportDetail>(`/imports/${encodeURIComponent(id)}/cancel`),
  retry: (id: string, instructions?: string) => post<ImportDetail>(`/imports/${encodeURIComponent(id)}/retry`, { instructions }),
  source: async (id: string, signal?: AbortSignal) => {
    const response = await fetch(`/api/imports/${encodeURIComponent(id)}/source`, { signal, headers: workspaceHeaders() });
    if (!response.ok) { const body = await response.json().catch(() => null) as {detail?:string;title?:string}|null; throw new ApiError(body?.detail || body?.title || 'Could not load the original document.', response.status); }
    return response.text();
  },
};
export const MAX_IMPORT_BYTES = 1024 * 1024;
export const utf8Size = (text: string) => new TextEncoder().encode(text).length;
export const formatSize = (size: number) => size < 1024 ? `${size} B` : `${Math.round(size / 1024).toLocaleString()} KB`;
