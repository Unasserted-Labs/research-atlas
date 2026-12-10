import { useState } from 'react';
import { ArrowUpRight, BookOpen, Check, ChevronDown, GitBranch, Lightbulb, MessageSquare, Play, Save, Scale, X } from 'lucide-react';
import { safeUrl, serverDate } from './api';
import { Modal } from './Dialogs';
import type { ChatMessage, ResearchNode, Source } from './types';
import type { DiscoveryConcept, DiscoveryEvidenceKind, DiscoverySource } from './discoveryApi';

const evidenceLabels: Record<DiscoveryEvidenceKind, string> = { webSupported: 'Uses web sources', savedEvidence: 'Uses saved evidence', generalExplanation: 'General explanation' };

interface DiscoveryProps {
  message: ChatMessage; nodes: ResearchNode[]; sources: Source[]; defaultNodeId: string; disabled: boolean;
  onPrompt: (text: string) => void; onDiscuss: (concept: DiscoveryConcept) => void;
  onAction: (concept: DiscoveryConcept, action: 'save' | 'investigate', nodeId?: string) => void;
  onSource: (source: DiscoverySource) => void; onSavedSource: (source: Source) => void; onSelect: (nodeId: string, evidence?: boolean) => void;
}

export function DiscoveryPanel(props: DiscoveryProps) {
  const { message, onSource } = props;
  const discovery = message.discovery;
  const [selected, setSelected] = useState<string | null>(null);
  if (!discovery) return null;
  const concept = discovery.concepts.find(item => item.id === selected);
  return <section className="conversation-discovery" aria-label="Conversation discoveries">
    {!!discovery.sources.length && <div className="discovery-source-references" aria-label="Sources used for this answer">{discovery.sources.filter(source => safeUrl(source.url)).map((source, index) => <button key={source.id} className="reference-chip" onClick={() => onSource(source)}><BookOpen size={14}/>{index + 1}. {source.title}<span>Web source</span></button>)}</div>}
    {!!discovery.concepts.length && <>
      <div className="discovery-heading"><Lightbulb size={16}/><span>Explore an idea</span><small>Open to explain, compare, or investigate</small></div>
      <div className="discovery-concept-references">{discovery.concepts.map(item => <button key={item.id} className={`discovery-concept-reference ${selected === item.id ? 'active' : ''}`} aria-expanded={selected === item.id} aria-controls={`concept-${message.id}-${item.id}`} onClick={() => setSelected(old => old === item.id ? null : item.id)}>{item.title}{item.saved && <Check size={14}/>}<ChevronDown size={14}/></button>)}</div>
      {concept && <DiscoveryConceptCard key={concept.id} {...props} concept={concept} onClose={() => setSelected(null)}/>}
    </>}
    {!!discovery.notices.length && <details className="discovery-notices"><summary>Answer context</summary>{discovery.notices.map((notice, index) => <p key={index}>{notice}</p>)}</details>}
  </section>;
}

function DiscoveryConceptCard({ message, concept, nodes, sources, defaultNodeId, disabled, onPrompt, onDiscuss, onAction, onSource, onSavedSource, onSelect, onClose }: DiscoveryProps & { concept: DiscoveryConcept; onClose: () => void }) {
  const [targetId, setTargetId] = useState(concept.relatedNodeId || defaultNodeId);
  const otherConcepts = message.discovery!.concepts.filter(item => item.id !== concept.id);
  const cited = message.discovery!.sources.filter(source => concept.sourceIds.includes(source.id) && safeUrl(source.url));
  const savedSources = sources.filter(source => concept.savedSourceIds.includes(source.id));
  const destination = nodes.find(node => node.id === targetId);
  const destinationTitle = destination?.kind === 'workspace' ? 'workspace knowledge' : destination?.title || 'this conversation’s knowledge';
  return <div className="discovery-concept-card" id={`concept-${message.id}-${concept.id}`}>
    <div className="discovery-concept-heading"><div><span>{evidenceLabels[concept.evidenceKind]}</span><h4>{concept.title}</h4></div><button className="icon-button" aria-label={`Close ${concept.title}`} onClick={onClose}><X size={16}/></button></div>
    <p>{concept.explanation}</p>{concept.whyItMatters && <p><strong>Why it matters here: </strong>{concept.whyItMatters}</p>}
    {concept.question && <p className="discovery-question">{concept.question}</p>}
    {(!!cited.length || !!savedSources.length) && <div className="message-citations">{cited.map(source => <button className="reference-chip" key={source.id} onClick={() => onSource(source)}><BookOpen size={13}/>{source.title}</button>)}{savedSources.map(source => <button className="reference-chip" key={source.id} onClick={() => onSavedSource(source)}><BookOpen size={13}/>{source.title}</button>)}</div>}
    <div className="discovery-conversation-actions">
      <button className="button secondary small" disabled={disabled} onClick={() => onPrompt(`Explain “${concept.title}” in the context of our current question. Describe the idea, where it is useful, its limitations, and a concrete example.`)}><MessageSquare size={14}/>Explain</button>
      <button className="button secondary small" disabled={disabled} onClick={() => onPrompt(`Compare “${concept.title}” with ${otherConcepts.length ? otherConcepts.slice(0, 5).map(item => `“${item.title}”`).join(', ') : 'the other plausible approaches to our question'}. Explain the tradeoffs, supporting evidence, uncertainties, and what small test could distinguish them. Keep this as a conversational comparison.`)}><Scale size={14}/>Compare</button>
      <button className="button secondary small" disabled={disabled} onClick={() => onDiscuss(concept)}><GitBranch size={14}/>Side discussion</button>
    </div>
    <details className="discovery-save-options"><summary>Keep this idea or investigate further<ChevronDown size={14}/></summary>
      {concept.saved ? <p className="discovery-action-result"><Check size={15}/>Saved as a finding.<button className="text-button" onClick={() => onSelect(concept.saved!.nodeId, true)}>Open saved evidence<ArrowUpRight size={13}/></button></p> : <div className="discovery-save-form"><label>Save finding under<select aria-label={`Save ${concept.title} under`} value={targetId} disabled={disabled} onChange={event => setTargetId(event.target.value)}>{nodes.filter(node => !node.archivedAt).map(node => <option key={node.id} value={node.id}>{node.kind === 'workspace' ? 'Workspace knowledge' : `${'— '.repeat(Math.min(node.depth, 5))}${node.title}`}</option>)}</select></label><button className="button secondary small" disabled={disabled} onClick={() => onAction(concept, 'save', targetId)}><Save size={14}/>Save finding</button><p className="field-hint">Keeps the explanation and its source pointers in {destinationTitle}.</p></div>}
      {concept.investigation ? <p className="discovery-action-result"><Check size={15}/>Investigation started.<button className="text-button" onClick={() => onSelect(concept.investigation!.nodeId)}>Open research topic<ArrowUpRight size={13}/></button></p> : <div className="discovery-investigation"><p>Ask Atlas to investigate this question: <strong>{concept.question || concept.title}</strong></p><p className="field-hint">Authorizes this research area. Atlas will use its existing topic where available, or create a branch for it.</p><button className="button primary small" disabled={disabled} onClick={() => onAction(concept, 'investigate')}><Play size={14}/>Investigate this idea</button></div>}
    </details>
  </div>;
}

export function DiscoverySourceDialog({ source, onClose }: { source: DiscoverySource; onClose: () => void }) {
  const url = safeUrl(source.url);
  return <Modal title="Conversation source" subtitle={source.title} onClose={onClose}>
    <div className="form-fields discovery-source-dialog"><span className="outline-pill">Returned by web search</span>{url && <a href={url} target="_blank" rel="noopener noreferrer" className="discovery-source-url">{source.url}<ArrowUpRight size={15}/></a>}<p>{source.excerpt || 'No source excerpt was returned.'}</p><p className="field-hint">Retrieved {serverDate(source.retrievedAt).toLocaleString()}. This source is saved with the conversation. Saving an idea makes its associated evidence available in the research map.</p><p className="field-hint">A web source supports further inspection; the citation alone does not establish that every claim is correct.</p></div>
    <footer className="modal-footer"><button className="button secondary" onClick={onClose}>Done</button></footer>
  </Modal>;
}
