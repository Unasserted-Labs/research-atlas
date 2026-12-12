import { useCallback, useEffect, useRef, useState } from 'react';
import { Activity as Pulse, ArrowUp, BookOpen, ChevronRight, History, LoaderCircle, MessageCircle, Plus, Settings2, Square, Waypoints } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { api, errorMessage } from './api';
import { AtlasMark } from './Dialogs';
import { GlobalSettings } from './GlobalSettings';
import type { AppState, Workspace } from './types';
import { active, label, libraryApi } from './specialistApi';
import type { Activity, Library, Prompt, Snapshot, Turn } from './specialistApi';
import SpecialistBrowser from './SpecialistBrowser';

type View = 'Chat' | 'Specialists' | 'Activity';
const navigation = [['Chat', MessageCircle], ['Specialists', Waypoints], ['Activity', Pulse]] as const;
const examples = ['Explain cellular automata.', 'Research granular matter simulation.', 'What did we previously learn about sparse chunks?'];

export default function SpecialistHome({workspaces, activeId}: {workspaces: Workspace[]; activeId: string | null}) {
  const [library, setLibrary] = useState<Library>();
  const [view, setView] = useState<View>('Chat');
  const [selected, setSelected] = useState('');
  const [activity, setActivity] = useState<Activity[]>([]);
  const [offset, setOffset] = useState(0);
  const [settings, setSettings] = useState<AppState | null>(null);
  const [connectChatGpt, setConnectChatGpt] = useState(false);
  const [notice, setNotice] = useState('');
  const [error, setError] = useState('');
  const [turns, setTurns] = useState<Turn[]>([]);
  const [pin, setPin] = useState<Snapshot>();
  const [draft, setDraft] = useState('');
  const [mode, setMode] = useState('auto');
  const [target, setTarget] = useState('');
  const [busy, setBusy] = useState(false);
  const [retry, setRetry] = useState<Prompt>();
  const [hasOlder, setHasOlder] = useState(false);
  const input = useRef<HTMLTextAreaElement>(null);
  const bottom = useRef<HTMLDivElement>(null);
  const last = turns.at(-1);
  const waiting = active(last);
  const agentSession = last && last.actor !== 'owner';
  const refresh = useCallback(async () => {
    const [data, events] = await Promise.all([libraryApi.read(), libraryApi.activity(offset)]);
    setLibrary(data);
    setActivity(events);
  }, [offset]);
  useEffect(() => {
    void refresh().catch(e => setError(errorMessage(e)));
    const timer = setInterval(() => {
      if (!document.hidden) void refresh().catch(e => setError(errorMessage(e)));
    }, view === 'Activity' ? 2000 : 12000);
    return () => clearInterval(timer);
  }, [refresh, view]);
  useEffect(() => {
    if (!last || !waiting) return;
    let disposed = false;
    let timer: number;
    async function poll(session: string) {
      try {
        const page = await libraryApi.session(session);
        if (disposed) return;
        setTurns(old => [...old.slice(0, Math.max(0, old.length - page.length)), ...page]);
        if (!active(page.at(-1))) { await refresh(); return; }
      } catch (e) { if (!disposed) setError(errorMessage(e)); }
      if (!disposed) timer = window.setTimeout(() => void poll(session), 650);
    }
    void poll(last.sessionId);
    return () => { disposed = true; clearTimeout(timer); };
  }, [last?.sessionId, waiting, refresh]);
  useEffect(() => { bottom.current?.scrollIntoView({block: 'nearest'}); }, [last?.id, last?.status, view]);

  function start(snapshot?: Snapshot) {
    setPin(snapshot); setTurns([]); setHasOlder(false); setDraft(''); setTarget('');
    setMode(snapshot ? 'ask' : 'auto'); setError(''); setRetry(undefined); setView('Chat');
    requestAnimationFrame(() => input.current?.focus());
  }
  function inspect(id: string) { setSelected(id); setView('Specialists'); }
  async function run(action: () => Promise<void>) {
    setBusy(true); setError('');
    try { await action(); } catch (e) { setError(errorMessage(e)); } finally { setBusy(false); }
  }
  async function openSession(id: string) {
    const page = await libraryApi.session(id);
    const pinned = page[0]?.plan.pins[0];
    start(pinned ? (await libraryApi.inspect(pinned)).snapshot : undefined);
    setTurns(page); setHasOlder(page.length === 20);
  }
  function send() {
    if (!draft.trim() || waiting || busy || agentSession) return;
    const request: Prompt = {text: draft.trim(), mode, idempotencyKey: retry?.idempotencyKey ?? crypto.randomUUID(),
      sessionId: last?.sessionId, pins: !last && pin ? [pin.id] : undefined,
      specialist: mode === 'learn' && target.trim() ? target.trim() : undefined};
    void run(async () => {
      setRetry(request);
      const accepted = await libraryApi.send(request);
      setRetry(undefined); setDraft(''); setTarget(''); setMode(pin ? 'ask' : 'auto');
      setTurns(old => [...old, accepted]);
      await refresh();
    });
  }
  async function showSettings() {
    const state = await api.state(undefined, activeId);
    setSettings(state);
  }
  useEffect(() => {
    const url = new URL(window.location.href);
    const auth = url.searchParams.get('auth');
    if (url.searchParams.get('connect') === 'chatgpt') {
      // Begin OAuth only on an explicit click in the browser that will receive the callback cookie.
      url.searchParams.delete('connect');
      window.history.replaceState({}, '', url);
      setConnectChatGpt(true);
      void run(showSettings);
      return;
    }
    if (!auth) return;
    setNotice(auth === 'connected' ? 'ChatGPT connected. Choose a model in Settings.' : 'Could not sign in. Check your provider settings.');
    url.searchParams.delete('auth');
    url.searchParams.delete('detail');
    window.history.replaceState({}, '', url);
    void run(showSettings);
  }, []);
  function cancel(id: string) {
    void run(async () => {
      const stopped = await libraryApi.cancel(id);
      setTurns(old => old.map(t => t.id === id ? stopped : t));
      await refresh();
    });
  }
  const recent = activity.filter((row, index) => activity.findIndex(t => t.sessionId === row.sessionId) === index).slice(0, 9);
  return <div className="library-shell">
    <aside className="sp-rail">
      <div className="sp-brand"><AtlasMark/> ATLAS</div>
      <button className="button primary" onClick={() => start()} disabled={busy}><Plus size={17}/>New chat</button>
      <nav aria-label="Atlas">{navigation.map(([tab, Icon]) =>
        <button key={tab} aria-current={view === tab ? 'page' : undefined} onClick={() => setView(tab)}><Icon size={17}/>{tab}</button>)}</nav>
      <div className="sp-recent">{recent.length > 0 && <h3>Recent chats</h3>}{recent.map(row =>
        <button key={row.id} title={row.text} disabled={busy} onClick={() => void run(() => openSession(row.sessionId))}>
          {active(row) ? <LoaderCircle size={14} className="spin"/> : <History size={14}/>}<span>{row.text}</span>
        </button>)}</div>
      <div className="sp-links">
        <a href="/research"><BookOpen size={17}/>Research workspaces</a>
        <button disabled={busy} onClick={() => void run(showSettings)}><Settings2 size={17}/>Settings</button>
      </div>
    </aside>
    <main className="sp-main">
      <header className="sp-toolbar"><strong>{view}</strong>
        <button onClick={() => void run(showSettings)}>{library?.provider.mode === 'demo' ? 'Demo · simulated' : library?.provider.label}<ChevronRight size={14}/></button>
      </header>
      {notice && <div role="status" className="sp-note">{notice} <button onClick={() => setNotice('')}>Dismiss</button></div>}
      {error && <div role="alert" className="inline-error">{error} <button onClick={() => setError('')}>Dismiss</button></div>}
      {view === 'Chat' && <div className={'sp-chat' + (!turns.length ? ' sp-empty' : '')}>
        {!turns.length ? <div className="sp-welcome">
          <AtlasMark/><h1>{pin ? label(pin) : 'What would you like to explore?'}</h1>
          <p>{pin ? 'Independent chat with this snapshot. Questions leave the specialist unchanged.' :
            'Ask a question or build on prior research. Atlas finds relevant specialists as you go.'}</p>
        </div> : <div className="sp-scroll"><div className="sp-thread">
          {hasOlder && last && <button className="button secondary" disabled={busy} onClick={() => void run(async () => {
            const earlier = await libraryApi.session(last.sessionId, turns.length);
            setTurns(old => [...earlier, ...old]); setHasOlder(earlier.length === 20);
          })}>Earlier turns</button>}
          {turns.map(t => <article key={t.id} className="sp-turn">
            <p className="sp-user">{t.plan.text}</p>
            <div className="sp-meta"><AtlasMark small/>Atlas · {t.plan.mode} · {t.status}
              {t.plan.provider === 'demo' && ' · simulated'}</div>
            {active(t) && <p role="status">{t.progress || 'Preparing context…'}</p>}
            {t.error && <p role="alert">{t.error}</p>}
            {t.result && <div className="sp-answer"><ReactMarkdown remarkPlugins={[remarkGfm]} skipHtml
              components={{img: () => null, a: ({href, children}) => <a href={href} target="_blank" rel="noreferrer">{children}</a>}}>{t.result.answer}</ReactMarkdown></div>}
            <div className="sp-actions">
              {t.plan.basis.map(id => <button key={id} className="sp-chip" onClick={() => inspect(id)}>Used {library?.specialists.find(s => s.current === id)?.name || id.slice(0, 9)}</button>)}
              {t.result?.published && <button className="sp-chip saved" onClick={() => inspect(t.result!.published!.id)}>Saved {label(t.result.published)} <ChevronRight size={14}/></button>}
            </div>
            {t.result?.usage && <small>{t.plan.model} · {t.result.usage.inputTokens ?? '—'} input tokens · {t.result.usage.outputTokens ?? '—'} output · {t.result.usage.searchCalls ?? '—'} searches</small>}
          </article>)}
          <div ref={bottom}/>
        </div></div>}
        {agentSession ? <p className="sp-note">Agent session · read only</p> :
          <div className="sp-compose">
            {pin && <button className="sp-chip" onClick={() => inspect(pin.id)}>Pinned · {label(pin)}</button>}
            <form onSubmit={e => { e.preventDefault(); send(); }}>
              <textarea ref={input} aria-label="Message Atlas" rows={3} maxLength={8000} placeholder="Ask Atlas anything…"
                value={draft} disabled={busy} onChange={e => { setDraft(e.target.value); setRetry(undefined); }}
                onKeyDown={e => { if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); send(); } }}/>
              <div className="sp-actions">
                <select aria-label="Message action" value={mode} disabled={busy} onChange={e => {setMode(e.target.value); setRetry(undefined);}}>
                  {!pin && <option value="auto">Automatic</option>}<option value="ask">Ask only</option>
                  <option value="learn">Research &amp; save</option><option value="remember">Remember</option>
                </select>
                {mode === 'learn' && <input aria-label="Specialist name" maxLength={140} value={target} placeholder="Specialist name (optional)" onChange={e => {setTarget(e.target.value);setRetry(undefined);}}/>}
                {waiting && last ? <button type="button" className="button secondary" onClick={() => cancel(last.id)}><Square size={14}/>Stop</button> :
                  <button type="submit" className="button primary" disabled={busy || !draft.trim()} aria-label="Send message">{retry ? 'Retry' : <ArrowUp size={18}/>}</button>}
              </div>
            </form>
            <small>{mode === 'auto' ? 'Start with “Research” or “Investigate” to research and save, or “Remember” to record an observation.' :
              mode === 'ask' ? 'Discussion only. No web research or knowledge updates.' :
              mode === 'learn' ? 'One investigation, up to 3 minutes. A new name creates a specialization.' : 'Saves your message as a reported observation.'}</small>
            {!turns.length && !pin && <div className="sp-examples">{examples.map(example =>
              <button key={example} className="sp-chip" onClick={() => {setDraft(example); setRetry(undefined);input.current?.focus();}}>{example}</button>)}</div>}
          </div>}
      </div>}
      {view === 'Specialists' && library && <SpecialistBrowser heads={library.specialists} workspaces={workspaces} activeId={activeId}
        selected={selected} inspect={inspect} start={start} refresh={refresh}/>}
      {view === 'Activity' && <div className="sp-scroll"><div className="sp-page">
        <h1>Activity</h1><p>Open a session to review the answer, evidence and usage.</p>
        {!activity.length && <p>No executions yet.</p>}
        {activity.map(row => <div key={row.id} className="sp-event">
          <button disabled={busy} onClick={() => void run(() => openSession(row.sessionId))}>
            <small>{new Date(row.created).toLocaleString()} · {row.mode} · {row.status}</small>
            <strong>{row.text}</strong>{row.error && <small>{row.error}</small>}
          </button>
          {row.snapshotId && <button className="sp-chip" onClick={() => inspect(row.snapshotId!)}>View revision</button>}
          {active(row) && <button className="button secondary" onClick={() => cancel(row.id)}>Stop</button>}
        </div>)}
        <div className="sp-actions">
          {offset > 0 && <button className="button secondary" onClick={() => setOffset(offset - 50)}>Newer</button>}
          {activity.length === 50 && <button className="button secondary" onClick={() => setOffset(offset + 50)}>Older</button>}
        </div>
      </div></div>}
    </main>
    {settings && <GlobalSettings specialists connectChatGpt={connectChatGpt} workspace={settings.workspace} nodes={settings.nodes.filter(n => !n.archivedAt)}
      selectedId={settings.workspace?.rootNodeId || ''} provider={library?.provider ?? settings.provider} initialTab="model"
      onClose={() => {setSettings(null); setConnectChatGpt(false);}} onSaved={() => void run(refresh)}
      onOpenRequest={() => location.assign('/research')} onDataAction={() => location.assign('/research')}/>}
  </div>;
}
