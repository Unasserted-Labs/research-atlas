import { useEffect, useState } from 'react';
import { errorMessage, request } from './api';

export interface Options { writable: boolean; autoContinue: boolean; pin?: string | null; branch: string }
export interface Project extends Options { id: string; name: string; root: string; paused: boolean; grantVersion: number; repositoryId?: string }
export interface ProjectSetup { project: Project; token: string; agentUrl: string }
export interface GitState { branch?: string; revision?: string; dirty?: boolean }
export interface Specialist {
  id: string; name: string; description?: string; parent?: string; count: number;
}
export interface Entry {
  id: string; specialist: string; kind: string; text: string; basis?: string; limitations?: string;
  missingSources?: string[]; sourceChanged?: boolean;
  appliesWhen?: string; check?: string; dirty?: boolean; reason?: string;
  sources: string[]; supersedes?: string; created: string; active: boolean; author: string; revision?: string;
}
export interface Page { head: string; nextOffset?: number | null }
export interface Overview extends Page {
  branch: string; writable: boolean; specialists: Specialist[]; git: GitState; branches: Record<string,string>;
  repositoryPath: string; checkpointRevision?: string | null;
  health: { lastEvent?: string; lastHint?: string; lastOpen?: string; lastCheckpoint?: string; pending: number; replayed: number };
}
export interface Records extends Page { records: Entry[]; omitted: number }
export interface Commit { id: string; parents: string[]; created: string; author: string; summary: string; git?: GitState }
export interface History extends Page { commits: Commit[]; changes: string[] }
export const kinds = ['requirement','decision','hypothesis','failure','measurement','procedure','question','discovery','correction'];
export const short = (id: string) => id.slice(0, 9);
export const time = (date?: string) => date ? new Date(date).toLocaleString() : 'Not observed';

// Suppress stale data immediately on pin or checkout changes, including delayed responses.
export function useQuery<T>(path: string, payload?: object, revision = 0): {data?: T; error?: string} {
  const body = JSON.stringify(payload);
  const key = JSON.stringify([path, body, revision]);
  const [state, setState] = useState<{key: string; data?: T; error?: string}>();
  useEffect(() => {
    const ctl = new AbortController();
    void request<T>(path, {method: body === undefined ? 'GET' : 'POST', body, signal: ctl.signal, cache: 'no-store'})
      .then(data => { if (!ctl.signal.aborted) setState({key, data}); })
      .catch(e => { if (!ctl.signal.aborted) setState({key, error: errorMessage(e)}); });
    return () => ctl.abort();
  }, [path, body, key]);
  return key === state?.key ? state : {};
}
