import { useEffect, useRef, useState } from 'react';
import { ArrowUp, ArrowUpRight, BookOpen, Copy, FileText, LoaderCircle, MessageSquare, RotateCcw, ShieldCheck } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { Modal } from './Dialogs';
import { ProposalCard } from './ProposalQueue';
import type { ProposalDecision } from './ProposalQueue';
import type { Proposal, ResearchNode, Source } from './types';
import type { Conversation } from './conversationsApi';
import { conversationsApi, copyText, messageMarkdown } from './conversationsApi';
import { errorMessage, safeUrl, serverDate } from './api';
import type { SourceSelection } from './ImportResearch';
import { MAX_MESSAGE_CHARACTERS } from './contextApi';
import { forgetChatDraft, readChatDraft, rememberChatDraft } from './chatDrafts';
import { conversationExecutionsApi } from './conversationExecutionsApi';
import { useConversationExecution } from './useConversationExecution';
import { ActiveConversationExecution, ConversationAttemptHistory } from './ConversationExecution';

export function ProposalInspector({ proposal, nodes, busy, readOnly, configured, onClose, onDecision, onSelect, onOpenChat, onConversation }: { proposal: Proposal; nodes: ResearchNode[]; busy: string | null; readOnly: boolean; configured: boolean; onClose: () => void; onDecision: (proposal: Proposal, decision: ProposalDecision) => void; onSelect: (id: string) => void; onOpenChat: (conversation: Conversation) => void; onConversation: (id: string, messageId?: string | null) => void }) {
  const [tab, setTab] = useState<'review' | 'discussion'>('review');
  const [conversation, setConversation] = useState<Conversation | null>(null);
  const executionState = useConversationExecution(conversation?.id || null);
  const { messages, executions, active: activeExecution } = executionState;
  const workspaceId = nodes.find(node => node.id === proposal.parentNodeId)?.workspaceId || '';
  const draftKey = `${workspaceId}:proposal:${proposal.id}`;
  const [content, setContent] = useState(() => readChatDraft(draftKey)?.content || ''), [loading, setLoading] = useState(false), [sending, setSending] = useState(false), [error, setError] = useState('');
  const [stopping, setStopping] = useState(false), [retrying, setRetrying] = useState('');
  const pending = sending || !!activeExecution;
  const mounted = useRef(true), opening = useRef(false);
  const submission = useRef<{ text: string; requestId: string } | null>(null), retryIds = useRef(new Map<string, string>());
  useEffect(() => { rememberChatDraft(draftKey, { content, attachments: [], profile: conversation?.contextProfile || 'balanced' }); }, [draftKey, content, conversation?.contextProfile]);
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);
  async function discuss() {
    setTab('discussion'); if (conversation || opening.current) return;
    opening.current = true; setLoading(true); setError('');
    try { const item = await conversationsApi.create({ proposalId: proposal.id, mode: 'ask' }); if (mounted.current) setConversation(item); }
    catch (reason) { if (mounted.current) setError(errorMessage(reason)); }
    finally { opening.current = false; if (mounted.current) setLoading(false); }
  }
  async function send() {
    if (!conversation || !content.trim() || pending || executionState.loading || readOnly || !configured) return;
    if (content.length > MAX_MESSAGE_CHARACTERS) { setError('The complete text is still here. Open the full discussion to attach a longer document.'); return; }
    const text = content; setSending(true); setError('');
    if (submission.current?.text !== text) submission.current = { text, requestId: crypto.randomUUID() };
    try { const result = await conversationExecutionsApi.start(conversation.id, { content: text, includeRelated: false, requestId: submission.current.requestId, unified: true }, workspaceId); submission.current = null; forgetChatDraft(draftKey); if (mounted.current) { executionState.accept(result); setContent(''); } }
    catch (reason) { if (mounted.current) { setError(errorMessage(reason)); void executionState.refresh(); } }
    finally { if (mounted.current) setSending(false); }
  }
  async function retryResponse(userMessageId: string) {
    if (!conversation || pending || retrying || readOnly || !configured) return;
    setRetrying(userMessageId); setError('');
    const requestId = retryIds.current.get(userMessageId) || crypto.randomUUID(); retryIds.current.set(userMessageId, requestId);
    try { const result = await conversationExecutionsApi.retry(conversation.id, userMessageId, requestId); retryIds.current.delete(userMessageId); if (mounted.current) executionState.accept(result); }
    catch (reason) { if (mounted.current) { setError(errorMessage(reason)); void executionState.refresh(); } }
    finally { if (mounted.current) setRetrying(''); }
  }
  async function stopResponse() {
    if (!conversation || !activeExecution || stopping || readOnly) return;
    setStopping(true); setError('');
    try { const execution = await conversationExecutionsApi.stop(conversation.id, activeExecution.id); if (mounted.current) executionState.accept({ execution }); }
    catch (reason) { if (mounted.current) setError(errorMessage(reason)); }
    finally { if (mounted.current) setStopping(false); }
  }
  return <Modal title="Research proposal" subtitle={proposal.title} onClose={onClose} wide><div className="proposal-inspector"><div role="tablist" aria-label="Proposal inspection" className="queue-tabs"><button role="tab" aria-selected={tab === 'review'} onClick={() => setTab('review')}>Review proposal</button><button role="tab" aria-selected={tab === 'discussion'} onClick={() => void discuss()}><MessageSquare size={15}/>Discuss before deciding</button></div>{tab === 'review' ? <><ProposalCard proposal={proposal} nodes={nodes} busy={busy} readOnly={readOnly} onDecision={onDecision} onSelect={onSelect} onConversation={onConversation}/><p className="field-hint">Discussing this proposal only explains the saved context. Research starts when you approve it.</p></> : <section className="proposal-discussion" aria-label="Proposal discussion"><div className="discussion-notice"><ShieldCheck size={18}/><span>Ask mode · explanations only. Your review decision stays separate.</span></div>{loading || executionState.loading ? <div className="chat-loading"><LoaderCircle size={19} className="spin"/>Opening saved discussion…</div> : <><div className="discussion-messages">{messages.length === 0 && <p>Ask what this topic means, how it relates to your objective, or whether the expected outcome is useful.</p>}{messages.map(message => <article className={`chat-message ${message.role}`} key={message.id}><div className="message-meta"><strong>{message.role === 'user' ? 'You' : 'Atlas'}</strong><time title={serverDate(message.createdAt).toLocaleString()}>{serverDate(message.createdAt).toLocaleTimeString([], {hour:'numeric',minute:'2-digit'})}</time><button className="icon-button" aria-label="Copy discussion message" onClick={() => void copyText(messageMarkdown(message, nodes.flatMap(node => node.sources), [proposal])).catch(reason => setError(errorMessage(reason)))}><Copy size={14}/></button></div><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{message.content}</ReactMarkdown></div>{message.role === 'user' && <ConversationAttemptHistory attempts={executions.filter(execution => execution.userMessageId === message.id)} legacyFailed={message.responseStatus === 'failed'} disabled={readOnly || pending || !!retrying || !configured} retrying={retrying === message.id} onRetry={() => void retryResponse(message.id)}/ >}{message.role === 'assistant' && message.replyToMessageId && !executions.some(execution => execution.assistantMessageId === message.id && execution.activity === 'Research action saved') && <button className="text-button" disabled={readOnly || pending || !!retrying || !configured} onClick={() => void retryResponse(message.replyToMessageId!)}><RotateCcw size={13}/>Regenerate response</button>}</article>)}{activeExecution && <ActiveConversationExecution execution={activeExecution} reconnecting={executionState.reconnecting} disabled={readOnly} stopping={stopping} onStop={() => void stopResponse()}/>}</div><form onSubmit={event => { event.preventDefault(); void send(); }}><label className="sr-only" htmlFor="proposal-discussion-input">Ask about this proposal</label><textarea id="proposal-discussion-input" value={content} onChange={event => setContent(event.target.value)} rows={3} placeholder="What would researching this help us decide?" disabled={pending || readOnly || !configured || !conversation}/><p className="objective-character-count">{content.length.toLocaleString()} / 100,000 characters{content.length > MAX_MESSAGE_CHARACTERS ? ' · complete text preserved; open the full discussion to attach it' : ''}</p><div className="discussion-actions"><span>Asking will not approve research.</span><button className="button primary small" disabled={!content.trim() || content.length > MAX_MESSAGE_CHARACTERS || pending || readOnly || !configured || !conversation}>{sending ? <LoaderCircle size={15} className="spin"/> : <ArrowUp size={15}/>}Send question</button></div></form>{conversation && <button className="text-button" onClick={() => { if (content) { const prior = readChatDraft(`${workspaceId}:${conversation.id}`); rememberChatDraft(`${workspaceId}:${conversation.id}`, { content, attachments: prior?.attachments || [], profile: prior?.profile || conversation.contextProfile || 'balanced' }); } onOpenChat(conversation); }}>Open full discussion<ArrowUpRight size={14}/></button>}</>}{(error || executionState.loadError) && <div className="inline-error" role="alert">{error || executionState.loadError}{!conversation && <button className="text-button" onClick={() => void discuss()}>Retry</button>}</div>}</section>}</div><footer className="modal-footer"><button className="button secondary" onClick={onClose}>Done</button></footer></Modal>;
}

export function SourceInspector({ source, onClose, onOriginal }: { source: Source; onClose: () => void; onOriginal: (source: SourceSelection) => void }) {
  const imported = source.origin === 'importedMarkdown';
  const pointer = source.origin === 'importedCitation' || source.origin === 'externalAgent';
  return <Modal title="Source reference" subtitle={source.title} onClose={onClose}><div className="form-fields source-inspector"><span className="outline-pill">{imported ? 'Original imported document' : pointer ? 'Unverified source pointer' : source.origin === 'conversation-web' ? 'Saved from a conversation web lookup' : 'Saved research source'}</span>{source.excerpt && <section><h3>Saved excerpt</h3><p className="source-excerpt">{source.excerpt}</p></section>}<dl><dt>{imported ? 'Original location' : 'Source URL'}</dt><dd>{source.url}</dd><dt>{source.importedAt ? 'Imported' : 'Recorded'}</dt><dd>{serverDate(source.importedAt || source.retrievedAt).toLocaleString()}</dd>{source.startLine && <><dt>Original lines</dt><dd>{source.startLine}{source.endLine && source.endLine !== source.startLine ? `–${source.endLine}` : ''}</dd></>}</dl><p className="field-hint">{pointer ? 'This URL was supplied with an imported or agent-submitted claim. Atlas has not verified the page or its claims.' : imported ? 'The original document preserves what was supplied; imported claims remain unverified.' : 'A saved citation explains where a claim came from. Review the source before relying on the claim.'}</p></div><footer className="modal-footer"><button className="button subtle-button" onClick={onClose}>Close</button>{imported && source.importId ? <button className="button primary" onClick={() => { onClose(); onOriginal({importId:source.importId!,fileName:source.title,startLine:source.startLine,endLine:source.endLine}); }}><FileText size={15}/>Read original lines</button> : safeUrl(source.url) && <a className="button primary" href={safeUrl(source.url)} target="_blank" rel="noopener noreferrer"><BookOpen size={15}/>Open source<ArrowUpRight size={14}/></a>}</footer></Modal>;
}
