import { useEffect, useRef, useState } from 'react';
import { ArrowUpRight, Check, ChevronRight, Clock3, GitBranch, Inbox, LoaderCircle, MessageSquare, RotateCcw, Sparkles, X } from 'lucide-react';
import type { Proposal, ResearchNode } from './types';
import { WaitingAge } from './Conversations';

export type ProposalDecision = 'approve' | 'reject' | 'defer' | 'pending';
const queueLabels: Record<Proposal['status'], string> = { pending: 'Awaiting review', deferred: 'Saved for later', approved: 'Approved', rejected: 'Rejected' };
interface ProposalActions {
  nodes: ResearchNode[]; busy: string | null; readOnly: boolean;
  onDecision: (proposal: Proposal, decision: ProposalDecision) => void;
  onSelect: (id: string) => void;
  onInspect?: (proposal: Proposal) => void;
  onConversation?: (nodeId: string, messageId?: string | null) => void;
}

export function ProposalCard({ proposal, compact = false, nodes, busy, readOnly, onDecision, onSelect, onConversation, onInspect }: ProposalActions & { proposal: Proposal; compact?: boolean }) {
  const parent = nodes.find(node => node.id === proposal.parentNodeId);
  const origin = nodes.find(node => node.id === proposal.originConversationNodeId);
  const [expanded, setExpanded] = useState(!compact);
  const explanation = proposal.topicExplanation || '';
  return <article className={`proposal-card ${proposal.status} ${compact ? 'inline-proposal' : ''}`} data-proposal-id={proposal.id}>
    <div className="proposal-origin"><span><GitBranch size={15}/>{parent?.title || 'Research topic'}<ChevronRight size={13}/></span><span className={`proposal-status ${proposal.status}`}>{queueLabels[proposal.status]}</span></div>
    {proposal.origin === 'inferred' && <span className="followup-origin">Analyst suggestion · inferred from imported research</span>}
    {proposal.origin === 'source' && <span className="followup-origin">Open question from the imported source</span>}
    {proposal.origin === 'externalAgent' && <span className="followup-origin">Suggested by a connected agent</span>}
    <h3>{onInspect ? <button className="proposal-title-link" onClick={() => onInspect(proposal)}>{proposal.title}<ArrowUpRight size={16}/></button> : proposal.title}</h3><WaitingAge proposal={proposal}/>
    {explanation && <p className="proposal-explanation">{explanation}</p>}
    <div className="proposal-investigation"><span>Investigation question</span><p className="proposal-question">{proposal.question}</p></div>
    {compact && <button type="button" className="text-button proposal-detail-toggle" aria-expanded={expanded} onClick={() => setExpanded(value => !value)}>{expanded ? 'Hide reasoning' : 'Why this topic?'}<ChevronRight className={expanded ? 'rotate-down' : ''} size={14}/></button>}
    {expanded && <div className="proposal-reasoning">
      {proposal.priority && <section><h4>Suggested priority</h4><p>{({1:"Highest",2:"High",3:"Normal",4:"Lower",5:"Optional / later"} as Record<number,string>)[proposal.priority] || "Normal"}</p></section>}
      {proposal.parentRelevance && <section><h4>Why it belongs here</h4><p>{proposal.parentRelevance}</p></section>}
      {proposal.evidenceGap && <section><h4>What we still need to know</h4><p>{proposal.evidenceGap}</p></section>}
      {proposal.expectedOutcome && <section><h4>What researching it could produce</h4><p>{proposal.expectedOutcome}</p></section>}
      {proposal.rationale && <div className="proposal-rationale"><Sparkles size={16}/><p>{proposal.rationale}</p></div>}
    </div>}
    {origin && onConversation && <button type="button" className="proposal-origin-link text-button" onClick={() => onConversation(proposal.originConversationId || origin.id, proposal.originMessageId)}><MessageSquare size={14}/>{proposal.originMessageId ? 'Original request' : 'Originating conversation'} · {origin.title}<ArrowUpRight size={13}/></button>}
    {onInspect && <button className="text-button proposal-discuss-link" onClick={() => onInspect(proposal)}><MessageSquare size={14}/>Inspect or discuss</button>}
    {['pending', 'deferred'].includes(proposal.status) ? <div className="proposal-actions">
      <button className="button small approve-button" disabled={!!busy || readOnly} onClick={() => onDecision(proposal, 'approve')}>{busy === proposal.id ? <LoaderCircle size={15} className="spin"/> : <Check size={16}/>}Approve research</button>
      {proposal.status === 'pending' ? <button className="button small subtle-button" disabled={!!busy || readOnly} onClick={() => onDecision(proposal, 'defer')}><Clock3 size={16}/>Save for later</button> : <button className="button small subtle-button" disabled={!!busy || readOnly} onClick={() => onDecision(proposal, 'pending')}><RotateCcw size={15}/>Return to review</button>}
      <button className="button small reject-button" disabled={!!busy || readOnly} onClick={() => onDecision(proposal, 'reject')}><X size={15}/>Reject</button>
    </div> : proposal.nodeId ? <button className="text-button" onClick={() => onSelect(proposal.nodeId!)}>Open research branch<ArrowUpRight size={15}/></button> : proposal.status === 'rejected' ? <button className="text-button" disabled={!!busy || readOnly} onClick={() => onDecision(proposal, 'pending')}><RotateCcw size={14}/>Return to review</button> : null}
  </article>;
}

export default function ProposalQueue({ proposals, focusedId, ...actions }: ProposalActions & { proposals: Proposal[]; focusedId?: string | null }) {
  const [queue, setQueue] = useState<Proposal['status']>(() => proposals.find(proposal => proposal.id === focusedId)?.status || 'pending');
  const handledFocus = useRef<string | null>(null);
  const container = useRef<HTMLDivElement>(null);
  useEffect(() => { if (!focusedId || handledFocus.current === focusedId) return; const focused = proposals.find(item => item.id === focusedId); if (!focused) return; if (queue !== focused.status) { setQueue(focused.status); return; } handledFocus.current = focusedId; const frame = requestAnimationFrame(() => { const card = [...(container.current?.querySelectorAll<HTMLElement>('[data-proposal-id]') || [])].find(element => element.dataset.proposalId === focusedId); card?.scrollIntoView({block:'center',behavior:'instant'}); }); return () => cancelAnimationFrame(frame); }, [focusedId, proposals, queue]);
  const visible = proposals.filter(proposal => proposal.status === queue);
  return <div className="approval-view" ref={container}><div className="section-heading"><div><span className="tiny-eyebrow">YOU CHOOSE THE DIRECTION</span><h2>Research proposals</h2></div></div>
    <p className="section-description">Understand each topic, why it matters to this branch, and what a bounded investigation could add. Approving a proposal starts its research.</p>
    <div className="queue-tabs" role="tablist" aria-label="Proposal queues">{(['pending', 'deferred', 'approved', 'rejected'] as const).map(status => <button key={status} role="tab" aria-selected={queue === status} className={queue === status ? 'active' : ''} onClick={() => setQueue(status)}>{queueLabels[status]}<span>{proposals.filter(proposal => proposal.status === status).length}</span></button>)}</div>
    <div className="proposals-list">{visible.map(proposal => <ProposalCard key={proposal.id} proposal={proposal} {...actions}/>)}</div>
    {visible.length === 0 && <div className="empty-state"><Inbox size={31}/><h3>{queue === 'pending' ? 'You’re all caught up.' : queue === 'deferred' ? 'Nothing saved for later.' : queue === 'approved' ? 'No approved proposals yet.' : 'No rejected proposals.'}</h3><p>{queue === 'deferred' ? 'Save a proposal when you want to revisit it without leaving it in the review queue.' : 'Proposals stay organized here as you make decisions.'}</p></div>}
  </div>;
}
