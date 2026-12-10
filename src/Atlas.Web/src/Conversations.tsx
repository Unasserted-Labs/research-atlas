import { useCallback, useEffect, useRef, useState } from 'react';
import { Archive, Check, LoaderCircle, MessageSquare, Search } from 'lucide-react';
import { Modal } from './Dialogs';
import { errorMessage, serverDate } from './api';
import { conversationsApi, relativeAge, scopeTitle } from './conversationsApi';
import type { Conversation, ConversationMode, ConversationSettings } from './conversationsApi';
import type { ResearchNode } from './types';

export function useConversations(workspaceId: string | null) {
  const [items, setItems] = useState<Conversation[]>([]), [error, setError] = useState(''), [loaded, setLoaded] = useState(false);
  const [selectedId, setSelectedId] = useState<string | null>(() => { try { return localStorage.getItem(`atlas.conversation.${workspaceId}`); } catch { return null; } });
  const [session, setSession] = useState(() => selectedId || crypto.randomUUID());
  const [draftMode, setDraftMode] = useState<ConversationMode>('ask');
  const [draftScopes, setDraftScopes] = useState<string[]>([]);
  const [draftTitle, setDraftTitle] = useState('New chat');
  const sequence = useRef(0), controller = useRef<AbortController | null>(null), creating = useRef<Promise<Conversation> | null>(null);
  const activeSession = useRef(session); activeSession.current = session;
  const currentId = useRef(selectedId); currentId.current = selectedId;
  const remember = (id: string | null) => { currentId.current = id; setSelectedId(id); try { if (id) localStorage.setItem(`atlas.conversation.${workspaceId}`, id); else localStorage.removeItem(`atlas.conversation.${workspaceId}`); } catch { /* Storage may be disabled. */ } };
  const refresh = useCallback(async () => {
    if (!workspaceId) return;
    const serial = ++sequence.current, signal = controller.current?.signal;
    try { const list = await conversationsApi.list(signal); if (!signal?.aborted && serial === sequence.current) { setItems(list); setError(''); setLoaded(true); } }
    catch (reason) { if (!signal?.aborted && serial === sequence.current) { setError(errorMessage(reason)); setLoaded(true); } }
  }, [workspaceId]);
  useEffect(() => {
    const abort = new AbortController(); controller.current = abort; let running = false;
    const visibleRefresh = async () => { if (document.hidden || running) return; running = true; await refresh(); running = false; };
    void refresh(); const timer = setInterval(() => void visibleRefresh(), 3000); document.addEventListener('visibilitychange', visibleRefresh);
    return () => { abort.abort(); clearInterval(timer); document.removeEventListener('visibilitychange', visibleRefresh); };
  }, [refresh]);
  const selected = items.find(item => item.id === selectedId) || null;
  useEffect(() => { if (loaded && selectedId && !selected) remember(null); }, [loaded, selectedId, selected]);
  function upsert(item: Conversation) { ++sequence.current; setItems(old => [item, ...old.filter(existing => existing.id !== item.id)].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))); }
  function choose(item: Conversation) { upsert(item); remember(item.id); setSession(item.id); setDraftScopes(item.scopeNodeIds); setDraftMode(item.mode); }
  function start(scopes: string[], mode: ConversationMode = 'ask') { remember(null); const key = crypto.randomUUID(); activeSession.current = key; setSession(key); setDraftScopes(scopes); setDraftMode(mode); setDraftTitle('New chat'); creating.current = null; }
  async function ensure(fallbackScope: string) {
    if (selected) return selected;
    if (creating.current) return creating.current;
    const requestedSession = session;
    const promise = conversationsApi.create({ title: draftTitle, mode: draftMode, scopeNodeIds: draftScopes.length ? draftScopes : [fallbackScope] }); creating.current = promise;
    try { const item = await promise; if (controller.current?.signal.aborted) return item; upsert(item); if (activeSession.current === requestedSession) remember(item.id); return item; }
    finally { if (creating.current === promise) creating.current = null; }
  }
  async function update(settings: ConversationSettings) {
    if (selected) { const item = await conversationsApi.update(selected.id, settings); upsert(item); if (settings.archived) start(selected.scopeNodeIds); return; }
    if (settings.mode) setDraftMode(settings.mode); if (settings.scopeNodeIds) setDraftScopes(settings.scopeNodeIds); if (settings.title) setDraftTitle(settings.title);
  }
  return { items, selected, selectedId, session, loaded, error, refresh, choose, start, ensure, update, upsert, mode: selected?.mode || draftMode, scopes: selected?.scopeNodeIds || draftScopes, title: selected?.title || draftTitle };
}

export function ConversationList({ items, selectedId, error, onSelect, onRetry }: { items: Conversation[]; selectedId: string | null; error: string; onSelect: (item: Conversation) => void; onRetry: () => void }) {
  const [query, setQuery] = useState('');
  return <section className="conversation-sidebar" aria-label="Saved chats"><div className="sidebar-section-label"><span>CHATS</span><span>{items.length}</span></div>{items.length > 5 && <label className="conversation-search"><Search size={14}/><input aria-label="Search chats" placeholder="Find a chat…" value={query} onChange={event => setQuery(event.target.value)}/></label>}<nav className="conversation-list" aria-label="Conversations">{items.filter(item => !query || item.title.toLowerCase().includes(query.toLowerCase())).map(item => <button className={`conversation-link ${selectedId === item.id ? 'active' : ''}`} aria-label={`Open chat: ${item.title}`} aria-current={selectedId === item.id ? 'page' : undefined} key={item.id} onClick={() => onSelect(item)} title={`${item.title}\n${item.mode === 'ask' ? 'Ask' : 'Research'} · ${serverDate(item.updatedAt).toLocaleString()}`}><MessageSquare size={15}/><span>{item.title}</span>{item.proposalId && <span className="chat-discussion-dot" title="Proposal discussion"/>}</button>)}{!items.length && !error && <p className="conversation-list-empty">Your conversations will appear here.</p>}</nav>{error && <button className="text-button conversation-list-error" onClick={onRetry}>Couldn’t load chats · Retry</button>}</section>;
}

export function ConversationSettingsDialog({ conversation, title, scopes, mode, nodes, onClose, onSave }: { conversation: Conversation | null; title: string; scopes: string[]; mode: ConversationMode; nodes: ResearchNode[]; onClose: () => void; onSave: (settings: ConversationSettings) => Promise<void> }) {
  const root = nodes.find(node => node.kind === 'workspace')!;
  const [name, setName] = useState(title), [selected, setSelected] = useState(scopes.length ? scopes : [root.id]);
  const [busy, setBusy] = useState(false), [error, setError] = useState('');
  const immutableScope = !!conversation?.legacyNodeId || !!conversation?.proposalId;
  async function save(body: ConversationSettings) { setBusy(true); setError(''); try { await onSave(body); onClose(); } catch (reason) { setError(errorMessage(reason)); setBusy(false); } }
  return <Modal title="Conversation settings" subtitle="A chat uses selected knowledge without becoming a branch in the research tree." onClose={() => { if (!busy) onClose(); }}><form onSubmit={event => { event.preventDefault(); void save({ title: name.trim(), ...(!immutableScope ? { scopeNodeIds: selected } : {}) }); }}><div className="form-fields"><label>Chat title<input data-autofocus value={name} maxLength={160} onChange={event => setName(event.target.value)} disabled={busy}/></label><fieldset className="chat-scope-choices" disabled={busy || immutableScope}><legend>Knowledge available to this chat</legend><label><input type="checkbox" checked={selected.includes(root.id)} onChange={event => setSelected(event.target.checked ? [root.id] : [])}/><span>Entire workspace<small>Every active research topic and its evidence.</small></span></label>{nodes.filter(node => node.kind !== 'workspace').map(node => <label key={node.id} style={{ paddingLeft: Math.min(node.depth - 1, 4) * 12 + 10 }}><input type="checkbox" checked={selected.includes(node.id)} disabled={!selected.includes(node.id) && selected.length >= 8 && !selected.includes(root.id)} onChange={event => setSelected(old => event.target.checked ? [...old.filter(id => id !== root.id), node.id] : old.filter(id => id !== node.id))}/><span>{node.title}<small>{node.depth > 1 ? 'Includes this branch and its descendants' : 'Includes descendant topics'}</small></span></label>)}</fieldset>{immutableScope && <p className="field-hint">{conversation?.proposalId ? 'This discussion stays attached to the proposal’s knowledge scope and uses Ask mode.' : 'This conversation retains its original topic scope. Start a new chat to combine other topics.'}</p>}<div className="conversation-settings-summary"><span>{mode === 'ask' ? 'Ask · explanations only' : 'Research · propose investigations'}</span><span>{scopeTitle(selected, nodes)}</span></div>{error && <div className="inline-error" role="alert">{error}</div>}</div><footer className="modal-footer">{conversation && <button type="button" className="button subtle-button archive-chat-button" disabled={busy} onClick={() => void save({ archived: true })}><Archive size={15}/>Archive chat</button>}<button type="button" className="button subtle-button" disabled={busy} onClick={onClose}>Cancel</button><button className="button primary" disabled={busy || !name.trim() || !selected.length}>{busy ? <LoaderCircle className="spin" size={15}/> : <Check size={15}/>}Save chat</button></footer></form></Modal>;
}

export function WaitingAge({ proposal }: { proposal: { status: string; createdAt: string; reviewRequestedAt?: string | null; statusChangedAt?: string | null } }) {
  const [now, setNow] = useState(Date.now());
  useEffect(() => { const interval = setInterval(() => setNow(Date.now()), 60000); return () => clearInterval(interval); }, []);
  const date = proposal.status === 'pending' ? proposal.reviewRequestedAt || proposal.createdAt : proposal.statusChangedAt || proposal.createdAt;
  const age = relativeAge(date, now);
  return <time className="review-age" dateTime={date} title={`${proposal.status === 'pending' ? 'Waiting for review since' : 'Last decision'} ${serverDate(date).toLocaleString()}`}>{proposal.status === 'pending' ? age === 'just now' ? 'Awaiting review · just now' : `Awaiting review for ${age}` : `Updated ${age}${age === 'just now' ? '' : ' ago'}`}</time>;
}
