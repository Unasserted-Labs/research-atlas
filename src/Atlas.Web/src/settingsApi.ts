import { request } from './api';

export interface GlobalSettings {
  version: number;
  research: { concurrentAgents: number; maxModelCalls: number; maxResearchCalls: number; maxTasks: number; maxDurationMinutes: number; rootModelCallLimit: number;
    enableModelCallLimit: boolean; enableResearchCallLimit: boolean; enableTaskLimit: boolean; enableDurationLimit: boolean; enableRootCallLimit: boolean;
    stopOnNoProgress: boolean; noProgressRoundLimit: number };
  memory: { automaticSummaries: boolean; automaticCompaction: boolean; summaryDailyCallLimit: number; compactionThresholdTokens: number };
  context: { adaptive: boolean; inputTokenLimit: number; outputReserveTokens: number; modelContextTokens: number | null; modelContextModel: string | null };
  conversation: { webSearch: boolean };
}
export interface GlobalUsage {
  summaryCallsToday: number; modelCallsToday: number; inputTokens: number | null; outputTokens: number | null; usageComplete: boolean; notice: string;
  recentSummaryRuns: { id: string; nodeId: string; status: string; automatic: boolean; createdAt: string; inputTokens: number | null; outputTokens: number | null; error?: string | null }[];
}
export const settingsApi = {
  read: (signal?: AbortSignal) => request<GlobalSettings>('/settings', { signal }, null),
  update: (value: GlobalSettings) => request<GlobalSettings>('/settings', { method: 'PATCH', body: JSON.stringify({ expectedVersion: value.version, research: value.research, memory: value.memory, context: value.context, conversation: value.conversation }) }, null),
  usage: (signal?: AbortSignal) => request<GlobalUsage>('/settings/usage', { signal }, null),
};
