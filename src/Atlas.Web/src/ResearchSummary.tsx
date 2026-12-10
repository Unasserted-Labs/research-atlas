import { useEffect, useState } from 'react';
import { ArrowUpRight, BookOpen, ChevronDown, FileText, GitBranch, LoaderCircle, RefreshCw, Settings2, Sparkles } from 'lucide-react';
import { errorMessage, request, serverDate } from './api';
import type { ResearchNode, Source } from './types';
import type { KnowledgeSelection } from './KnowledgeInspector';

interface SummaryStatement { text: string; findingIds: string[]; sourceIds: string[]; nodeIds: string[] }
interface SummaryContent {
  overview: string; relevance: string; establishedKnowledge: SummaryStatement[]; currentConclusions: SummaryStatement[];
  candidateApproaches: SummaryStatement[]; rejectedApproaches: SummaryStatement[]; openQuestions: SummaryStatement[];
  dependencies: SummaryStatement[]; uncertainties: SummaryStatement[];
}
interface SummaryCoverage { totalFindings: number; includedFindings: number; totalSources: number; includedSources: number; totalTopics: number; includedTopics: number; partial: boolean; notice: string }
interface SummaryRun { id: string; nodeId: string; status: string; automatic: boolean; provider: string; model: string; createdAt: string; startedAt: string | null; completedAt: string | null; inputTokens: number | null; outputTokens: number | null; error: string | null }
interface SummaryView { nodeId: string; status: string; isFresh: boolean; revision: string | null; currentRevision: string; generatedAt: string | null; provider: string | null; model: string | null; content: SummaryContent | null; coverage: SummaryCoverage; lastRun: SummaryRun | null; notice: string }
interface SummarySettings { autoRefresh: boolean; dailyCallLimit: number; callsUsedToday: number; callsRemainingToday: number; recentRuns: SummaryRun[]; notice: string }
const summariesApi = {
  read: (nodeId: string, signal?: AbortSignal) => request<SummaryView>(`/summaries/${nodeId}`, { signal }),
  refresh: (nodeId: string) => request<SummaryView>(`/summaries/${nodeId}/refresh`, { method: 'POST', body: '{}' }),
  settings: (signal?: AbortSignal) => request<SummarySettings>('/summary-settings', { signal }),
  updateSettings: (autoRefresh: boolean, dailyCallLimit: number) => request<SummarySettings>('/summary-settings', { method: 'PATCH', body: JSON.stringify({ autoRefresh, dailyCallLimit }) }),
};
const sections: [keyof Omit<SummaryContent, 'overview' | 'relevance'>, string][] = [
  ['establishedKnowledge', 'Established knowledge'], ['currentConclusions', 'Current conclusions'], ['candidateApproaches', 'Candidates still in play'],
  ['rejectedApproaches', 'Rejected approaches'], ['openQuestions', 'Open questions'], ['dependencies', 'Dependencies'], ['uncertainties', 'Uncertainty and conflicting evidence'],
];
function summaryStatus(value: SummaryView | null) {
  if (!value) return 'Loading';
  if (value.isFresh) return 'Current';
  return ({ missing: 'Not summarized yet', stale: 'Needs refresh', queued: 'Queued', running: 'Updating', failed: 'Update failed', paused: 'Paused' } as Record<string, string>)[value.status] || value.status;
}

export function ResearchSummary({ node, nodes, readOnly, providerConfigured, version, onInspect, onSource }: {
  node: ResearchNode; nodes: ResearchNode[]; readOnly: boolean; providerConfigured: boolean; version: string | number;
  onInspect: (selection: KnowledgeSelection) => void; onSource: (source: Source) => void;
}) {
  const [summary, setSummary] = useState<SummaryView | null>(null), [settings, setSettings] = useState<SummarySettings | null>(null);
  const [error, setError] = useState(''), [busy, setBusy] = useState(''), [expanded, setExpanded] = useState(false), [showSettings, setShowSettings] = useState(false);
  const [automatic, setAutomatic] = useState(false), [dailyLimit, setDailyLimit] = useState(6), [refreshKey, setRefreshKey] = useState(0);
  const running = summary?.status === 'running' || summary?.status === 'queued';
  useEffect(() => {
    const controller = new AbortController(); let inFlight = false;
    const read = async () => {
      if (inFlight || document.hidden) return; inFlight = true;
      try { const value = await summariesApi.read(node.id, controller.signal); if (!controller.signal.aborted) { setSummary(value); setError(''); } }
      catch (reason) { if (!controller.signal.aborted) setError(errorMessage(reason)); }
      finally { inFlight = false; }
    };
    void read(); const timer = setInterval(() => void read(), running ? 2500 : 12000);
    return () => { controller.abort(); clearInterval(timer); };
  }, [node.id, version, running, refreshKey]);
  useEffect(() => {
    if (!showSettings) return;
    const controller = new AbortController();
    summariesApi.settings(controller.signal).then(value => { if (!controller.signal.aborted) { setSettings(value); setAutomatic(value.autoRefresh); setDailyLimit(value.dailyCallLimit); } }).catch(reason => { if (!controller.signal.aborted) setError(errorMessage(reason)); });
    return () => controller.abort();
  }, [showSettings, refreshKey]);
  useEffect(() => {
    if (!showSettings) return;
    const controller = new AbortController();
    const timer = setInterval(() => {
      if (document.hidden) return;
      // Refresh usage without resetting an unfinished edit to the maintenance policy.
      void summariesApi.settings(controller.signal).then(value => { if (!controller.signal.aborted) setSettings(value); }).catch(() => {});
    }, 5000);
    return () => { controller.abort(); clearInterval(timer); };
  }, [showSettings]);
  async function refresh() {
    setBusy('refresh'); setError('');
    try { setSummary(await summariesApi.refresh(node.id)); setExpanded(true); setRefreshKey(value => value + 1); }
    catch (reason) { setError(errorMessage(reason)); }
    finally { setBusy(''); }
  }
  async function saveSettings() {
    setBusy('settings'); setError('');
    try { const value = await summariesApi.updateSettings(automatic, dailyLimit); setSettings(value); setAutomatic(value.autoRefresh); setDailyLimit(value.dailyCallLimit); setRefreshKey(key => key + 1); }
    catch (reason) { setError(errorMessage(reason)); }
    finally { setBusy(''); }
  }
  const sources = nodes.flatMap(item => item.sources), findings = nodes.flatMap(item => item.findings);
  function references(statement: SummaryStatement) {
    return <div className="summary-references">{statement.findingIds.map(id => { const finding = findings.find(item => item.id === id); return finding && <button className="reference-chip" key={`finding:${id}`} onClick={() => onInspect({ kind: 'finding', id, nodeId: finding.nodeId })}><FileText size={13}/>Evidence<ArrowUpRight size={12}/></button>; })}{statement.sourceIds.map(id => { const source = sources.find(item => item.id === id); return source && <button className="reference-chip" key={`source:${id}`} onClick={() => onSource(source)}><BookOpen size={13}/>{source.title}</button>; })}{statement.nodeIds.filter(id => id !== node.id).map(id => { const topic = nodes.find(item => item.id === id); return topic && <button className="reference-chip" key={`topic:${id}`} onClick={() => onInspect({ kind: 'topic', id })}><GitBranch size={13}/>{topic.title}</button>; })}</div>;
  }
  const content = summary?.isFresh ? summary.content : null;
  return <section className="maintained-summary" aria-label="AI research summary">
    <div className="maintained-summary-heading"><div><Sparkles size={19}/><h3>{node.kind === 'workspace' ? 'Workspace research summary' : 'Research summary'}</h3></div><span className="outline-pill">{running && <LoaderCircle className="spin" size={13}/>} {summaryStatus(summary)}</span></div>
    <p className="summary-purpose">A maintained overview of this branch and its evidence. Chats can start here and retrieve the supporting records when they need detail.</p>
    {content ? <><p className="summary-overview">{content.overview}</p>{content.relevance && <p>{content.relevance}</p>}<button className="text-button summary-expand" aria-expanded={expanded} onClick={() => setExpanded(value => !value)}>{expanded ? 'Hide conclusions and questions' : 'Read conclusions, alternatives, and open questions'}<ChevronDown size={15}/></button>{expanded && <div className="summary-sections">{sections.map(([key, title]) => content[key].length > 0 && <section key={key}><h4>{title}</h4><ul>{content[key].map((statement, index) => <li key={index}><p>{statement.text}</p>{references(statement)}</li>)}</ul></section>)}</div>}</> : <p className="summary-empty">{running ? 'Atlas is preparing a summary of saved research. It will appear when the update completes.' : summary?.status === 'stale' ? 'The research changed. The old summary is withheld from chats until it is refreshed.' : summary?.status === 'failed' || summary?.status === 'paused' ? 'The last update did not finish. Read the original evidence or explicitly request another update.' : 'Create a summary to bring together what is established, competing approaches, and unresolved questions.'}</p>}
    {summary?.notice && <p className="field-hint">{summary.notice}</p>}
    {summary?.isFresh && <div className="summary-freshness">{summary.generatedAt && <time dateTime={summary.generatedAt}>Updated {serverDate(summary.generatedAt).toLocaleString()}</time>}<span>{summary.coverage.includedFindings} / {summary.coverage.totalFindings} findings · {summary.coverage.includedSources} / {summary.coverage.totalSources} sources · {summary.coverage.includedTopics} / {summary.coverage.totalTopics} topics</span>{summary.coverage.partial && <p>{summary.coverage.notice || 'This is a partial summary. Other saved evidence may change its conclusions.'}</p>}</div>}
    {summary?.lastRun?.error && <div className="inline-error" role="status">{summary.lastRun.error}</div>}
    {error && <div className="inline-error" role="alert">{error}<button className="text-button" onClick={() => setRefreshKey(value => value + 1)}>Reload summary status</button></div>}
    <div className="summary-controls"><button className="button secondary small" disabled={readOnly || !providerConfigured || !!busy || !!running || summary?.isFresh} onClick={() => void refresh()}>{busy === 'refresh' ? <LoaderCircle className="spin" size={15}/> : <RefreshCw size={15}/>}Update summary</button><span>Up to one model call. No new research.</span><button className="text-button" aria-expanded={showSettings} onClick={() => setShowSettings(value => !value)}><Settings2 size={15}/>Summary upkeep</button></div>
    {showSettings && <div className="summary-settings">{settings ? <><h4>Automatic upkeep for this workspace</h4><p>When enabled, Atlas batches changes, updates affected topics, and carries useful conclusions up the tree. This uses your selected provider and the separate limit below.</p><label className="summary-auto-toggle"><input type="checkbox" checked={automatic} disabled={readOnly || !!busy} onChange={event => setAutomatic(event.target.checked)}/><span>Keep research summaries updated automatically</span></label><div className="summary-limit"><label>Maximum summary calls per day<input aria-label="Maximum summary calls per day" type="number" min={1} max={50} step={1} value={dailyLimit} disabled={readOnly || !!busy} onChange={event => setDailyLimit(Number(event.target.value))}/></label><p><strong>{settings.callsUsedToday} / {settings.dailyCallLimit}</strong> used today · {settings.callsRemainingToday} remaining</p></div><p className="field-hint">{settings.notice} Failed attempts count toward the limit.</p><button className="button secondary small" disabled={readOnly || !!busy || !Number.isInteger(dailyLimit) || dailyLimit < 1 || dailyLimit > 50 || (automatic === settings.autoRefresh && dailyLimit === settings.dailyCallLimit)} onClick={() => void saveSettings()}>{busy === 'settings' && <LoaderCircle className="spin" size={15}/>}Save summary upkeep</button>{settings.recentRuns.length > 0 && <details className="summary-run-history"><summary>Recent summary calls</summary><ul>{settings.recentRuns.slice(0, 10).map(run => <li key={run.id}><div><strong>{nodes.find(item => item.id === run.nodeId)?.title || 'Research topic'}</strong><span>{run.status} · {run.automatic ? 'automatic' : 'requested'} · {serverDate(run.createdAt).toLocaleString()}</span></div><span>{run.inputTokens != null ? `${run.inputTokens.toLocaleString()} in` : 'Input not reported'} · {run.outputTokens != null ? `${run.outputTokens.toLocaleString()} out` : 'output not reported'}</span>{run.error && <p>{run.error}</p>}</li>)}</ul></details>}</> : <div className="chat-loading"><LoaderCircle className="spin" size={17}/>Loading summary settings…</div>}</div>}
  </section>;
}
