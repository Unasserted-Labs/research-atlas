import type { ReactNode } from 'react';
import type { CampaignDetail } from './campaignsApi';
import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { ArrowUp, ArrowUpRight, BookOpen, ChevronDown, Compass, Copy, CornerDownLeft, Download, FileText, Inbox, LoaderCircle, Maximize2, MessageSquare, Minimize2, MoreHorizontal, Network, Paperclip, Pencil, ShieldCheck, SlidersHorizontal, Sparkles, X } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { api, errorMessage, nodeScope, safeUrl, serverDate } from './api';
import type { ChatMessage, ProviderInfo, ResearchNode, Scope, Source } from './types';
import type { Conversation, ConversationMode } from './conversationsApi';
import { conversationsApi, copyText, downloadBlob, messageMarkdown, scopeTitle } from './conversationsApi';
import type { SourceSelection } from './ImportResearch';
import { ResearchActivityCard, useResearchActivity } from './ResearchActivity';
import type { ProposalDecision } from './ProposalQueue';
import type { Proposal, ResearchJob } from './types';
import { ChatContextDialog } from './ChatContext';
import { approximateTokens, bytesLabel, contextApi, MAX_ATTACHMENTS, MAX_MESSAGE_CHARACTERS, readTextAttachment, textAttachment } from './contextApi';
import type { ChatAttachment, ContextProfile, ContextProfiles, ContextReport, TextAttachmentInput } from './contextApi';
import { forgetChatDraft, readChatDraft, rememberChatDraft } from './chatDrafts';

interface ReadingPosition { id: string | null; offset: number; top: number; width: number; atBottom: boolean }

export default function ChatPane({ selected, nodes, provider, readOnly = false, structureVersion = 0, focused = false, onToggleFocus, onClose, onSource, proposals, jobs, busy, onDecision, onSelect, onConversation, onWorkspaceChange, jumpToMessageId, onJumpComplete, onResume, conversation, conversationTitle, conversationMode, scopeNodeIds, onEnsureConversation, onModeChange, onConversationSettings, onInspectProposal, onInspectSource, onInspectTopic, referenceSources, conversationReady, campaign, campaignElement, messagesVersion, clearDraftVersion, onStartCampaign, onLinkCampaign, onInspectCampaignScope, primary = false, draftKey }: { draftKey: string; selected: ResearchNode; nodes: ResearchNode[]; provider: ProviderInfo; readOnly?: boolean; structureVersion?: number; focused?: boolean; onToggleFocus?: () => void; onClose?: () => void; onSource?: (selection: SourceSelection) => void; proposals: Proposal[]; jobs: ResearchJob[]; busy: string | null; onDecision: (proposal: Proposal, decision: ProposalDecision) => void; onSelect: (id: string, evidence?: boolean) => void; onConversation: (nodeId: string, messageId?: string | null) => void; onWorkspaceChange: () => Promise<void>; jumpToMessageId?: string | null; onJumpComplete: () => void; onResume: () => void; conversation: Conversation | null; conversationTitle: string; conversationMode: ConversationMode; scopeNodeIds: string[]; onEnsureConversation: () => Promise<Conversation>; onModeChange: (mode: ConversationMode) => Promise<void>; onConversationSettings: () => void; onInspectProposal: (proposal: Proposal) => void; onInspectSource: (source: Source) => void; primary?: boolean; onInspectTopic: (nodeId: string) => void; referenceSources: Source[]; conversationReady: boolean; campaign: CampaignDetail | null; campaignElement: ReactNode; messagesVersion: number; clearDraftVersion: number; onStartCampaign: (objective: string, profile: ContextProfile) => void; onLinkCampaign: () => void; onInspectCampaignScope: (scopeId: string) => void }) {
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [scope, setScope] = useState<Scope | null>(null);
  const [content, setContent] = useState(() => readChatDraft(draftKey)?.content || '');
  const [attachments, setAttachments] = useState<TextAttachmentInput[]>(() => readChatDraft(draftKey)?.attachments || []);
  const [profile, setProfile] = useState<ContextProfile>(() => readChatDraft(draftKey)?.profile || conversation?.contextProfile || 'balanced');
  const [profiles, setProfiles] = useState<ContextProfiles | null>(null), [contextOpen, setContextOpen] = useState(false);
  const [inspectedReport, setInspectedReport] = useState<ContextReport | undefined>(), [profileError, setProfileError] = useState('');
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
  useEffect(() => {
    const controller = new AbortController();
    contextApi.profiles(controller.signal).then(value => { if (!controller.signal.aborted) { setProfiles(value); setProfileError(''); } }).catch(reason => { if (!controller.signal.aborted) setProfileError(errorMessage(reason)); });
    return () => controller.abort();
  }, [provider.mode, provider.model]);
  const [pending, setPending] = useState(false);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [showScope, setShowScope] = useState(false);
  const [includeRelated, setIncludeRelated] = useState(false);
  const activityVersion = jobs.map(job => `${job.id}:${job.status}`).join('|') + proposals.map(proposal => `${proposal.id}:${proposal.status}`).join('|');
  const activity = useResearchActivity(selected.id, activityVersion, conversation?.id || null);
  const [modeBusy, setModeBusy] = useState(false), [menuOpen, setMenuOpen] = useState(false), [copied, setCopied] = useState<string | null>(null);
  const pendingRef = useRef(false);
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
    if (!conversation?.id) { setLoading(false); return; }
    if (pendingRef.current) return;
    setLoading(true); setError('');
    conversationsApi.messages(conversation.id, controller.signal)
      .then(history => { if (!controller.signal.aborted && !pendingRef.current) setMessages(history); })
      .catch(err => { if (!controller.signal.aborted) setError(errorMessage(err)); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [conversation?.id, messagesVersion]);
  useEffect(() => {
    const controller = new AbortController();
    const read = conversation ? conversationsApi.scope(conversation.id, includeRelated, controller.signal) : api.scope(effectiveScopeIds[0], controller.signal, includeRelated);
    read.then(context => { if (!controller.signal.aborted) setScope(context); }).catch(() => {});
    return () => controller.abort();
  }, [conversation?.id, effectiveScopeIds.join('|'), selected.updatedAt, nodes.length, includeRelated, structureVersion]);
  useEffect(() => { const viewport = messageViewport.current; if (viewport && followingLatest.current) viewport.scrollTo({ top: viewport.scrollHeight, behavior: window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' }); }, [messages, pending]);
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
  async function send(text = content) {
    if (!text.trim() || pending || attachmentBusy || !provider.configured || readOnly || !conversationReady) return;
    if (text.length > MAX_MESSAGE_CHARACTERS) { setError('Your complete text is still here. Keep the message within 100,000 characters or attach it as a document before sending.'); return; }
    const prompt = text;
    if (conversationMode === 'research' && !campaign && !conversation?.proposalId) {
      if (attachments.length) { setError('These attachments belong to this chat. Switch to Ask to discuss them, or import the documents into research before starting this objective.'); return; }
      onStartCampaign(prompt, profile); return;
    }
    pendingRef.current = true; followingLatest.current = true; setPending(true); setError('');
    const optimistic: ChatMessage = { id: 'sending', nodeId: selected.id, role: 'user', content: prompt, createdAt: new Date().toISOString(), citations: [], scopeNodeIds: [] };
    setMessages(old => [...old, optimistic]);
    try {
      const saved = await onEnsureConversation();
      if (!mounted.current) return;
      const result = await conversationsApi.send(saved.id, prompt, includeRelated, crypto.randomUUID(), profile, attachments);
      forgetChatDraft(draftKey); forgetChatDraft(`${selected.workspaceId}:${saved.id}`);
      if (mounted.current) { setContent(''); setAttachments([]); setMessages(old => [...old.filter(m => m.id !== 'sending' && m.id !== result.user.id && m.id !== result.assistant.id), result.user, result.assistant]); void onWorkspaceChange(); void activity.refresh(); }
    } catch (err) {
      if (mounted.current) { setError(errorMessage(err)); setMessages(old => old.filter(m => m.id !== 'sending')); if (conversation) conversationsApi.messages(conversation.id).then(history => { if (mounted.current) setMessages(history); }).catch(() => {}); }
    } finally { pendingRef.current = false; if (mounted.current) { setPending(false); setLoading(false); textarea.current?.focus(); } }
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
  const startsResearch = conversationMode === 'research' && !campaign && !conversation?.proposalId;
  const prompts = startsResearch ? ['Establish a reliable approach to evaluating research sources', 'Identify and resolve the most important gap in this knowledge'] : ['What do we know so far?', 'What needs approval?', 'Explain the main ideas in this scope'];
  async function changeMode(mode: ConversationMode) { if (mode === conversationMode || modeBusy || pending) return; if (mode === 'research' && !campaign && attachments.length) { setError('Your attachments are kept in this Ask draft. Send them here or remove them before starting a research objective.'); return; } setModeBusy(true); setError(''); try { await onModeChange(mode); } catch (reason) { setError(errorMessage(reason)); } finally { if (mounted.current) setModeBusy(false); } }
  async function copyMessage(message: ChatMessage) { try { await copyText(messageMarkdown(message, sources, proposals, campaign?.scopes)); setCopied(message.id); setTimeout(() => { if (mounted.current) setCopied(null); }, 2000); } catch (reason) { setError(errorMessage(reason)); } }
  async function exportChat(format: 'md' | 'json' | 'copy') { if (!conversation) return; try { const blob = await conversationsApi.export(conversation.id, format === 'json' ? 'json' : 'md'); if (format === 'copy') { await copyText(await blob.text()); setCopied('chat'); } else downloadBlob(blob, `atlas-chat-${conversation.id}.${format}`); setMenuOpen(false); } catch (reason) { setError(errorMessage(reason)); } }
  const timeline = [...messages.map(message => ({ type: 'message' as const, createdAt: message.createdAt, id: message.id, message })), ...activity.events.map(event => ({ type: 'activity' as const, createdAt: event.createdAt, id: event.id, event }))].sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  return <aside className={`chat-pane ${primary ? 'primary-conversation' : ''}`} aria-label="Scoped research chat">
    <header className="chat-header"><div><span className="tiny-eyebrow">{focused ? 'FOCUSED CONVERSATION' : conversation?.proposalId ? 'PROPOSAL DISCUSSION · ASK' : conversationMode === 'ask' ? 'ASK · UNDERSTAND YOUR RESEARCH' : 'RESEARCH · CHOOSE A DIRECTION'}</span><h2><MessageSquare size={17}/><span>{conversationTitle}</span></h2></div><div className="chat-header-actions"><button className="icon-button" aria-label="Conversation settings" title="Rename chat or change its knowledge scope" onClick={onConversationSettings} disabled={pending || readOnly}><Pencil size={16}/></button><div className="chat-actions-menu"><button className="icon-button" aria-label="Conversation actions" aria-expanded={menuOpen} onClick={() => setMenuOpen(value => !value)}><MoreHorizontal size={18}/></button>{menuOpen && <div className="chat-actions-popover"><button disabled={!conversation || !messages.length} onClick={() => void exportChat('copy')}><Copy size={15}/>Copy whole chat</button><button disabled={!conversation} onClick={() => void exportChat('md')}><Download size={15}/>Export Markdown</button><button disabled={!conversation} onClick={() => void exportChat('json')}><Download size={15}/>Export JSON</button><p>Includes saved source and proposal references.</p><button className="text-button" onClick={() => setMenuOpen(false)}>Close menu</button></div>}</div>{onToggleFocus && <button ref={focusButton} className={`chat-focus-toggle ${focused ? 'button subtle-button small' : 'icon-button'}`} onClick={toggleFocus} aria-label={focused ? 'Exit chat focus' : 'Focus research chat'} title={focused ? 'Return to the workspace (Escape)' : 'Focus this conversation'}>{focused ? <><Minimize2 size={17}/><span>Back to workspace</span></> : <Maximize2 size={17}/>}</button>}{onClose && !focused && !primary && <button className="icon-button mobile-chat-close" onClick={onClose} aria-label="Close chat"><ChevronDown size={18}/></button>}</div></header>
    <button className={`scope-selector ${showScope ? 'expanded' : ''}`} onClick={() => setShowScope(!showScope)} aria-expanded={showScope}><span className="scope-selector-icon">{wholeWorkspace ? <Compass size={15}/> : <Network size={15}/>}</span><span><small>KNOWLEDGE SCOPE</small><strong>{scopeLabel}</strong></span><ChevronDown size={14}/></button>
    {showScope && <div className="scope-detail"><p>{wholeWorkspace ? 'Answers can draw from every active topic in this workspace.' : 'Answers use the selected branches and their descendants. Ancestor briefs provide context; associated evidence is included.'} This scope stays with the chat when you explore the map.</p><div><span>{scope?.nodeIds.length ?? scopedNodes.length} topics</span><span>{scope?.findingCount ?? 0} findings</span><span>{scope?.sourceCount ?? 0} sources</span></div><label className="scope-related-toggle"><input type="checkbox" checked={includeRelated} disabled={pending || readOnly} onChange={event => setIncludeRelated(event.target.checked)}/><span>Include related topics<small>Expand context through the relationships you’ve added.</small></span></label><div className="chat-scope-topics">{effectiveScopeIds.map(id=>{const node=nodes.find(item=>item.id===id);return node&&<button className="reference-chip" key={id} onClick={()=>onInspectTopic(id)}><BookOpen size={14}/>{node.kind==='workspace'?'Inspect workspace knowledge':node.title}<ArrowUpRight size={13}/></button>;})}</div><button className="text-button" disabled={pending || readOnly} onClick={onConversationSettings}>Change knowledge scope<ArrowUpRight size={14}/></button>{scope?.truncated && <p className="warning-text">Some saved evidence exceeds the context budget. A narrower scope can make the answer more focused.</p>}</div>}
    <div className="conversation-tools"><span title="Conversation messages and the latest 200 research updates">{conversation?.proposalId ? 'Discuss before deciding' : 'Messages & recent activity'}</span><div className="conversation-research-tools"><button className="text-button" disabled={readOnly || pending} onClick={onLinkCampaign}><Network size={14}/>Use existing research</button><button className="text-button" disabled={readOnly || !provider.configured || !!busy} onClick={onResume}><Sparkles size={14}/>{campaign ? 'Research progress' : 'Resume research'}</button></div></div>
    {copied === 'chat' && <div className="copy-notice" role="status">Conversation copied with references.</div>}
    {activity.events.length >= 200 && <p className="activity-history-limit">Showing the latest 200 research updates. Earlier updates are not displayed in this view.</p>}
    {activity.error && <div className="activity-load-error" role="status"><span>Research activity is temporarily unavailable.</span><button className="text-button" onClick={() => void activity.refresh()}>Retry</button></div>}
    <div className="chat-messages" ref={messageViewport} aria-live="polite" onScroll={() => { const viewport = messageViewport.current; if (!viewport) return; followingLatest.current = viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop < 60; if (followingLatest.current) setUnreadActivity(false); if (focused && Math.abs(viewport.scrollTop - focusedScrollTop.current) > 1) scrolledWhileFocused.current = true; }}>
      {campaignElement}
      {loading || !conversationReady ? <div className="chat-loading"><LoaderCircle className="spin" size={19}/><span>Opening conversation…</span></div> : timeline.length === 0 && !campaign ? <div className="chat-welcome"><span className="welcome-orbit"><Sparkles size={26}/></span><h3>{startsResearch ? 'What should this research achieve?' : 'What would you like to understand?'}</h3><p>{startsResearch ? 'Set an objective, approve meaningful areas, and let Atlas investigate within the limits you choose.' : 'Learn, connect ideas, or discuss a proposed direction. Questions explain your saved knowledge without starting new research.'}</p><div className="chat-suggestions">{prompts.map(prompt => <button key={prompt} disabled={!provider.configured || readOnly} onClick={() => void send(prompt)}><span>{prompt}</span><ArrowUpRight size={13}/></button>)}</div><span className="chat-scope-note"><ShieldCheck size={13}/> {conversationMode === 'ask' ? 'Explains knowledge · never starts research' : 'Research requires your approval'}</span></div> : timeline.map(item => item.type === 'activity' ? <ResearchActivityCard key={`activity:${item.id}`} event={item.event} onInspect={onInspectProposal} nodes={nodes} jobs={jobs} proposals={proposals} busy={busy} readOnly={readOnly} onDecision={onDecision} onSelect={onSelect} onConversation={onConversation} onSource={onSource}/> : (() => { const message = item.message; return <article key={message.id} data-message-id={message.id} className={`chat-message ${message.role}`}>
        <div className="message-meta">{message.role === 'assistant' ? <><span className="mini-ai-avatar"><Sparkles size={11}/></span><strong>Atlas</strong></> : <><span className="user-avatar">Y</span><strong>You</strong></>}<time dateTime={message.createdAt} title={serverDate(message.createdAt).toLocaleString()}>{serverDate(message.createdAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}</time><button className="icon-button message-copy" aria-label={copied === message.id ? 'Message copied' : 'Copy message'} title="Copy message with references" onClick={() => void copyMessage(message)}><Copy size={14}/>{copied === message.id && <span>Copied</span>}</button></div>
        <div className="message-body"><ReactMarkdown remarkPlugins={[remarkGfm]} components={{ a: ({ href, children }) => <a href={href && safeUrl(href)} target="_blank" rel="noopener noreferrer">{children}</a> }}>{message.content}</ReactMarkdown></div>
        {!!message.attachments?.length && <div className="saved-chat-attachments" aria-label="Saved chat attachments">{message.attachments.map(attachment => <button className="chat-attachment-download" key={attachment.id} onClick={() => void downloadAttachment(attachment)}><FileText size={16}/><span><strong>{attachment.fileName}</strong><small>{bytesLabel(attachment.byteCount)} · complete original</small></span><Download size={15}/></button>)}</div>}
        {message.role === 'assistant' && message.contextReport && <button className="message-context-button text-button" onClick={() => { setInspectedReport(message.contextReport!); setContextOpen(true); }}><SlidersHorizontal size={14}/>Context used · ~{message.contextReport.estimatedInputTokens.toLocaleString()} tokens{message.contextReport.knowledgeTruncated || message.contextReport.historyMessagesOmitted > 0 || message.contextReport.attachments.some(item => item.truncated) ? ' · selected context' : ''}</button>}
        {message.citations.length > 0 && <div className="message-citations">{message.citations.map((id, index) => { const source = sources.find(item => item.id === id); return source ? <button className="reference-chip" key={id} onClick={() => onInspectSource(source)}><BookOpen size={13}/>{index + 1}. {source.title}{['importedCitation','externalAgent'].includes(source.origin || '') && <span className="source-unverified-label">Unverified pointer</span>}</button> : null; })}</div>}
        {!!message.proposalIds?.length && <div className="message-proposal-references" aria-label="Referenced research proposals">{message.proposalIds.map(id => { const proposal = proposals.find(item => item.id === id); return proposal ? <button className="proposal-reference" key={id} onClick={() => onInspectProposal(proposal)}><Inbox size={15}/><span><strong>{proposal.title}</strong><small>{proposal.status === 'pending' ? 'Awaiting your review' : proposal.status === 'deferred' ? 'Saved for later' : proposal.status === 'approved' ? 'Approved' : 'Rejected'} · Inspect or discuss</small></span><ArrowUpRight size={15}/></button> : null; })}</div>}
        {!!message.campaignScopeIds?.length && <div className="message-proposal-references" aria-label="Referenced campaign areas">{message.campaignScopeIds.map(id=>{const scope=campaign?.scopes.find(item=>item.id===id);return <button className="proposal-reference" key={id} onClick={()=>onInspectCampaignScope(id)}><Inbox size={15}/><span><strong>{scope?.title||'Research area for review'}</strong><small>{scope?.status==='pending'?'Awaiting your approval · ':''}Inspect saved area or discuss it</small></span><ArrowUpRight size={15}/></button>;})}</div>}
        {message.role === 'user' && message.responseStatus === 'failed' && <p className="message-response-status">Your question was saved, but its response did not complete. Send a new message to try again.</p>}
      </article>; })())}
      {pending && <div className="assistant-thinking"><span className="mini-ai-avatar"><Sparkles size={12}/></span><span>Looking through this scope</span><span className="typing-dots"><i/><i/><i/></span></div>}
    </div>
    {unreadActivity && <button className="latest-activity-button button secondary small" onClick={() => { if (messageViewport.current) messageViewport.current.scrollTop = messageViewport.current.scrollHeight; setUnreadActivity(false); followingLatest.current = true; }}><ChevronDown size={14}/>New research activity · Jump to latest</button>}
    <div className="chat-composer-area">
      <div className="conversation-mode-row"><div className="conversation-mode-switch" role="group" aria-label="Conversation mode"><button type="button" aria-pressed={conversationMode === 'ask'} disabled={pending || modeBusy || readOnly || !conversationReady} onClick={() => void changeMode('ask')}><MessageSquare size={14}/>Ask</button><button type="button" aria-pressed={conversationMode === 'research'} disabled={pending || modeBusy || readOnly || !conversationReady || !!conversation?.proposalId} onClick={() => void changeMode('research')}><Sparkles size={14}/>Research</button></div><span>{modeBusy ? 'Saving mode…' : startsResearch ? 'Start an objective with reviewable limits' : campaign ? 'Questions explain this campaign; use controls to change work' : 'Explain, without starting work'}</span></div>
      {error && <div className="inline-error" role="alert">{error}</div>}{readOnly && <div className="note-card">Restore this archived research to continue its conversation.</div>}{!provider.configured && <div className="inline-error">Connect a model provider in Settings to start chatting.</div>}
      {!startsResearch && <div className="composer-context-controls"><label><span>Context</span><select aria-label="Chat context budget" value={profile} disabled={pending || readOnly || !conversationReady} onChange={event => setProfile(event.target.value as ContextProfile)}>{profiles ? profiles.profiles.map(option => <option key={option.id} value={option.id} disabled={!option.available}>{option.label}{option.available ? ` · ${option.inputTokenBudget.toLocaleString()}` : ' · unavailable'}</option>) : <><option value="economy">Economy · 16,384</option><option value="balanced">Balanced · 32,768</option><option value="extended">Extended · 65,536</option><option value="maximum" disabled>Maximum · unavailable</option></>}</select></label><button className="text-button" disabled={pending || attachmentBusy || !conversationReady} onClick={() => { setInspectedReport(undefined); setContextOpen(true); }}><SlidersHorizontal size={14}/>Inspect context</button></div>}
      {profileError && <p className="field-hint">Could not load model context metadata. Sending still validates the selected budget.</p>}
      {attachments.length > 0 && <div className="draft-attachments" aria-label="Attachments for this message">{attachments.map((attachment, index) => <div key={`${attachment.fileName}:${index}`}><FileText size={16}/><span><strong>{attachment.fileName}</strong><small>{bytesLabel(new TextEncoder().encode(attachment.content).length)} · chat only</small></span><button className="icon-button" type="button" disabled={pending || attachmentBusy} aria-label={`Remove ${attachment.fileName}`} onClick={() => setAttachments(old => old.filter((_, i) => i !== index))}><X size={15}/></button></div>)}<p>Complete originals will be saved with this message. Large documents use relevant passages and can be read in more detail. They are not added to the research tree.</p></div>}
      {content.length > MAX_MESSAGE_CHARACTERS && <div className="composer-overflow" role="alert"><strong>Your complete paste is preserved.</strong><p>This is longer than the 100,000-character message limit.{startsResearch ? ' Shorten the objective, or switch to Ask and attach the full document.' : ' Attach the full text and write a shorter question to guide Atlas.'}</p>{!startsResearch && <button type="button" className="button secondary small" disabled={pending || attachmentBusy} onClick={attachDraft}><Paperclip size={15}/>Keep full text as an attachment</button>}</div>}
      <form className="chat-composer" onSubmit={event => { event.preventDefault(); void send(); }}>
        <label className="sr-only" htmlFor="chat-input">Ask about {scopeLabel === 'Entire workspace' ? nodes.find(node => node.kind === 'workspace')?.title || selected.title : scopeLabel}</label>
        <textarea id="chat-input" ref={textarea} placeholder={startsResearch ? 'Describe what this research should establish…' : attachments.length ? 'What should Atlas do with the attached text?' : campaign ? 'Ask about the objective, findings, or proposed areas…' : 'Ask a question about this knowledge…'} value={content} aria-describedby="chat-input-count" disabled={pending || !provider.configured || readOnly || !conversationReady} onChange={event => setContent(event.target.value)} onKeyDown={event => { if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing) { event.preventDefault(); void send(); } }} rows={3}/>
        <div className="composer-toolbar"><div className="composer-attachment-actions">{!startsResearch && <><input ref={attachmentInput} type="file" className="sr-only" aria-label="Attach text files" accept=".md,.markdown,.txt,.json,text/plain,text/markdown,application/json" multiple disabled={pending || attachmentBusy || readOnly || !conversationReady} onChange={event => void attachFiles(event.target.files)}/><button type="button" className="icon-button" aria-label="Attach text document" title="Markdown, plain text, or JSON · 1 MiB each · up to four files" disabled={pending || attachmentBusy || readOnly || !conversationReady || attachments.length >= MAX_ATTACHMENTS} onClick={() => attachmentInput.current?.click()}>{attachmentBusy ? <LoaderCircle size={16} className="spin"/> : <Paperclip size={17}/>}</button></>}<span><FileText size={12}/>{scope?.sourceCount ?? sources.length} sources in scope</span></div><button className="send-button" type="submit" aria-label={startsResearch ? 'Set research objective' : 'Send message'} disabled={!content.trim() || content.length > MAX_MESSAGE_CHARACTERS || pending || attachmentBusy || !provider.configured || readOnly || !conversationReady}>{pending ? <LoaderCircle className="spin" size={16}/> : <ArrowUp size={17}/>}</button></div>
      </form>
      <div className={`composer-input-count ${content.length > MAX_MESSAGE_CHARACTERS ? 'over-limit' : ''}`} id="chat-input-count"><span>{content.length.toLocaleString()} / 100,000 characters</span><span title="Estimate for the typed message only; workspace context, history, and attachments are counted in Inspect context.">~{approximateTokens(content).toLocaleString()} message tokens</span></div>
      <div className="composer-footer"><span><span className={`provider-dot ${provider.mode === 'demo' ? 'demo' : ''}`}/>{provider.mode === 'demo' ? 'Demo · no live model' : provider.model || provider.label}</span><span><CornerDownLeft size={10}/> to send</span></div>
    </div>
    {contextOpen && <ChatContextDialog conversationId={conversation?.id || null} draft={{ content, includeRelated, contextProfile: profile, attachments }} profiles={profiles} savedReport={inspectedReport} readOnly={readOnly || pending || !provider.configured} onClose={() => setContextOpen(false)} onEnsureConversation={onEnsureConversation}/>}

  </aside>;
}
