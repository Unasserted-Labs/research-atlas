import { useEffect, useState } from 'react';
import { ArrowUpRight, BookOpen, ChevronDown, FileText, GitBranch, LoaderCircle, Sparkles } from 'lucide-react';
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
const summariesApi = { read: (nodeId: string, signal?: AbortSignal) => request<SummaryView>(`/summaries/${nodeId}`, { signal }) };
const sections: [keyof Omit<SummaryContent, 'overview' | 'relevance'>, string][] = [
  ['establishedKnowledge', 'Established knowledge'], ['currentConclusions', 'Current conclusions'], ['candidateApproaches', 'Candidates still in play'],
  ['rejectedApproaches', 'Rejected approaches'], ['openQuestions', 'Open questions'], ['dependencies', 'Dependencies'], ['uncertainties', 'Uncertainty and conflicting evidence'],
];
function summaryStatus(value: SummaryView | null) {
  if (!value) return 'Loading';
  if (value.isFresh) return 'Current';
  return ({ missing: 'Not summarized yet', stale: 'Needs refresh', queued: 'Queued', running: 'Updating', failed: 'Update failed', paused: 'Paused' } as Record<string, string>)[value.status] || value.status;
}

export function ResearchSummary({ node, nodes, version, onInspect, onSource }: {
  node: ResearchNode; nodes: ResearchNode[]; readOnly: boolean; providerConfigured: boolean; version: string | number;
  onInspect: (selection: KnowledgeSelection) => void; onSource: (source: Source) => void;
}) {
  const [summary, setSummary] = useState<SummaryView | null>(null);
  const [error, setError] = useState(''), [expanded, setExpanded] = useState(false), [refreshKey, setRefreshKey] = useState(0);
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
  const sources = nodes.flatMap(item => item.sources), findings = nodes.flatMap(item => item.findings);
  function references(statement: SummaryStatement) {
    return <div className="summary-references">{statement.findingIds.map(id => { const finding = findings.find(item => item.id === id); return finding && <button className="reference-chip" key={`finding:${id}`} onClick={() => onInspect({ kind: 'finding', id, nodeId: finding.nodeId })}><FileText size={13}/>Evidence<ArrowUpRight size={12}/></button>; })}{statement.sourceIds.map(id => { const source = sources.find(item => item.id === id); return source && <button className="reference-chip" key={`source:${id}`} onClick={() => onSource(source)}><BookOpen size={13}/>{source.title}</button>; })}{statement.nodeIds.filter(id => id !== node.id).map(id => { const topic = nodes.find(item => item.id === id); return topic && <button className="reference-chip" key={`topic:${id}`} onClick={() => onInspect({ kind: 'topic', id })}><GitBranch size={13}/>{topic.title}</button>; })}</div>;
  }
  const content = summary?.isFresh ? summary.content : null;
  return <section className="maintained-summary" aria-label="AI research summary">
    <div className="maintained-summary-heading"><div><Sparkles size={19}/><h3>{node.kind === 'workspace' ? 'Workspace research summary' : 'Research summary'}</h3></div><span className="outline-pill">{running && <LoaderCircle className="spin" size={13}/>} {summaryStatus(summary)}</span></div>
    <p className="summary-purpose">A maintained overview of this branch and its evidence. Chats can start here and retrieve the supporting records when they need detail.</p>
    {content ? <><p className="summary-overview">{content.overview}</p>{content.relevance && <p>{content.relevance}</p>}<button className="text-button summary-expand" aria-expanded={expanded} onClick={() => setExpanded(value => !value)}>{expanded ? 'Hide conclusions and questions' : 'Read conclusions, alternatives, and open questions'}<ChevronDown size={15}/></button>{expanded && <div className="summary-sections">{sections.map(([key, title]) => content[key].length > 0 && <section key={key}><h4>{title}</h4><ul>{content[key].map((statement, index) => <li key={index}><p>{statement.text}</p>{references(statement)}</li>)}</ul></section>)}</div>}</> : <p className="summary-empty">{running ? 'Atlas is preparing a summary of saved research. It will appear when the update completes.' : summary?.status === 'stale' ? 'The research changed. The old summary is withheld from chats until it is refreshed.' : summary?.status === 'failed' || summary?.status === 'paused' ? 'The last update did not finish. Read the original evidence while Atlas maintains research memory.' : 'Atlas prepares summaries of established knowledge, competing approaches, and unresolved questions when automatic research memory is enabled in Settings.'}</p>}
    {summary?.notice && <p className="field-hint">{summary.notice}</p>}
    {summary?.isFresh && <div className="summary-freshness">{summary.generatedAt && <time dateTime={summary.generatedAt}>Updated {serverDate(summary.generatedAt).toLocaleString()}</time>}<span>{summary.coverage.includedFindings} / {summary.coverage.totalFindings} findings · {summary.coverage.includedSources} / {summary.coverage.totalSources} sources · {summary.coverage.includedTopics} / {summary.coverage.totalTopics} topics</span>{summary.coverage.partial && <p>{summary.coverage.notice || 'This is a partial summary. Other saved evidence may change its conclusions.'}</p>}</div>}
    {summary?.lastRun?.error && <div className="inline-error" role="status">{summary.lastRun.error}</div>}
    {error && <div className="inline-error" role="alert">{error}<button className="text-button" onClick={() => setRefreshKey(value => value + 1)}>Reload summary status</button></div>}
  </section>;
}
