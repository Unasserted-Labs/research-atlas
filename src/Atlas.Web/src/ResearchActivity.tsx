import { useCallback, useEffect, useRef, useState } from 'react';
import { ArrowUpRight, BookOpen, CheckCircle2, ChevronDown, Clock3, FileText, GitBranch, Inbox, LoaderCircle, MessageSquare, RotateCcw, Search, Sparkles, Square, X } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { api, errorMessage, safeUrl, serverDate } from './api';
import { conversationsApi } from './conversationsApi';
import { Modal } from './Dialogs';
import { ProposalCard } from './ProposalQueue';
import type { ProposalDecision } from './ProposalQueue';
import type { SourceSelection } from './ImportResearch';
import type { Proposal, ProviderInfo, ResearchActivity, ResearchJob, ResearchNode } from './types';

export function useResearchActivity(nodeId: string, version: string, conversationId?: string | null) {
  const [events, setEvents] = useState<ResearchActivity[]>([]);
  const [error, setError] = useState('');
  const controller = useRef<AbortController | null>(null);
  const sequence = useRef(0);
  const refresh = useCallback(async () => {
    const signal = controller.current?.signal;
    if (!signal || signal.aborted) return;
    const serial = ++sequence.current;
    try { const result = conversationId === null ? [] : conversationId ? await conversationsApi.activity(conversationId, signal) : await api.activity(nodeId, signal); if (!signal.aborted && serial === sequence.current) { setEvents(result); setError(''); } }
    catch (reason) { if (!signal.aborted && serial === sequence.current) setError(errorMessage(reason)); }
  }, [nodeId, conversationId]);
  useEffect(() => {
    const active = new AbortController(); controller.current = active;
    let refreshing = false;
    const refreshVisible = async () => { if (document.hidden || refreshing) return; refreshing = true; await refresh(); refreshing = false; };
    void refresh();
    const interval = setInterval(() => void refreshVisible(), 3000);
    document.addEventListener('visibilitychange', refreshVisible);
    return () => { active.abort(); clearInterval(interval); document.removeEventListener('visibilitychange', refreshVisible); };
  }, [refresh, version]);
  return { events, error, refresh };
}

const eventLabels: Record<string, string> = {
  requested: 'Research requested', proposed: 'Topics proposed', approved: 'Research approved', deferred: 'Saved for later',
  pending: 'Returned to review', rejected: 'Proposal rejected', queued: 'Research queued', running: 'Research in progress',
  completed: 'Research completed', failed: 'Research needs attention', cancelled: 'Research cancelled',
};
function ActivityIcon({ kind, active = true }: { kind: string; active?: boolean }) {
  return active && (kind === 'running' || kind === 'queued') ? <LoaderCircle size={16} className="spin"/> : kind === 'completed' || kind === 'approved' ? <CheckCircle2 size={16}/> : kind === 'failed' || kind === 'rejected' ? <X size={16}/> : kind === 'proposed' ? <Inbox size={16}/> : kind === 'cancelled' ? <Square size={14}/> : kind === 'requested' ? <Search size={16}/> : <Clock3 size={16}/>;
}
interface ActivityActions {
  nodes: ResearchNode[]; proposals: Proposal[]; busy: string | null; readOnly: boolean;
  onSelect: (id: string, evidence?: boolean) => void;
  onDecision: (proposal: Proposal, decision: ProposalDecision) => void;
  onConversation: (nodeId: string, messageId?: string | null) => void;
  onSource?: (source: SourceSelection) => void;
  onInspect?: (proposal: Proposal) => void;
}

export function ResearchResults({ findingIds = [], sourceIds = [], nodeIds = [], proposalIds = [], nodes, onSelect, onSource }: {
  findingIds?: string[]; sourceIds?: string[]; nodeIds?: string[]; proposalIds?: string[];
  nodes: ResearchNode[]; onSelect: (id: string, evidence?: boolean) => void; onSource?: (source: SourceSelection) => void;
  onInspect?: (proposal: Proposal) => void;
}) {
  const findings = nodes.flatMap(node => node.findings).filter(finding => findingIds.includes(finding.id));
  const allSources = nodes.flatMap(node => node.sources);
  const sources = allSources.filter(source => sourceIds.includes(source.id));
  if (!findingIds.length && !sourceIds.length && !nodeIds.length && !proposalIds.length) return null;
  return <details className="research-results"><summary><FileText size={14}/><span>{[findingIds.length && `${findingIds.length} new ${findingIds.length === 1 ? 'finding' : 'findings'}`, sourceIds.length && `${sourceIds.length} new ${sourceIds.length === 1 ? 'source' : 'sources'}`, nodeIds.length && `${nodeIds.length} new ${nodeIds.length === 1 ? 'topic' : 'topics'}`, proposalIds.length && `${proposalIds.length} proposals`].filter(Boolean).join(' · ')}</span><ChevronDown size={14}/></summary>
    <div className="research-results-content">
      {findings.map(finding => <section className="activity-finding" key={finding.id}><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{finding.text}</ReactMarkdown></div><div className="activity-finding-citations">{finding.sourceIds.map(id => { const source = allSources.find(item => item.id === id); if (!source) return null; return source.origin === 'importedMarkdown' && source.importId && onSource ? <button key={id} className="text-button" onClick={() => onSource({importId:source.importId!,fileName:source.title,startLine:source.startLine,endLine:source.endLine})}><FileText size={13}/>Original · {source.title}</button> : <a key={id} href={safeUrl(source.url)} target="_blank" rel="noopener noreferrer"><BookOpen size={13}/>{source.title}{['importedCitation','externalAgent'].includes(source.origin||'') && <span>Unverified pointer</span>}<ArrowUpRight size={12}/></a>; })}</div><button className="text-button" onClick={() => onSelect(finding.nodeId, true)}>Open evidence<ArrowUpRight size={13}/></button></section>)}
      {sources.map(source => source.origin === 'importedMarkdown' && source.importId && onSource ? <button key={source.id} className="text-button activity-source" onClick={() => onSource({ importId: source.importId!, fileName: source.title, startLine: source.startLine, endLine: source.endLine })}><FileText size={14}/>Original · {source.title}</button> : <a key={source.id} className="activity-source" href={safeUrl(source.url)} target="_blank" rel="noopener noreferrer"><BookOpen size={14}/>{source.title}{['importedCitation', 'externalAgent'].includes(source.origin || '') && <span>Unverified pointer</span>}<ArrowUpRight size={13}/></a>)}
      {nodeIds.map(id => { const node = nodes.find(candidate => candidate.id === id); return node && <button key={id} className="text-button" onClick={() => onSelect(id)}><GitBranch size={14}/>{node.title}<ArrowUpRight size={13}/></button>; })}
      {!!proposalIds.length && <p className="field-hint">A proposal starts research only after you approve it.</p>}
    </div>
  </details>;
}

export function ResearchActivityCard({ event, jobs, ...actions }: ActivityActions & { event: ResearchActivity; jobs: ResearchJob[] }) {
  const job = jobs.find(item => item.id === event.jobId);
  const isAssessment = job?.kind === 'assessment';
  const relatedProposals = ['proposed','completed'].includes(event.kind) ? actions.proposals.filter(proposal => event.proposalIds.includes(proposal.id)) : [];
  const topic = actions.nodes.find(node => node.id === event.researchNodeId);
  const label = (event.kind === 'running' && job?.status !== 'running' ? 'Research started' : eventLabels[event.kind] || event.kind).replace(/^Research(?= (requested|queued|in progress|completed|needs attention|cancelled))/, isAssessment ? 'Knowledge assessment' : 'Research');
  return <section className={`conversation-activity ${event.kind}`} data-activity-id={event.id} data-message-id={`activity:${event.id}`} aria-label={label}>
    <div className="conversation-activity-heading"><span className="conversation-activity-icon"><ActivityIcon kind={event.kind} active={job?.status === event.kind}/></span><strong>{label}</strong><time dateTime={event.createdAt}>{serverDate(event.createdAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}</time></div>
    <div className="activity-summary markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{event.summary}</ReactMarkdown></div>
    {event.kind === 'completed' && job?.contextTruncated && <p className="field-hint">This run used a bounded selection of saved knowledge. Narrow the scope for a more focused review.</p>}
    <ResearchResults findingIds={event.findingIds} sourceIds={event.sourceIds} nodeIds={event.nodeIds} proposalIds={event.kind === 'completed' ? event.proposalIds : []} {...actions}/>
    {relatedProposals.length > 0 && <div className="activity-proposals">{relatedProposals.map(proposal => <ProposalCard key={proposal.id} proposal={proposal} compact {...actions}/>)}</div>}
    <div className="activity-links">
      {topic && topic.id !== event.conversationNodeId && <button className="text-button" onClick={() => actions.onSelect(topic.id, event.kind === 'completed')}><GitBranch size={13}/>{topic.title}<ArrowUpRight size={13}/></button>}
      {event.originMessageId && event.originConversationNodeId && <button className="text-button" onClick={() => actions.onConversation(event.originConversationId || event.originConversationNodeId!, event.originMessageId)}><MessageSquare size={13}/>Original request<ArrowUpRight size={13}/></button>}
    </div>
  </section>;
}

export function ResumeResearchDialog({ node, provider, onClose, onQueued }: { node: ResearchNode; provider: ProviderInfo; onClose: () => void; onQueued: (job: ResearchJob) => void }) {
  const [objective, setObjective] = useState('');
  const [busy, setBusy] = useState(false), [error, setError] = useState('');
  const requestId = useRef(crypto.randomUUID());
  return <Modal title="Resume research" subtitle={`Pick up the work in ${node.kind === 'workspace' ? 'this workspace' : node.title}.`} onClose={() => { if (!busy) onClose(); }}>
    <form onSubmit={async event => { event.preventDefault(); if (busy) return; setBusy(true); setError(''); try { onQueued(await api.assess(node.id, objective.trim() || undefined, requestId.current)); } catch (reason) { setError(errorMessage(reason)); setBusy(false); } }}>
      <div className="form-fields"><div className="resume-explainer"><span><RotateCcw size={22}/></span><div><h3>Review what is already known.</h3><p>Atlas will assess saved findings, decisions, and open questions, then suggest useful next investigations. You choose which proposals to approve.</p></div></div>
        <label>What should the assessment focus on?<textarea data-autofocus aria-label="Assessment objective" rows={4} value={objective} onChange={event => { setObjective(event.target.value); requestId.current = crypto.randomUUID(); }} disabled={busy} maxLength={8000} placeholder="Optional: identify the strongest next step, revisit a blocker, or compare unresolved approaches."/><span className="field-hint">Leave blank to use this scope’s research question.</span></label>
        <div className="note-card"><BookOpen size={18}/><p>This action reviews saved knowledge. It does not search the web or run suggested follow-up research.</p></div>
        {provider.mode === 'demo' && <div className="import-demo-note"><span className="provider-dot demo"/><p>Demo mode produces an illustrative assessment. Connect a live model for analysis of your saved research.</p></div>}
        {error && <div className="inline-error" role="alert">{error}</div>}
      </div><footer className="modal-footer"><button type="button" className="button subtle-button" disabled={busy} onClick={onClose}>Cancel</button><button className="button primary" disabled={busy || !provider.configured}>{busy ? <LoaderCircle size={15} className="spin"/> : <Sparkles size={15}/>}Assess saved research</button></footer>
    </form>
  </Modal>;
}

export function ResearchRunsView({ jobs, nodes, busy, readOnly, onSelect, onConversation, onSource, onCancel, onReview }: {
  jobs: ResearchJob[]; nodes: ResearchNode[]; busy: string | null; readOnly: boolean;
  onSelect: (id: string, evidence?: boolean) => void; onConversation: (nodeId: string, messageId?: string | null) => void;
  onSource: (source: SourceSelection) => void; onCancel: (job: ResearchJob) => void; onReview: (id?: string) => void;
}) {
  return <div className="activity-view"><div className="section-heading"><div><span className="tiny-eyebrow">RESEARCH IN THIS SCOPE</span><h2>Research in motion</h2></div><span className="outline-pill">{jobs.filter(job => ['queued', 'running'].includes(job.status)).length} active</span></div><p className="section-description">Follow each approved run from its original request to the evidence and proposals it produces.</p>
    <div className="activity-list">{[...jobs].sort((a, b) => b.createdAt.localeCompare(a.createdAt)).map(job => {
      const node = nodes.find(candidate => candidate.id === job.nodeId);
      const assessment = job.kind === 'assessment';
      const labels = { queued: 'Waiting to start', running: assessment ? 'Reviewing saved knowledge' : 'Exploring sources', completed: assessment ? 'Knowledge assessment completed' : 'Research completed', failed: 'Stopped with an error', cancelled: 'Cancelled' };
      const reused = (job.reusedFindingIds?.length || 0) + (job.reusedSourceIds?.length || 0) + (job.reusedNodeIds?.length || 0) + (job.reusedProposalIds?.length || 0);
      return <article className={`activity-item research-run-card ${job.status}`} key={job.id}><span className="activity-icon"><ActivityIcon kind={job.status}/></span><div className="research-run-main"><div className="research-run-title"><button onClick={() => onSelect(job.nodeId, job.status === 'completed')}>{node?.title || 'Research topic'}<ArrowUpRight size={13}/></button><span className="outline-pill">{assessment ? 'Saved-knowledge assessment' : 'Research run'}</span></div><span>{labels[job.status]} · {job.provider}</span><small>{serverDate(job.createdAt).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })}</small>
        {!job.goalId && <p className="field-hint legacy-run-note">This older run has no recorded original request or exact result changes.</p>}
        {job.summary && <div className="markdown research-run-summary"><ReactMarkdown remarkPlugins={[remarkGfm]}>{job.summary}</ReactMarkdown></div>}
        {job.error && <p className="job-error">{job.error}</p>}
        {job.contextTruncated && <p className="field-hint">The scope exceeded the context budget; this run used a bounded selection of saved knowledge.</p>}
        <ResearchResults findingIds={job.newFindingIds} sourceIds={job.newSourceIds} nodeIds={job.newNodeIds} proposalIds={job.proposalIds} nodes={nodes} onSelect={onSelect} onSource={onSource}/>
        {reused > 0 && <p className="field-hint">{reused} existing research {reused === 1 ? 'item was' : 'items were'} reused without adding duplicate records.</p>}
        <div className="activity-links">{job.originConversationNodeId && <button className="text-button" onClick={() => onConversation(job.originConversationNodeId!, job.originMessageId)}><MessageSquare size={14}/>{job.originMessageId ? 'Original request' : 'Originating conversation'}<ArrowUpRight size={13}/></button>}{!!job.proposalIds?.length && <button className="text-button" onClick={() => onReview(job.proposalIds?.[0])}><Inbox size={14}/>Review proposed next topics<ArrowUpRight size={13}/></button>}</div>
      </div>{['queued', 'running'].includes(job.status) && <button className="button small subtle-button" disabled={!!busy || readOnly} onClick={() => onCancel(job)}><Square size={12}/>Stop</button>}</article>;
    })}</div>
    {jobs.length === 0 && <div className="empty-state"><Search size={30}/><h3>Ready when you are.</h3><p>Start a research run, approve a proposal, or resume saved research to see its progress here.</p></div>}
  </div>;
}
