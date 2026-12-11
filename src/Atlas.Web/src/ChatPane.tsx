import type { ReactNode } from 'react';
import type { CampaignDetail } from './campaignsApi';
import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { ArrowLeft, ArrowUp, ArrowUpRight, BookOpen, ChevronDown, Compass, Copy, CornerDownLeft, CornerUpLeft, Download, FileText, FileUp, GitBranch, Inbox, LoaderCircle, Maximize2, MessageSquare, Minimize2, MoreHorizontal, Network, Paperclip, Pencil, Play, RotateCcw, ShieldCheck, SlidersHorizontal, Sparkles, X } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { api, errorMessage, nodeScope, safeUrl, serverDate } from './api';
import type { ChatMessage, ProviderInfo, ResearchNode, Scope, Source } from './types';
import type { Conversation } from './conversationsApi';
import { conversationsApi, copyText, downloadBlob, messageMarkdown, scopeTitle } from './conversationsApi';
import type { SourceSelection } from './ImportResearch';
import { ResearchActivityCard, useResearchActivity } from './ResearchActivity';
import type { ProposalDecision } from './ProposalQueue';
import type { Proposal, ResearchJob } from './types';
import { ChatContextDialog } from './ChatContext';
import { bytesLabel, contextApi, MAX_ATTACHMENTS, MAX_MESSAGE_CHARACTERS, readTextAttachment, textAttachment } from './contextApi';
import type { ChatAttachment, ContextProfile, ContextReport, TextAttachmentInput } from './contextApi';
import { forgetChatDraft, readChatDraft, rememberChatDraft } from './chatDrafts';
import { DiscoveryPanel, DiscoverySourceDialog } from './Discovery';
import { discoveryApi } from './discoveryApi';
import type { DiscoveryConcept, DiscoverySource } from './discoveryApi';
import { conversationExecutionsApi } from './conversationExecutionsApi';
import { useConversationExecution } from './useConversationExecution';
import { ActiveConversationExecution, ConversationAttemptHistory } from './ConversationExecution';

interface ReadingPosition { id: string | null; offset: number; top: number; width: number; atBottom: boolean }

export default function ChatPane({ selected, nodes, provider, readOnly = false, structureVersion = 0, focused = false, onToggleFocus, onClose, onSource, proposals, jobs, busy, onDecision, onSelect, onConversation, onWorkspaceChange, jumpToMessageId, onJumpComplete, conversation, conversationTitle, scopeNodeIds, onEnsureConversation, onConversationSettings, onInspectProposal, onInspectSource, onInspectTopic, referenceSources, conversationReady, campaign, campaignElement, messagesVersion, clearDraftVersion, onLinkCampaign, onInspectCampaignScope, onImport, initialDraft, primary = false, draftKey }: { draftKey: string; selected: ResearchNode; nodes: ResearchNode[]; provider: ProviderInfo; readOnly?: boolean; structureVersion?: number; focused?: boolean; onToggleFocus?: () => void; onClose?: () => void; onSource?: (selection: SourceSelection) => void; proposals: Proposal[]; jobs: ResearchJob[]; busy: string | null; onDecision: (proposal: Proposal, decision: ProposalDecision) => void; onSelect: (id: string, evidence?: boolean) => void; onConversation: (nodeId: string, messageId?: string | null) => void; onWorkspaceChange: () => Promise<void>; jumpToMessageId?: string | null; onJumpComplete: () => void; conversation: Conversation | null; conversationTitle: string; scopeNodeIds: string[]; onEnsureConversation: () => Promise<Conversation>; onConversationSettings: () => void; onInspectProposal: (proposal: Proposal) => void; onInspectSource: (source: Source) => void; primary?: boolean; onInspectTopic: (nodeId: string) => void; referenceSources: Source[]; conversationReady: boolean; campaign: CampaignDetail | null; campaignElement: ReactNode; messagesVersion: number; clearDraftVersion: number; onLinkCampaign: () => void; onInspectCampaignScope: (scopeId: string) => void; onImport: () => void; initialDraft?: string }) {
  const [scope, setScope] = useState<Scope | null>(null);
  const [content, setContent] = useState(() => readChatDraft(draftKey)?.content || initialDraft || '');
  const [attachments, setAttachments] = useState<TextAttachmentInput[]>(() => readChatDraft(draftKey)?.attachments || []);
  const profile: ContextProfile = 'auto';
  const [contextOpen, setContextOpen] = useState(false);
  const [inspectedReport, setInspectedReport] = useState<ContextReport | undefined>();
  const [discoverySource, setDiscoverySource] = useState<DiscoverySource | null>(null);
  const [attachmentBusy, setAttachmentBusy] = useState(false);
  const attachmentInput = useRef<HTMLInputElement>(null);
  const draftVersion = useRef(clearDraftVersion);
  const savedDraftId = useRef(conversation?.id || null), draftCreation = useRef(false);
  const latestDraft = useRef({ content, attachments, profile }); latestDraft.current = { content, attachments, profile };
  useEffect(() => {
    rememberChatDraft(draftKey, { content, attachments, profile });
    if (conversation?.id) { savedDraftId.current = conversation.id; rememberChatDraft(`${selected.workspaceId}:${conversation.id}`, { content, attachments, profile }); }
    if (!conversation && conversationReady && (content || attachments.length) && !draftCreation.current) {
      draftCreation.current = true;
      // Persist the empty conversation identity so a draft can be reopened from the
      // sidebar. The unsent text and files remain only in this browser tab.
      void onEnsureConversation().then(saved => { savedDraftId.current = saved.id; rememberChatDraft(`${selected.workspaceId}:${saved.id}`, latestDraft.current); })
        .catch(reason => { if (mounted.current) setError(`The draft is kept in this tab, but its chat could not be saved: ${errorMessage(reason)}`); })
        .finally(() => { draftCreation.current = false; });
    }
  }, [draftKey, content, attachments, profile, conversation?.id, conversationReady]);
  const [posting, setPosting] = useState(false), [stopping, setStopping] = useState(false);
  const [error, setError] = useState('');
  const [showScope, setShowScope] = useState(false);
  const [includeRelated, setIncludeRelated] = useState(false);
  const activityVersion = jobs.map(job => `${job.id}:${job.status}`).join('|') + proposals.map(proposal => `${proposal.id}:${proposal.status}`).join('|');
  const activity = useResearchActivity(selected.id, activityVersion, conversation?.id || null);
  const executionState = useConversationExecution(conversation?.id || null, messagesVersion, () => { void onWorkspaceChange(); void activity.refresh(); });
  const { messages, setMessages, executions, active: activeExecution, loading } = executionState;
  const pending = posting || !!activeExecution;
  const [messageBusy, setMessageBusy] = useState(''), [menuOpen, setMenuOpen] = useState(false), [copied, setCopied] = useState<string | null>(null);
  const pendingRef = useRef(false);
  const uncertainSubmission = useRef<{ payload: string; requestId: string } | null>(null);
  const retryRequestIds = useRef(new Map<string, string>());
  const effectiveScopeIds = scopeNodeIds.length ? scopeNodeIds : [selected.id];
  const scopeLabel = scopeTitle(effectiveScopeIds, nodes);
  const wholeWorkspace = effectiveScopeIds.some(id => nodes.find(node => node.id === id)?.kind === 'workspace');
  const [unreadActivity, setUnreadActivity] = useState(false);
  const followingLatest = useRef(true);
  const mounted = useRef(true);
  const messageViewport = useRef<HTMLDivElement>(null);
  const focusButton = useRef<HTMLButtonElement>(null);
  const readingPosition = useRef<ReadingPosition | null>(null);
  const dockedPosition = useRef<ReadingPosition | null>(null);
  const focusedScrollTop = useRef(0);
  const scrolledWhileFocused = useRef(false);
  const previousFocusMode = useRef(focused);
  const focusToggleRef = useRef<() => void>(() => {});
  function captureReadingPosition(): ReadingPosition | null {
    const viewport = messageViewport.current;
    if (!viewport) return null;
    const top = viewport.getBoundingClientRect().top;
    const firstVisible = [...viewport.querySelectorAll<HTMLElement>('[data-message-id]')].find(element => element.getBoundingClientRect().bottom > top + 4);
    return {
      id: firstVisible?.dataset.messageId || null,
      offset: firstVisible ? firstVisible.getBoundingClientRect().top - top : 0,
      top: viewport.scrollTop,
      width: viewport.clientWidth,
      atBottom: viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop < 12,
    };
  }
  function toggleFocus() {
    const current = captureReadingPosition();
    if (!focused) { dockedPosition.current = current; scrolledWhileFocused.current = false; }
    readingPosition.current = focused && !scrolledWhileFocused.current ? dockedPosition.current || current : current;
    onToggleFocus?.();
  }
  focusToggleRef.current = toggleFocus;
  useLayoutEffect(() => {
    if (previousFocusMode.current === focused) return;
    previousFocusMode.current = focused;
    const viewport = messageViewport.current, position = readingPosition.current;
    if (viewport && position) {
      const anchor = [...viewport.querySelectorAll<HTMLElement>('[data-message-id]')].find(element => element.dataset.messageId === position.id);
      if (position.atBottom) viewport.scrollTop = viewport.scrollHeight;
      else if (position.width === viewport.clientWidth) viewport.scrollTop = position.top;
      else if (anchor) viewport.scrollTop += anchor.getBoundingClientRect().top - viewport.getBoundingClientRect().top - position.offset;
      else viewport.scrollTop = position.top;
      focusedScrollTop.current = viewport.scrollTop;
    }
    focusButton.current?.focus({ preventScroll: true });
  }, [focused]);
  useEffect(() => {
    if (!focused) return;
    const escape = (event: KeyboardEvent) => {
      if (event.key === 'Escape' && !event.isComposing && !document.querySelector('[role="dialog"]')) {
        event.preventDefault(); focusToggleRef.current();
      }
    };
    window.addEventListener('keydown', escape);
    return () => window.removeEventListener('keydown', escape);
  }, [focused]);
  const textarea = useRef<HTMLTextAreaElement>(null);
  const scopedNodes = [...new Map(effectiveScopeIds.flatMap(id => nodeScope(nodes, id)).map(node => [node.id, node])).values()];
  const sources = referenceSources;
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);
  useEffect(() => {
    const controller = new AbortController();
    const read = conversation ? conversationsApi.scope(conversation.id, includeRelated, controller.signal) : api.scope(effectiveScopeIds[0], controller.signal, includeRelated);
    read.then(context => { if (!controller.signal.aborted) setScope(context); }).catch(() => {});
    return () => controller.abort();
  }, [conversation?.id, effectiveScopeIds.join('|'), selected.updatedAt, nodes.length, includeRelated, structureVersion]);
  useEffect(() => { const viewport = messageViewport.current; if (viewport && followingLatest.current) viewport.scrollTo({ top: viewport.scrollHeight, behavior: window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' }); }, [messages, pending, activeExecution?.partialContent]);
  useEffect(() => { if (draftVersion.current !== clearDraftVersion) { draftVersion.current = clearDraftVersion; setContent(''); setAttachments([]); forgetChatDraft(draftKey); if (savedDraftId.current) forgetChatDraft(`${selected.workspaceId}:${savedDraftId.current}`); } }, [clearDraftVersion, draftKey]);
  const latestActivityId = activity.events.at(-1)?.id;
  useEffect(() => {
    const viewport = messageViewport.current;
    if (!viewport || !latestActivityId) return;
    if (followingLatest.current) viewport.scrollTop = viewport.scrollHeight;
    else setUnreadActivity(true);
  }, [latestActivityId]);
  useEffect(() => {
    if (!jumpToMessageId || loading) return;
    const message = [...(messageViewport.current?.querySelectorAll<HTMLElement>('[data-message-id]') || [])].find(element => element.dataset.messageId === jumpToMessageId);
    if (message) { message.scrollIntoView({ block: 'center', behavior: 'instant' }); message.classList.add('requested-message'); const timer = setTimeout(() => { message.classList.remove('requested-message'); onJumpComplete(); }, 3500); return () => { clearTimeout(timer); message.classList.remove('requested-message'); }; }
    onJumpComplete();
  }, [jumpToMessageId, loading, messages]);
  async function send(text = content, useComposer = true) {
    if (!text.trim() || loading || pending || pendingRef.current || attachmentBusy || !provider.configured || readOnly || !conversationReady) return;
    if (text.length > MAX_MESSAGE_CHARACTERS) { setError('Your complete text is still here. Keep the message within 100,000 characters or attach it as a document before sending.'); return; }
    const prompt = text;
    pendingRef.current = true; followingLatest.current = true; setPosting(true); setError('');
    const optimistic: ChatMessage = { id: 'sending', nodeId: selected.id, role: 'user', content: prompt, createdAt: new Date().toISOString(), citations: [], scopeNodeIds: [] };
    setMessages(old => [...old, optimistic]);
    try {
      const saved = await onEnsureConversation();
      const body = { content: prompt, includeRelated, contextProfile: profile, attachments: useComposer ? attachments : [], unified: true };
      const payload = JSON.stringify({ conversationId: saved.id, ...body });
      if (uncertainSubmission.current?.payload !== payload) uncertainSubmission.current = { payload, requestId: crypto.randomUUID() };
      const result = await conversationExecutionsApi.start(saved.id, { ...body, requestId: uncertainSubmission.current.requestId }, selected.workspaceId);
      uncertainSubmission.current = null;
      if (useComposer) { forgetChatDraft(draftKey); forgetChatDraft(`${selected.workspaceId}:${saved.id}`); }
      if (mounted.current) { if (useComposer) { setContent(''); setAttachments([]); } executionState.accept(result); void onWorkspaceChange(); void activity.refresh(); }
    } catch (err) {
      if (mounted.current) { setError(errorMessage(err)); setMessages(old => old.filter(m => m.id !== 'sending')); void executionState.refresh(); }
    } finally { pendingRef.current = false; if (mounted.current) { setPosting(false); textarea.current?.focus(); } }
  }
  async function retryResponse(userMessageId: string) {
    if (!conversation || pending || messageBusy || readOnly || !provider.configured) return;
    setMessageBusy(`retry:${userMessageId}`); setError(''); followingLatest.current = true;
    const requestId = retryRequestIds.current.get(userMessageId) || crypto.randomUUID();
    retryRequestIds.current.set(userMessageId, requestId);
    try { const result = await conversationExecutionsApi.retry(conversation.id, userMessageId, requestId); retryRequestIds.current.delete(userMessageId); if (mounted.current) executionState.accept(result); }
    catch (reason) { if (mounted.current) { setError(errorMessage(reason)); void executionState.refresh(); } }
    finally { if (mounted.current) setMessageBusy(''); }
  }
  async function stopResponse() {
    if (!conversation || !activeExecution || stopping || readOnly) return;
    setStopping(true); setError('');
    try { const execution = await conversationExecutionsApi.stop(conversation.id, activeExecution.id); if (mounted.current) executionState.accept({ execution }); }
    catch (reason) { if (mounted.current) setError(errorMessage(reason)); }
    finally { if (mounted.current) setStopping(false); }
  }
  async function attachFiles(files: FileList | null) {
    if (!files?.length) return;
    setError('');
    if (files.length + attachments.length > MAX_ATTACHMENTS) { setError('A message can have up to four text attachments. Remove one before adding another.'); return; }
    setAttachmentBusy(true);
    try { const added = await Promise.all([...files].map(readTextAttachment)); if (mounted.current) setAttachments(old => [...old, ...added]); }
    catch (reason) { if (mounted.current) setError(errorMessage(reason)); }
    finally { if (mounted.current) { setAttachmentBusy(false); if (attachmentInput.current) attachmentInput.current.value = ''; } }
  }
  function attachDraft() {
    if (attachments.length >= MAX_ATTACHMENTS) { setError('Remove an attachment before converting this draft. The complete draft is still here.'); return; }
    try {
      const attachment = textAttachment(`pasted-research-${attachments.length + 1}.md`, content);
      setAttachments(old => [...old, attachment]); setContent(''); setError(''); textarea.current?.focus();
    } catch (reason) { setError(errorMessage(reason)); }
  }
  async function downloadAttachment(attachment: ChatAttachment) {
    if (!conversation) return;
    try { downloadBlob(await contextApi.attachment(conversation.id, attachment), attachment.fileName); }
    catch (reason) { setError(errorMessage(reason)); }
  }
  const prompts = ['What do we know so far?', 'What needs approval?', 'Help me choose the next investigation'];
  async function branchMessage(message: ChatMessage, title = 'Side discussion') {
    if (!conversation) return;
    setMessageBusy(message.id); setError('');
    try {
      const child = await conversationsApi.branch(conversation.id, { messageId: message.id, title });
      await onWorkspaceChange(); onConversation(child.id);
    } catch (reason) { setError(errorMessage(reason)); }
    finally { if (mounted.current) setMessageBusy(''); }
  }
  async function shareMessage(message: ChatMessage) {
    if (!conversation?.parentConversationId) return;
    setMessageBusy(message.id); setError('');
    try {
      const result = await conversationsApi.shareToParent(conversation.id, message.id, crypto.randomUUID());
      await onWorkspaceChange(); onConversation(result.conversationId, result.message.id);
    } catch (reason) { setError(errorMessage(reason)); }
    finally { if (mounted.current) setMessageBusy(''); }
  }
  async function applyResearchAction(message: ChatMessage, dismiss = false) {
    if (!conversation) return;
    setMessageBusy(message.id); setError('');
    try {
      const result = await conversationsApi.researchAction(conversation.id, message.id, dismiss);
      setMessages(old => old.map(item => item.id === message.id ? result.message : item));
      await onWorkspaceChange(); await activity.refresh();
    } catch (reason) { setError(errorMessage(reason)); }
    finally { if (mounted.current) setMessageBusy(''); }
  }
  async function applyDiscoveryAction(message: ChatMessage, concept: DiscoveryConcept, action: 'save' | 'investigate', nodeId?: string) {
    if (!conversation || readOnly || pending || messageBusy) return;
    setMessageBusy(message.id); setError('');
    try {
      const result = await discoveryApi.act(conversation.id, message.id, concept.id, action, nodeId);
      if (mounted.current) setMessages(old => old.map(item => item.id === message.id ? result.message : item));
      await onWorkspaceChange(); await activity.refresh();
    } catch (reason) { if (mounted.current) setError(errorMessage(reason)); }
    finally { if (mounted.current) setMessageBusy(''); }
  }
  async function copyMessage(message: ChatMessage) { try { await copyText(messageMarkdown(message, sources, proposals, campaign?.scopes)); setCopied(message.id); setTimeout(() => { if (mounted.current) setCopied(null); }, 2000); } catch (reason) { setError(errorMessage(reason)); } }
  async function exportChat(format: 'md' | 'json' | 'copy') { if (!conversation) return; try { const blob = await conversationsApi.export(conversation.id, format === 'json' ? 'json' : 'md'); if (format === 'copy') { await copyText(await blob.text()); setCopied('chat'); } else downloadBlob(blob, `atlas-chat-${conversation.id}.${format}`); setMenuOpen(false); } catch (reason) { setError(errorMessage(reason)); } }
  const timeline = [...messages.map(message => ({ type: 'message' as const, createdAt: message.createdAt, id: message.id, message })), ...activity.events.map(event => ({ type: 'activity' as const, createdAt: event.createdAt, id: event.id, event }))].sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  return <aside className={`chat-pane ${primary ? 'primary-conversation' : ''}`} aria-label="Scoped research chat">
    <header className="chat-header"><div><span className="tiny-eyebrow">{conversation?.parentConversationId || conversation?.proposalId ? 'SIDE DISCUSSION' : 'YOUR RESEARCH CONVERSATION'}</span><h2><MessageSquare size={17}/><span>{conversationTitle}</span></h2></div><div className="chat-header-actions"><button className="icon-button" aria-label="Chat details" title="Rename chat or change its knowledge scope" onClick={onConversationSettings} disabled={pending || readOnly}><Pencil size={16}/></button><div className="chat-actions-menu"><button className="icon-button" aria-label="Conversation actions" aria-expanded={menuOpen} onClick={() => setMenuOpen(value => !value)}><MoreHorizontal size={18}/></button>{menuOpen && <div className="chat-actions-popover"><button disabled={!conversation || !messages.length} onClick={() => void exportChat('copy')}><Copy size={15}/>Copy whole chat</button><button disabled={!conversation} onClick={() => void exportChat('md')}><Download size={15}/>Export Markdown</button><button disabled={!conversation} onClick={() => void exportChat('json')}><Download size={15}/>Export JSON</button><button disabled={readOnly} onClick={() => { setMenuOpen(false); onImport(); }}><FileUp size={15}/>Import research</button><button disabled={readOnly || pending} onClick={() => { setMenuOpen(false); onLinkCampaign(); }}><Network size={15}/>Follow existing research</button><p>Exports include saved source and proposal references.</p><button className="text-button" onClick={() => setMenuOpen(false)}>Close menu</button></div>}</div>{onToggleFocus && <button ref={focusButton} className={`chat-focus-toggle ${focused ? 'button subtle-button small' : 'icon-button'}`} onClick={toggleFocus} aria-label={focused ? 'Exit chat focus' : 'Focus research chat'} title={focused ? 'Return to the workspace (Escape)' : 'Focus this conversation'}>{focused ? <><Minimize2 size={17}/><span>Back to workspace</span></> : <Maximize2 size={17}/>}</button>}{onClose && !focused && !primary && <button className="icon-button mobile-chat-close" onClick={onClose} aria-label="Close chat"><ChevronDown size={18}/></button>}</div></header>
    <button className={`scope-selector ${showScope ? 'expanded' : ''}`} onClick={() => setShowScope(!showScope)} aria-expanded={showScope}><span className="scope-selector-icon">{wholeWorkspace ? <Compass size={15}/> : <Network size={15}/>}</span><span><small>USING</small><strong>{scopeLabel}</strong></span><ChevronDown size={14}/></button>
    {showScope && <div className="scope-detail"><p>{wholeWorkspace ? 'Answers can draw from every active topic in this workspace.' : 'Answers use the selected branches and their descendants. Ancestor briefs provide context; associated evidence is included.'} This scope stays with the chat when you explore the map.</p><div><span>{scope?.nodeIds.length ?? scopedNodes.length} topics</span><span>{scope?.findingCount ?? 0} findings</span><span>{scope?.sourceCount ?? 0} sources</span></div><label className="scope-related-toggle"><input type="checkbox" checked={includeRelated} disabled={pending || readOnly} onChange={event => setIncludeRelated(event.target.checked)}/><span>Include related topics<small>Expand context through the relationships you’ve added.</small></span></label><div className="chat-scope-topics">{effectiveScopeIds.map(id=>{const node=nodes.find(item=>item.id===id);return node&&<button className="reference-chip" key={id} onClick={()=>onInspectTopic(id)}><BookOpen size={14}/>{node.kind==='workspace'?'Inspect workspace knowledge':node.title}<ArrowUpRight size={13}/></button>;})}</div><button className="text-button" disabled={pending || readOnly} onClick={onConversationSettings}>Change knowledge scope<ArrowUpRight size={14}/></button>{scope?.truncated && <p className="warning-text">Some saved evidence exceeds the context budget. A narrower scope can make the answer more focused.</p>}</div>}
    {conversation?.parentConversationId && <div className="parent-conversation-bar"><button className="text-button" onClick={() => onConversation(conversation.parentConversationId!,conversation.originMessageId)}><ArrowLeft size={15}/>Back to parent chat</button><span>This discussion has its own history.</span></div>}
    {copied === 'chat' && <div className="copy-notice" role="status">Conversation copied with references.</div>}
    {activity.events.length >= 200 && <p className="activity-history-limit">Showing the latest 200 research updates. Earlier updates are not displayed in this view.</p>}
    {activity.error && <div className="activity-load-error" role="status"><span>Research activity is temporarily unavailable.</span><button className="text-button" onClick={() => void activity.refresh()}>Retry</button></div>}
    <div className="chat-messages" ref={messageViewport} aria-live="polite" onScroll={() => { const viewport = messageViewport.current; if (!viewport) return; followingLatest.current = viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop < 60; if (followingLatest.current) setUnreadActivity(false); if (focused && Math.abs(viewport.scrollTop - focusedScrollTop.current) > 1) scrolledWhileFocused.current = true; }}>
      {loading || !conversationReady ? <div className="chat-loading"><LoaderCircle className="spin" size={19}/><span>Opening conversation…</span></div> : timeline.length === 0 && !campaign ? <div className="chat-welcome"><span className="welcome-orbit"><Sparkles size={26}/></span><h3>What are you trying to figure out?</h3><p>Ask about what you know, explore an idea, or tell Atlas what to research. It will bring findings and new areas for approval back to this conversation.</p><div className="chat-suggestions">{prompts.map(prompt => <button key={prompt} disabled={!provider.configured || readOnly} onClick={() => void send(prompt)}><span>{prompt}</span><ArrowUpRight size={13}/></button>)}</div><span className="chat-scope-note"><ShieldCheck size={13}/> New research areas need your approval</span></div> : timeline.map(item => item.type === 'activity' ? <ResearchActivityCard key={`activity:${item.id}`} event={item.event} onInspect={onInspectProposal} nodes={nodes} jobs={jobs} proposals={proposals} busy={busy} readOnly={readOnly} onDecision={onDecision} onSelect={onSelect} onConversation={onConversation} onSource={onSource}/> : (() => { const message = item.message; return <article key={message.id} data-message-id={message.id} className={`chat-message ${message.role}`}>
        <div className="message-meta">{message.role === 'assistant' ? <><span className="mini-ai-avatar"><Sparkles size={11}/></span><strong>Atlas</strong></> : <><span className="user-avatar">Y</span><strong>You</strong></>}<time dateTime={message.createdAt} title={serverDate(message.createdAt).toLocaleString()}>{serverDate(message.createdAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}</time><button className="icon-button message-copy" aria-label={copied === message.id ? 'Message copied' : 'Copy message'} title="Copy message with references" onClick={() => void copyMessage(message)}><Copy size={14}/>{copied === message.id && <span>Copied</span>}</button>{message.id !== 'sending' && <details className="message-actions"><summary aria-label="Message actions"><MoreHorizontal size={16}/></summary><div><button disabled={readOnly || !!messageBusy || pending} onClick={() => void branchMessage(message)}><GitBranch size={14}/>Discuss in a side chat</button>{message.role === 'assistant' && conversation?.parentConversationId && <button disabled={readOnly || !!messageBusy || pending} onClick={() => void shareMessage(message)}><CornerUpLeft size={14}/>Send answer to parent</button>}{message.role === 'assistant' && message.replyToMessageId && !executions.some(execution => execution.assistantMessageId === message.id && execution.activity === 'Research action saved') && <button disabled={readOnly || !!messageBusy || pending || !provider.configured} onClick={() => void retryResponse(message.replyToMessageId!)}><RotateCcw size={14}/>Regenerate response</button>}{message.contextReport && <button onClick={() => { setInspectedReport(message.contextReport!); setContextOpen(true); }}><SlidersHorizontal size={14}/>Context used</button>}</div></details>}</div>
        <div className="message-body"><ReactMarkdown remarkPlugins={[remarkGfm]} components={{ a: ({ href, children }) => <a href={href && safeUrl(href)} target="_blank" rel="noopener noreferrer">{children}</a> }}>{message.content}</ReactMarkdown></div>
        {!!message.attachments?.length && <div className="saved-chat-attachments" aria-label="Saved chat attachments">{message.attachments.map(attachment => <button className="chat-attachment-download" key={attachment.id} onClick={() => void downloadAttachment(attachment)}><FileText size={16}/><span><strong>{attachment.fileName}</strong><small>{bytesLabel(attachment.byteCount)} · complete original</small></span><Download size={15}/></button>)}</div>}
        {message.researchAction && <div className={`chat-research-action ${message.researchAction.status}`} aria-label="Research action"><div><Sparkles size={17}/><strong>{({ startResearch: 'Start research', pauseResearch: 'Pause research', resumeResearch: 'Resume research', redirectResearch: 'Change research direction' })[message.researchAction.kind]}</strong><span className="outline-pill">{message.researchAction.status === 'applied' ? ({startResearch:'Started',pauseResearch:'Paused',resumeResearch:'Resumed',redirectResearch:'Updated'})[message.researchAction.kind] : message.researchAction.status === 'dismissed' ? 'Dismissed' : 'Ready when you are'}</span></div>{message.researchAction.objective && <p>{message.researchAction.objective}</p>}{message.researchAction.status === 'pending' && <footer><button className="button primary small" disabled={readOnly || !!messageBusy || pending} onClick={() => void applyResearchAction(message)}>{messageBusy === message.id ? <LoaderCircle size={14} className="spin"/> : <Play size={14}/>}Run</button><button className="button subtle-button small" disabled={readOnly || !!messageBusy || pending} onClick={() => void applyResearchAction(message, true)}>Dismiss</button></footer>}</div>}
        {message.citations.length > 0 && <div className="message-citations">{message.citations.map((id, index) => { const source = sources.find(item => item.id === id); return source ? <button className="reference-chip" key={id} onClick={() => onInspectSource(source)}><BookOpen size={13}/>{index + 1}. {source.title}{['importedCitation','externalAgent'].includes(source.origin || '') && <span className="source-unverified-label">Unverified pointer</span>}</button> : null; })}</div>}
        {message.discovery && <DiscoveryPanel message={message} nodes={nodes} sources={sources} defaultNodeId={effectiveScopeIds[0]} disabled={readOnly || pending || !!messageBusy || attachmentBusy || !provider.configured} onPrompt={text => void send(text, false)} onDiscuss={concept => void branchMessage(message, concept.title)} onAction={(concept, action, nodeId) => void applyDiscoveryAction(message, concept, action, nodeId)} onSource={setDiscoverySource} onSavedSource={onInspectSource} onSelect={onSelect}/>}
        {!!message.proposalIds?.length && <div className="message-proposal-references" aria-label="Referenced research proposals">{message.proposalIds.map(id => { const proposal = proposals.find(item => item.id === id); return proposal ? <button className="proposal-reference" key={id} onClick={() => onInspectProposal(proposal)}><Inbox size={15}/><span><strong>{proposal.title}</strong><small>{proposal.status === 'pending' ? 'Awaiting your review' : proposal.status === 'deferred' ? 'Saved for later' : proposal.status === 'approved' ? 'Approved' : 'Rejected'} · Inspect or discuss</small></span><ArrowUpRight size={15}/></button> : null; })}</div>}
        {!!message.campaignScopeIds?.length && <div className="message-proposal-references" aria-label="Referenced campaign areas">{message.campaignScopeIds.map(id=>{const scope=campaign?.scopes.find(item=>item.id===id);return <button className="proposal-reference" key={id} onClick={()=>onInspectCampaignScope(id)}><Inbox size={15}/><span><strong>{scope?.title||'Research area for review'}</strong><small>{scope?.status==='pending'?'Awaiting your approval · ':''}Inspect saved area or discuss it</small></span><ArrowUpRight size={15}/></button>;})}</div>}
        {message.role === 'user' && message.id !== 'sending' && <ConversationAttemptHistory attempts={executions.filter(execution => execution.userMessageId === message.id)} legacyFailed={message.responseStatus === 'failed'} disabled={readOnly || pending || !!messageBusy || !provider.configured} retrying={messageBusy === `retry:${message.id}`} onRetry={() => void retryResponse(message.id)}/>}
      </article>; })())}
      {campaignElement}
      {activeExecution && <ActiveConversationExecution execution={activeExecution} reconnecting={executionState.reconnecting} disabled={readOnly} stopping={stopping} onStop={() => void stopResponse()}/>}
      {posting && !activeExecution && <div className="assistant-thinking" role="status"><LoaderCircle size={14} className="spin"/><span>Saving your question…</span></div>}
    </div>
    {unreadActivity && <button className="latest-activity-button button secondary small" onClick={() => { if (messageViewport.current) messageViewport.current.scrollTop = messageViewport.current.scrollHeight; setUnreadActivity(false); followingLatest.current = true; }}><ChevronDown size={14}/>New research activity · Jump to latest</button>}
    <div className="chat-composer-area">
      {(error || executionState.loadError) && <div className="inline-error" role="alert">{error || executionState.loadError}</div>}{readOnly && <div className="note-card">This conversation is read-only. Its saved messages remain available.</div>}{!provider.configured && <div className="inline-error">Connect a model provider in Settings to start chatting.</div>}
      {attachments.length > 0 && <div className="draft-attachments" aria-label="Attachments for this message">{attachments.map((attachment, index) => <div key={`${attachment.fileName}:${index}`}><FileText size={16}/><span><strong>{attachment.fileName}</strong><small>{bytesLabel(new TextEncoder().encode(attachment.content).length)} · chat only</small></span><button className="icon-button" type="button" disabled={pending || attachmentBusy} aria-label={`Remove ${attachment.fileName}`} onClick={() => setAttachments(old => old.filter((_, i) => i !== index))}><X size={15}/></button></div>)}<p>Complete originals will be saved with this message. Large documents use relevant passages and can be read in more detail. They are not added to the research tree.</p></div>}
      {content.length > MAX_MESSAGE_CHARACTERS && <div className="composer-overflow" role="alert"><strong>Your complete paste is preserved.</strong><p>This is longer than the 100,000-character message limit. Attach the full text and write a shorter question to guide Atlas.</p><button type="button" className="button secondary small" disabled={pending || attachmentBusy} onClick={attachDraft}><Paperclip size={15}/>Keep full text as an attachment</button></div>}
      <form className="chat-composer" onSubmit={event => { event.preventDefault(); void send(); }}>
        <label className="sr-only" htmlFor="chat-input">Ask about {scopeLabel === 'Entire workspace' ? nodes.find(node => node.kind === 'workspace')?.title || selected.title : scopeLabel}</label>
        <textarea id="chat-input" ref={textarea} placeholder={attachments.length ? 'What should Atlas do with the attached text?' : 'Ask a question, explore an idea, or say “Research…”'} value={content} aria-describedby="chat-input-count" disabled={loading || pending || !provider.configured || readOnly || !conversationReady} onChange={event => setContent(event.target.value)} onKeyDown={event => { if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing) { event.preventDefault(); void send(); } }} rows={3}/>
        <div className="composer-toolbar"><div className="composer-attachment-actions">{<><input ref={attachmentInput} type="file" className="sr-only" aria-label="Attach text files" accept=".md,.markdown,.txt,.json,text/plain,text/markdown,application/json" multiple disabled={pending || attachmentBusy || readOnly || !conversationReady} onChange={event => void attachFiles(event.target.files)}/><button type="button" className="icon-button" aria-label="Attach text document" title="Markdown, plain text, or JSON · 1 MiB each · up to four files" disabled={pending || attachmentBusy || readOnly || !conversationReady || attachments.length >= MAX_ATTACHMENTS} onClick={() => attachmentInput.current?.click()}>{attachmentBusy ? <LoaderCircle size={16} className="spin"/> : <Paperclip size={17}/>}</button></>}<button type="button" className="text-button composer-import" disabled={readOnly || pending} onClick={onImport}><FileUp size={15}/>Import research</button></div><button className="send-button" type="submit" aria-label="Send message" disabled={!content.trim() || content.length > MAX_MESSAGE_CHARACTERS || loading || pending || attachmentBusy || !provider.configured || readOnly || !conversationReady}>{pending ? <LoaderCircle className="spin" size={16}/> : <ArrowUp size={17}/>}</button></div>
      </form>
      <div className={`composer-input-count ${content.length > MAX_MESSAGE_CHARACTERS ? 'over-limit' : ''}`} id="chat-input-count">{content.length > 2000 && <span>{content.length.toLocaleString()} / 100,000 characters · full text preserved</span>}</div>
      <div className="composer-footer"><span><span className={`provider-dot ${provider.mode === 'demo' ? 'demo' : ''}`}/>{provider.mode === 'demo' ? 'Demo · no live model' : provider.model || provider.label}</span><span><CornerDownLeft size={10}/> to send</span></div>
    </div>
    {contextOpen && inspectedReport && <ChatContextDialog conversationId={conversation?.id || null} report={inspectedReport} onClose={() => setContextOpen(false)}/>}
    {discoverySource && <DiscoverySourceDialog source={discoverySource} onClose={() => setDiscoverySource(null)}/>}

  </aside>;
}
