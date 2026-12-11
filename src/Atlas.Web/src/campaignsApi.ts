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
export interface CampaignRetrySelection {
  id: string; campaignId: string; scopeId: string; taskId: string; objectiveVersion: number; status: string;
  previousStatus: string; previousSummary: string; previousError: string | null;
  previousStartedAt: string | null; previousCompletedAt: string | null;
  previousInputTokens: number | null; previousOutputTokens: number | null; previousObservedSearchCalls: number | null;
  previousContextTruncated: boolean; previousFindingIds: string[]; previousSourceIds: string[];
  previousReusedFindingIds: string[]; previousReusedSourceIds: string[];
  investigationOperationId: string | null; reviewId: string | null; followUpProposal: string;
  createdAt: string; completedAt: string | null;
}
export interface CampaignEvent { id: string; campaignId: string; objectiveVersion: number; kind: string; summary: string; scopeId: string | null; taskId: string | null; createdAt: string }
export interface CampaignInvocation {
  id: string; purpose: string; operation: string; provider?: string | null; model?: string | null; researchEnabled: boolean; outcome: string; taskId?: string | null; reviewId?: string | null;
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
export interface CampaignReusedEvidenceAssessment {
  receiptId: string; findingId: string; priorReviewId: string; title: string; evaluatedAt: string;
  assessment: string; reviewSummary: string; reviewSummaryTruncated: boolean; provenance: string;
}
export interface CampaignReview {
  id: string; phase: string; status: string; summary: string; decisionRationale: string;
  includedEvidenceIds: string[]; evaluatedEvidenceIds: string[]; appliedEvidenceIds: string[]; omittedEvidenceIds: string[];
  investigationTaskIds?: string[]; newInvestigationTaskIds?: string[]; freshResearchPerformed?: boolean | null;
  reusedEvidenceAssessments?: CampaignReusedEvidenceAssessment[];
  createdAt: string; completedAt?: string | null;
}
export interface CampaignPolicy {
  source: 'global' | 'explicit' | 'legacy'; enableModelCallLimit: boolean; enableResearchCallLimit: boolean; enableTaskLimit: boolean; enableDurationLimit: boolean;
  maxModelCalls: number | null; maxResearchCalls: number | null; maxTasks: number | null; maxDurationMinutes: number | null; stopOnNoProgress: boolean; noProgressRoundLimit: number;
}
export interface CampaignMilestone { id: string; title: string; question: string; status: string; successCriteria: string; outcomeSummary: string; createdAt: string; updatedAt: string }
export interface CampaignHypothesis { id: string; milestoneId?: string | null; title: string; statement: string; status: string; evidenceReceiptIds: string[]; limitations: string }
export interface CampaignExperiment {
  id: string; milestoneId?: string | null; hypothesisId?: string | null; nodeId: string; title: string; question: string; setup: string; procedure: string;
  measurements: string; successCriteria: string; failureCriteria: string; limitations: string; requiredArtifacts: string[];
  priorExperimentId?: string | null; repeatReason?: string | null; status: string; createdAt: string;
}
export interface CampaignDecision { id: string; milestoneId?: string | null; action: 'reuse' | 'investigate' | 'experiment' | 'implement' | 'reconsider' | 'conclude' | 'blocked'; rationale: string; question: string; reviewId: string; createdAt: string }
export interface CampaignExperimentResult { id: string; campaignId: string; experimentId: string; receiptId: string; claimedOutcome: string; observedOutcome: string; codeRevision?: string | null; limitations: string; artifactUrls: string[]; receivedAt: string }
export interface CampaignLifecycle { milestones: CampaignMilestone[]; hypotheses: CampaignHypothesis[]; experiments: CampaignExperiment[]; results?: CampaignExperimentResult[]; decisions: CampaignDecision[]; currentMilestoneId?: string | null; nextAction?: CampaignDecision | null }
export interface CampaignDetail {
  campaign: ResearchCampaign; scopes: CampaignScope[]; tasks: CampaignTask[]; events: CampaignEvent[];
  conversations?: { id: string; campaignId: string; conversationId: string; createdAt: string }[];
  providerSelection?: { currentProvider: string; currentModel: string; configured: boolean; selectionChanged: boolean; canContinueWithCurrent: boolean };
  accounting?: CampaignAccounting; evidenceReceipts?: CampaignEvidenceReceipt[]; reviews?: CampaignReview[]; policy?: CampaignPolicy; lifecycle?: CampaignLifecycle; retries?: CampaignRetrySelection[];
}
export const defaultCampaignBudget: CampaignBudget = { maxModelCalls:12, maxResearchCalls:6, maxTasks:8, maxDurationMinutes:30 };
export const campaignLabels: Record<CampaignStatus, string> = {queued:'Preparing research',running:'Research in progress',awaitingApproval:'Needs your approval',paused:'Paused',concluded:'Conclusion reached',needsExperiment:'An experiment is needed',budgetExhausted:'Budget reached',noProgress:'Needs a new direction',failed:'Needs attention',cancelled:'Cancelled'};
export const campaignsApi = {
  list: (conversationId?: string, signal?: AbortSignal) => request<ResearchCampaign[]>(`/campaigns${conversationId ? `?conversationId=${conversationId}` : ''}`, {signal}),
  detail: (id: string, signal?: AbortSignal) => request<CampaignDetail>(`/campaigns/${id}`,{signal}),
  scope: (id: string, signal?: AbortSignal) => request<CampaignDetail>(`/campaigns/scopes/${id}`,{signal}),
  create: (conversationId: string, scopeNodeId: string, objective: string, budget: CampaignBudget, requestId: string) => request<CampaignDetail>('/campaigns',{method:'POST',body:JSON.stringify({conversationId,scopeNodeId,objective,budget,requestId})}),
  control: (campaign: ResearchCampaign, action: 'pause'|'resume'|'cancel'|'redirect', objective?: string, contextProfile?: ContextProfile) => request<CampaignDetail>(`/campaigns/${campaign.id}/control`,{method:'POST',body:JSON.stringify({action,expectedVersion:campaign.version,objective,contextProfile,useGlobalSettings:action==='resume'||action==='redirect'})}),
  retry: (campaign: ResearchCampaign, task: CampaignTask) => request<CampaignDetail>(`/campaigns/${campaign.id}/retry`, { method: 'POST', body: JSON.stringify({ expectedVersion: campaign.version, scopeId: task.scopeId, taskId: task.id }) }),
  stopRetry: (campaign: ResearchCampaign, retryId: string) => request<CampaignDetail>(`/campaigns/${campaign.id}/retry/stop`, { method: 'POST', body: JSON.stringify({ expectedVersion: campaign.version, retryId }) }),
  decide: (campaignId: string, scopeId: string, decision: 'approve'|'reject'|'defer', maxTasks?: number) => request<CampaignDetail>(`/campaigns/${campaignId}/scopes/${scopeId}/decision`,{method:'POST',body:JSON.stringify({decision,maxTasks})}),
  budget: (campaign: ResearchCampaign, budget: CampaignBudget, contextProfile?: ContextProfile) => request<CampaignDetail>(`/campaigns/${campaign.id}/budget`,{method:'POST',body:JSON.stringify({expectedVersion:campaign.version,...budget,contextProfile})}),
  discuss: (campaignId: string, scopeId: string) => request<Conversation>(`/campaigns/${campaignId}/scopes/${scopeId}/discussion`,{method:'POST',body:'{}'}),
  link: (campaignId: string, conversationId: string) => request<CampaignDetail>(`/campaigns/${campaignId}/conversations`,{method:'POST',body:JSON.stringify({conversationId})}),
  milestone: (campaign: ResearchCampaign, value: { title: string; question: string; successCriteria: string }) => request<CampaignDetail>(`/campaigns/${campaign.id}/milestones`, { method: 'POST', body: JSON.stringify({ expectedVersion: campaign.version, ...value }) }),
};
export function activeMinutes(campaign: ResearchCampaign) { return (campaign.activeSeconds + (campaign.activeSince ? Math.max(0, (Date.now() - serverDate(campaign.activeSince).getTime()) / 1000) : 0)) / 60; }
