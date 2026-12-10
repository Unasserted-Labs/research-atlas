import { request, serverDate } from './api';
import type { Conversation } from './conversationsApi';
import type { ContextProfile } from './contextApi';
export type CampaignStatus = 'queued' | 'running' | 'awaitingApproval' | 'paused' | 'concluded' | 'needsExperiment' | 'budgetExhausted' | 'noProgress' | 'failed' | 'cancelled';
export interface CampaignBudget { maxModelCalls: number; maxResearchCalls: number; maxTasks: number; maxDurationMinutes: number }
export interface ResearchCampaign extends CampaignBudget {
  id: string; workspaceId: string; conversationId: string; scopeNodeId: string; objective: string; version: number; status: CampaignStatus; phase: string;
  summary: string; conclusion: string; prototypeBrief: string; citedSourceIds: string[]; openQuestions: string[];
  modelCallsUsed: number; researchCallsUsed: number; tasksCompleted: number; activeSeconds: number; activeSince: string | null;
  inputTokens: number | null; outputTokens: number | null; observedSearchCalls: number | null; usageComplete: boolean;
  provider: string; model: string; contextTruncated: boolean; createdAt: string; updatedAt: string; startedAt: string | null; completedAt: string | null; error: string | null;
  contextProfile?: ContextProfile;
}
export interface CampaignScope {
  id: string; campaignId: string; objectiveVersion: number; nodeId: string; createTopic: boolean; title: string; description: string; question: string;
  expectedOutcome: string; boundaries: string; taskQuestions: string[]; status: 'pending' | 'approved' | 'rejected' | 'deferred' | 'superseded';
  maxTasks: number; tasksStarted: number; discussionConversationId?: string | null; createdAt: string; decidedAt: string | null;
}
export interface CampaignTask {
  id: string; campaignId: string; scopeId: string; objectiveVersion: number; nodeId: string; title: string; question: string; status: string;
  summary: string; findingIds: string[]; sourceIds: string[]; reusedFindingIds: string[]; reusedSourceIds: string[]; contextTruncated: boolean;
  createdAt: string; startedAt: string | null; completedAt: string | null; error: string | null;
}
export interface CampaignEvent { id: string; campaignId: string; objectiveVersion: number; kind: string; summary: string; scopeId: string | null; taskId: string | null; createdAt: string }
export interface CampaignInvocation {
  id: string; purpose: string; operation: string; researchEnabled: boolean; outcome: string; taskId?: string | null; reviewId?: string | null;
  inputTokens?: number | null; outputTokens?: number | null; observedSearchCalls?: number | null; createdAt: string; completedAt?: string | null;
}
export interface CampaignAccounting {
  modelCalls: number; researchCalls: number; investigatorCalls: number; planningCalls: number; synthesisCalls: number; evidenceLookupCalls: number; experimentEvaluationCalls?: number; unknownLegacyCalls: number;
  receivedExperiments: number; acceptedExperiments: number; evaluatedExperiments: number; appliedExperiments: number;
  inputTokens?: number | null; outputTokens?: number | null; observedSearchCalls?: number | null; usageComplete: boolean;
  byPurpose: { purpose: string; calls: number; completed: number; failed: number; incomplete: number; researchEnabledCalls: number }[];
  recentInvocations: CampaignInvocation[]; totalEvents: number; returnedEvents: number;
}
export interface CampaignEvidenceReceipt {
  id: string; requestId: string; campaignId: string; nodeId: string; title: string; findingId?: string | null;
  status: 'received' | 'accepted' | 'evaluated' | 'applied' | 'rejected'; receivedAt: string; acceptedAt?: string | null; evaluatedAt?: string | null; appliedAt?: string | null; rejectedAt?: string | null; lastReviewId?: string | null; assessment?: string;
}
export interface CampaignReview {
  id: string; phase: string; status: string; summary: string; decisionRationale: string;
  includedEvidenceIds: string[]; evaluatedEvidenceIds: string[]; appliedEvidenceIds: string[]; omittedEvidenceIds: string[];
  createdAt: string; completedAt?: string | null;
}
export interface CampaignDetail {
  campaign: ResearchCampaign; scopes: CampaignScope[]; tasks: CampaignTask[]; events: CampaignEvent[];
  conversations?: { id: string; campaignId: string; conversationId: string; createdAt: string }[];
  accounting?: CampaignAccounting; evidenceReceipts?: CampaignEvidenceReceipt[]; reviews?: CampaignReview[];
}
export const defaultCampaignBudget: CampaignBudget = { maxModelCalls:12, maxResearchCalls:6, maxTasks:8, maxDurationMinutes:30 };
export const campaignLabels: Record<CampaignStatus, string> = {queued:'Preparing research',running:'Research in progress',awaitingApproval:'Needs your approval',paused:'Paused',concluded:'Conclusion reached',needsExperiment:'An experiment is needed',budgetExhausted:'Budget reached',noProgress:'Needs a new direction',failed:'Needs attention',cancelled:'Cancelled'};
export const campaignsApi = {
  list: (conversationId?: string, signal?: AbortSignal) => request<ResearchCampaign[]>(`/campaigns${conversationId ? `?conversationId=${conversationId}` : ''}`, {signal}),
  detail: (id: string, signal?: AbortSignal) => request<CampaignDetail>(`/campaigns/${id}`,{signal}),
  scope: (id: string, signal?: AbortSignal) => request<CampaignDetail>(`/campaigns/scopes/${id}`,{signal}),
  create: (conversationId: string, scopeNodeId: string, objective: string, budget: CampaignBudget, requestId: string) => request<CampaignDetail>('/campaigns',{method:'POST',body:JSON.stringify({conversationId,scopeNodeId,objective,budget,requestId})}),
  control: (campaign: ResearchCampaign, action: 'pause'|'resume'|'cancel'|'redirect', objective?: string, contextProfile?: ContextProfile) => request<CampaignDetail>(`/campaigns/${campaign.id}/control`,{method:'POST',body:JSON.stringify({action,expectedVersion:campaign.version,objective,contextProfile,useGlobalSettings:action==='resume'||action==='redirect'})}),
  decide: (campaignId: string, scopeId: string, decision: 'approve'|'reject'|'defer', maxTasks?: number) => request<CampaignDetail>(`/campaigns/${campaignId}/scopes/${scopeId}/decision`,{method:'POST',body:JSON.stringify({decision,maxTasks})}),
  budget: (campaign: ResearchCampaign, budget: CampaignBudget, contextProfile?: ContextProfile) => request<CampaignDetail>(`/campaigns/${campaign.id}/budget`,{method:'POST',body:JSON.stringify({expectedVersion:campaign.version,...budget,contextProfile})}),
  discuss: (campaignId: string, scopeId: string) => request<Conversation>(`/campaigns/${campaignId}/scopes/${scopeId}/discussion`,{method:'POST',body:'{}'}),
  link: (campaignId: string, conversationId: string) => request<CampaignDetail>(`/campaigns/${campaignId}/conversations`,{method:'POST',body:JSON.stringify({conversationId})}),
};
export function activeMinutes(campaign: ResearchCampaign) { return (campaign.activeSeconds + (campaign.activeSince ? Math.max(0, (Date.now() - serverDate(campaign.activeSince).getTime()) / 1000) : 0)) / 60; }
