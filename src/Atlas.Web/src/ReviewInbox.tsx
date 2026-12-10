import { useEffect, useState } from 'react';
import { ArrowUpRight, Check, ChevronDown, Inbox, LoaderCircle, MessageSquare } from 'lucide-react';
import { Modal } from './Dialogs';
import { errorMessage } from './api';
import { WaitingAge } from './Conversations';
import ProposalQueue from './ProposalQueue';
import type { ProposalDecision } from './ProposalQueue';
import { campaignsApi } from './campaignsApi';
import type { CampaignDetail, CampaignScope, ResearchCampaign } from './campaignsApi';
import type { Conversation } from './conversationsApi';
import type { Proposal, ResearchNode } from './types';

export function ReviewInbox({ campaigns, proposals, nodes, readOnly, busy, agentPending, onClose, onScope, onChanged, onDiscuss, onInspectProposal, onDecision, onSelect, onConversation, onAgents }: {
  campaigns: ResearchCampaign[]; proposals: Proposal[]; nodes: ResearchNode[]; readOnly: boolean; busy: string | null; agentPending: number;
  onClose: () => void; onScope: (scopeId: string) => void; onChanged: (detail: CampaignDetail) => void; onDiscuss: (conversation: Conversation) => void;
  onInspectProposal: (proposal: Proposal) => void; onDecision: (proposal: Proposal, decision: ProposalDecision) => void; onSelect: (id: string) => void;
  onConversation: (id: string, messageId?: string | null) => void; onAgents: () => void;
}) {
  const [details, setDetails] = useState<CampaignDetail[]>([]), [loading, setLoading] = useState(true), [error, setError] = useState(''), [working, setWorking] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    Promise.allSettled(campaigns.map(campaign => campaignsApi.detail(campaign.id, controller.signal))).then(results => {
      if (controller.signal.aborted) return;
      setDetails(results.flatMap(result => result.status === 'fulfilled' ? [result.value] : []));
      if (results.some(result => result.status === 'rejected')) setError('Some research could not be loaded. Close and reopen review to try again.');
      setLoading(false);
    });
    return () => controller.abort();
  }, [campaigns.map(item => `${item.id}:${item.version}:${item.status}:${item.updatedAt}`).join('|')]);
  const areas = details.flatMap(detail => detail.scopes.filter(scope => scope.objectiveVersion === detail.campaign.version).map(scope => ({ scope, detail })));
  async function decide(detail: CampaignDetail, scope: CampaignScope, decision: 'approve'|'reject'|'defer') {
    setWorking(scope.id); setError('');
    try { const updated = await campaignsApi.decide(detail.campaign.id, scope.id, decision); setDetails(old => old.map(item => item.campaign.id === updated.campaign.id ? updated : item)); onChanged(updated); }
    catch (reason) { setError(errorMessage(reason)); }
    finally { setWorking(''); }
  }
  function area({ scope, detail }: {scope: CampaignScope; detail: CampaignDetail}) {
    const finished=['concluded','needsExperiment','noProgress','cancelled'].includes(detail.campaign.status);
    return <article key={scope.id} className="inline-research-approval"><button className="approval-title text-button" onClick={() => onScope(scope.id)}><strong>{scope.title}</strong><ArrowUpRight size={14}/></button><p>{scope.expectedOutcome || scope.question}</p><WaitingAge proposal={{status:scope.status,createdAt:scope.createdAt,statusChangedAt:scope.decidedAt}}/><div className="inline-approval-actions"><button className="button primary small" disabled={readOnly || finished || !!working || !!busy} onClick={() => void decide(detail,scope,'approve')}><Check size={14}/>Approve</button><button className="button secondary small" disabled={readOnly || !!working} onClick={async () => { setWorking(scope.id); try { onDiscuss(await campaignsApi.discuss(detail.campaign.id,scope.id)); } catch(reason) { setError(errorMessage(reason)); } finally { setWorking(''); } }}><MessageSquare size={14}/>Discuss</button>{scope.status !== 'deferred' && <button className="text-button" disabled={readOnly || finished || !!working} onClick={() => void decide(detail,scope,'defer')}>Later</button>}<button className="text-button" disabled={readOnly || finished || !!working} onClick={() => void decide(detail,scope,'reject')}>Reject</button><button className="text-button" onClick={() => onScope(scope.id)}>Why this area?</button>{finished&&<button className="text-button" onClick={()=>onConversation(detail.campaign.conversationId)}>Open research chat<ArrowUpRight size={14}/></button>}</div></article>;
  }
  return <Modal title="Needs review" subtitle="Approve new directions, ask why they matter, or save them for later." onClose={onClose} wide><div className="review-inbox"><div className="review-inbox-intro"><Inbox size={21}/><p>Atlas continues routine work inside approved areas. These decisions expand what it can investigate.</p></div>{error && <div className="inline-error" role="alert">{error}</div>}{loading && <p className="loading-row"><LoaderCircle size={17} className="spin"/>Loading research areas…</p>}{areas.filter(item => item.scope.status === 'pending' && !['concluded','needsExperiment','noProgress','cancelled'].includes(item.detail.campaign.status)).map(area)}{!loading && !areas.some(item => item.scope.status === 'pending' && !['concluded','needsExperiment','noProgress','cancelled'].includes(item.detail.campaign.status)) && !proposals.some(item => item.status === 'pending') && <p className="note-card">No new research areas are waiting for a decision.</p>}{areas.some(item => item.scope.status === 'deferred') && <details className="saved-research-areas"><summary>Saved for later <span>{areas.filter(item => item.scope.status === 'deferred').length}</span><ChevronDown size={15}/></summary>{areas.filter(item => item.scope.status === 'deferred').map(area)}</details>}{proposals.length > 0 && <ProposalQueue proposals={proposals} nodes={nodes} busy={busy} readOnly={readOnly} onDecision={onDecision} onSelect={onSelect} onInspect={onInspectProposal} onConversation={onConversation}/>}<button className="button secondary small" onClick={onAgents}>Coding agent submissions{agentPending > 0 ? ` · ${agentPending} awaiting review` : ''}<ArrowUpRight size={14}/></button></div><footer className="modal-footer"><button className="button secondary" onClick={onClose}>Back to research</button></footer></Modal>;
}
