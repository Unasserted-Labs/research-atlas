import { request } from './api';
import type { ProviderInfo } from './types';

export interface Specialist {
  specialistId: string;
  name: string;
  version: number;
  current: string;
  parent: string | null;
  parentName?: string;
  parentVersion?: number;
  parentSpecialistId?: string;
  description: string;
}
export interface Snapshot {
  id: string;
  revision: {
    specialistId: string; name: string; version: number; previous: string | null; parent: string | null;
    basis: string[]; parents: string[]; created: string; scope: string; instructions: string; author: string;
    added: {
      kind: string; text: string; provenance: string; limitations: string;
      findings: {text: string; confidence: string; sourceIndexes: number[]; kind?: string; originalId?: string}[];
      sources: {title: string; url: string; excerpt: string; originalId?: string; origin?: string}[];
    };
  };
}
export interface Inspection {snapshot: Snapshot; specialist: Specialist; related: string[]; history: string[]; earlier: {id: string; version: number; kind: string; excerpt: string}[]}
export interface Library { specialists: Specialist[]; provider: ProviderInfo }
export interface Activity {
  id: string; sessionId: string; actor: string; created: string; status: string;
  text: string; mode: string; snapshotId?: string; error?: string;
}
export interface Turn {
  id: string; sessionId: string; actor: string; created: string; status: string;
  plan: { text: string; mode: string; pins: string[]; basis: string[]; provider: string; model: string };
  result?: {answer: string; published?: Snapshot; usage?: {inputTokens?: number; outputTokens?: number; searchCalls?: number}};
  error?: string; progress?: string;
}
export interface Package { task: string; evidence: string; guidance: string; limitations: string; artifactIds: string[]; evidenceSnapshotIds: string[]; snapshotIds: string[]; truncated: boolean }
export interface Prompt {text: string; idempotencyKey: string; sessionId?: string; mode: string; pins?: string[]; specialist?: string}
const get = <T>(path: string) => request<T>('/library' + path);
const post = <T>(path: string, body: unknown, workspace?: string) =>
  request<T>('/library' + path, {method: 'POST', body: JSON.stringify(body)}, workspace);
export const libraryApi = {
  read: () => get<Library>(''),
  inspect: (id: string) => get<Inspection>('/snapshot/' + encodeURIComponent(id)),
  context: (task: string, pins: string[]) => post<Package>('/context', {task, pins}),
  activity: (offset = 0) => get<Activity[]>('/activity?offset=' + offset),
  session: (id: string, offset = 0) => get<Turn[]>('/sessions/' + encodeURIComponent(id) + '?offset=' + offset),
  send: (request: Prompt) => post<Turn>('/turns', request),
  cancel: (id: string) => post<Turn>('/turns/' + id + '/cancel', {}),
  importTopic: (id: string, workspace: string) => post<Snapshot>('/import/' + id, {}, workspace),
};
export const active = (turn?: {status: string}) => turn?.status === 'queued' || turn?.status === 'running';
export const label = (snapshot: Snapshot) => snapshot.revision.name + ' · v' + snapshot.revision.version;
