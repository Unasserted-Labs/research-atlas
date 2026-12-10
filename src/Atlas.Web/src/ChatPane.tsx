import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { ArrowUp, ArrowUpRight, BookOpen, ChevronDown, Compass, CornerDownLeft, FileText, LoaderCircle, Maximize2, MessageSquare, Minimize2, Network, ShieldCheck, Sparkles } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { api, errorMessage, nodeScope, safeUrl } from './api';
import type { ChatMessage, ProviderInfo, ResearchNode, Scope } from './types';
import type { SourceSelection } from './ImportResearch';

interface ReadingPosition { id: string | null; offset: number; top: number; width: number; atBottom: boolean }

export default function ChatPane({ selected, nodes, provider, readOnly = false, structureVersion = 0, focused = false, onToggleFocus, onClose, onSource }: { selected: ResearchNode; nodes: ResearchNode[]; provider: ProviderInfo; readOnly?: boolean; structureVersion?: number; focused?: boolean; onToggleFocus?: () => void; onClose?: () => void; onSource?: (selection: SourceSelection) => void }) {
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [scope, setScope] = useState<Scope | null>(null);
  const [content, setContent] = useState('');
  const [pending, setPending] = useState(false);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [showScope, setShowScope] = useState(false);
  const [includeRelated, setIncludeRelated] = useState(false);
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
  const scopedNodes = nodeScope(nodes, selected.id);
  const sources = nodes.flatMap(n => n.sources);
  useEffect(() => {
    mounted.current = true;
    const controller = new AbortController();
    setLoading(true); setError('');
    api.messages(selected.id, controller.signal)
      .then(history => { if (!controller.signal.aborted) setMessages(history); })
      .catch(err => { if (err.name !== 'AbortError') setError(errorMessage(err)); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => { mounted.current = false; controller.abort(); };
  }, [selected.id]);
  useEffect(() => {
    const controller = new AbortController();
    api.scope(selected.id, controller.signal, includeRelated).then(context => { if (!controller.signal.aborted) setScope(context); }).catch(() => {});
    return () => controller.abort();
  }, [selected.id, selected.updatedAt, nodes.length, includeRelated, structureVersion]);
  useEffect(() => { const viewport = messageViewport.current; if (viewport) viewport.scrollTo({ top: viewport.scrollHeight, behavior: window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' }); }, [messages, pending]);
  async function send(text = content) {
    if (!text.trim() || pending || !provider.configured || readOnly) return;
    const prompt = text.trim(); setPending(true); setError(''); setContent('');
    const optimistic: ChatMessage = { id: 'sending', nodeId: selected.id, role: 'user', content: prompt, createdAt: new Date().toISOString(), citations: [], scopeNodeIds: [] };
    setMessages(old => [...old, optimistic]);
    try {
      const result = await api.send(selected.id, prompt, includeRelated);
      if (mounted.current) setMessages(old => [...old.filter(m => m.id !== 'sending'), result.user, result.assistant]);
    } catch (err) {
      if (mounted.current) { setError(errorMessage(err)); setContent(prompt); setMessages(old => old.filter(m => m.id !== 'sending')); api.messages(selected.id).then(history => { if (mounted.current) setMessages(history); }).catch(() => {}); }
    } finally { if (mounted.current) { setPending(false); textarea.current?.focus(); } }
  }
  const prompts = selected.kind === 'workspace' ? ['What do we know so far?', 'What should I explore next?', 'Find connections across my research'] : ['Summarize what we know', 'What is still uncertain?', 'How does this connect to the parent topic?'];
  return <aside className="chat-pane" aria-label="Scoped research chat">
    <header className="chat-header"><div><span className="tiny-eyebrow">{focused ? 'FOCUSED CONVERSATION' : 'YOUR RESEARCH COMPANION'}</span><h2><MessageSquare size={16}/> Ask Atlas</h2></div><div className="chat-header-actions">{onToggleFocus && <button ref={focusButton} className={`chat-focus-toggle ${focused ? 'button subtle-button small' : 'icon-button'}`} onClick={toggleFocus} aria-label={focused ? 'Exit chat focus' : 'Focus research chat'} title={focused ? 'Return to the workspace (Escape)' : 'Focus this conversation'}>{focused ? <><Minimize2 size={17}/><span>Back to workspace</span></> : <Maximize2 size={17}/>}</button>}{onClose && !focused && <button className="icon-button mobile-chat-close" onClick={onClose} aria-label="Close chat"><ChevronDown size={18}/></button>}</div></header>
    <button className={`scope-selector ${showScope ? 'expanded' : ''}`} onClick={() => setShowScope(!showScope)} aria-expanded={showScope}><span className="scope-selector-icon">{selected.kind === 'workspace' ? <Compass size={15}/> : <Network size={15}/>}</span><span><small>CHATTING WITH</small><strong>{selected.kind === 'workspace' ? 'Your entire workspace' : selected.title}</strong></span><ChevronDown size={14}/></button>
    {showScope && <div className="scope-detail"><p>{selected.kind === 'workspace' ? 'Answers can draw from every topic in your workspace.' : 'Answers use this topic and its descendants. Ancestor briefs provide context. Associated evidence is included; related-topic evidence is included only when you choose it.'}</p><div><span>{scope?.nodeIds.length ?? scopedNodes.length} topics</span><span>{scope?.findingCount ?? 0} findings</span><span>{scope?.sourceCount ?? 0} sources</span></div><label className="scope-related-toggle"><input type="checkbox" checked={includeRelated} disabled={pending || readOnly} onChange={event => setIncludeRelated(event.target.checked)}/><span>Include related topics<small>Expand context through the relationships you’ve added.</small></span></label>{scope?.truncated && <p className="warning-text">This branch exceeds the context budget. Some evidence is omitted; narrow your scope for a more focused answer.</p>}</div>}
    <div className="chat-messages" ref={messageViewport} aria-live="polite" onScroll={() => { if (focused && messageViewport.current && Math.abs(messageViewport.current.scrollTop - focusedScrollTop.current) > 1) scrolledWhileFocused.current = true; }}>
      {loading ? <div className="chat-loading"><LoaderCircle className="spin" size={19}/><span>Opening conversation…</span></div> : messages.length === 0 ? <div className="chat-welcome"><span className="welcome-orbit"><Sparkles size={26}/></span><h3>Follow your curiosity.</h3><p>Ask a question, connect ideas, or make sense of what you’ve discovered.</p><div className="chat-suggestions">{prompts.map(prompt => <button key={prompt} disabled={!provider.configured || readOnly} onClick={() => void send(prompt)}><span>{prompt}</span><ArrowUpRight size={13}/></button>)}</div><span className="chat-scope-note"><ShieldCheck size={13}/> Uses your selected research scope</span></div> : messages.map(message => <article key={message.id} data-message-id={message.id} className={`chat-message ${message.role}`}>
        <div className="message-meta">{message.role === 'assistant' ? <><span className="mini-ai-avatar"><Sparkles size={11}/></span><strong>Atlas</strong></> : <><span className="user-avatar">Y</span><strong>You</strong></>}<span>{new Date(message.createdAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}</span></div>
        <div className="message-body"><ReactMarkdown remarkPlugins={[remarkGfm]} components={{ a: ({ href, children }) => <a href={href && safeUrl(href)} target="_blank" rel="noopener noreferrer">{children}</a> }}>{message.content}</ReactMarkdown></div>
        {message.citations.length > 0 && <div className="message-citations">{message.citations.map((id, index) => { const source = sources.find(s => s.id === id); const href = source && safeUrl(source.url); return source && href ? source.origin === 'importedMarkdown' && source.importId && onSource ? <button className="import-line-link" key={id} onClick={() => onSource({importId:source.importId!,fileName:source.title,startLine:source.startLine,endLine:source.endLine})}><FileText size={11}/>{index + 1}. Original · {source.title}</button> : <a key={id} href={href} target="_blank" rel="noopener noreferrer"><BookOpen size={11}/>{index + 1}. {source.title}{source.origin === 'importedCitation' && <span className="source-unverified-label">Unverified pointer</span>}</a> : null; })}</div>}
      </article>)}
      {pending && <div className="assistant-thinking"><span className="mini-ai-avatar"><Sparkles size={12}/></span><span>Looking through this scope</span><span className="typing-dots"><i/><i/><i/></span></div>}
    </div>
    <div className="chat-composer-area">{error && <div className="inline-error" role="alert">{error}</div>}{readOnly && <div className="note-card">Restore this archived research to continue its conversation.</div>}{!provider.configured && <div className="inline-error">Connect a model provider in Settings to start chatting.</div>}<form className="chat-composer" onSubmit={event => { event.preventDefault(); void send(); }}><label className="sr-only" htmlFor="chat-input">Ask about {selected.title}</label><textarea id="chat-input" ref={textarea} placeholder="Ask about this research…" value={content} maxLength={8000} disabled={pending || !provider.configured || readOnly} onChange={event => setContent(event.target.value)} onKeyDown={event => { if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing) { event.preventDefault(); void send(); } }} rows={3}/><div className="composer-toolbar"><span><FileText size={12}/>{scope?.sourceCount ?? sources.length} sources in scope</span><button className="send-button" type="submit" aria-label="Send message" disabled={!content.trim() || pending || !provider.configured || readOnly}>{pending ? <LoaderCircle className="spin" size={16}/> : <ArrowUp size={17}/>}</button></div></form><div className="composer-footer"><span><span className={`provider-dot ${provider.mode === 'demo' ? 'demo' : ''}`}/>{provider.mode === 'demo' ? 'Demo · no live model' : provider.model || provider.label}</span><span><CornerDownLeft size={10}/> to send</span></div></div>
  </aside>;
}
