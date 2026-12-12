import { useEffect, useState } from 'react';
import { BookOpen, GitBranch, MessageSquare, History, Plus, ArrowLeft, Settings2 } from 'lucide-react';
import { errorMessage, request } from './api';
import { AtlasMark } from './Dialogs';
import './specialists.css';

type Head = { specialistId: string; name: string; description: string; snapshotId: string; revision: number };
type Revision = { snapshotId: string; snapshot: { name: string; specialistId: string; description: string; instructions: string; revision: number; createdAt: string; previous?: string; parents: string[]; artifacts: string[] } };
type Artifact = { origin: string; actor: string; createdAt: string; item: { kind: string; text: string; provenance: string; constraints: string; sources: { title: string; url: string; excerpt: string }[] } };
type Run = { id: string; sessionId: string; mode: string; question: string; snapshotIds: string[]; status: string; answer?: string; error?: string; createdAt: string; publication?: { snapshotId: string; specialistId: string; revision: number } };
type Context = { brief: string; snapshotIds: string[]; artifactIds: string[]; truncated: boolean };
const path = '/specialists';
const read = <T,>(suffix: string) => request<T>(path + suffix, {}, null);
const post = <T,>(suffix: string, body: unknown) => request<T>(path + suffix, { method: 'POST', body: JSON.stringify(body) }, null);

export default function SpecialistPreview() {
  const [tab, setTab] = useState<'chat' | 'specialists' | 'activity'>('chat');
  const [heads, setHeads] = useState<Head[]>([]);
  const [runs, setRuns] = useState<Run[]>([]);
  const [history, setHistory] = useState<Revision[]>([]);
  const [revision, setRevision] = useState<Revision | null>(null);
  const [artifact, setArtifact] = useState<Artifact | null>(null);
  const [brief, setBrief] = useState<Context | null>(null);
  const [session, setSession] = useState<string | null>(null);
  const [pins, setPins] = useState<string[] | undefined>(undefined);
  const [question, setQuestion] = useState('');
  const [mode, setMode] = useState<'chat' | 'learn'>('chat');
  const [name, setName] = useState('');
  const [inherit, setInherit] = useState(false);
  const [key, setKey] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [remember, setRemember] = useState(false);
  const [note, setNote] = useState('');
  const [provenance, setProvenance] = useState('');
  const [constraints, setConstraints] = useState('');
  const [kind, setKind] = useState('observation');
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [provider, setProvider] = useState('demo');
  const [model, setModel] = useState('');
  const [notice, setNotice] = useState('');

  async function refresh() {
    try { const [library, activity] = await Promise.all([read<Head[]>('/'), read<Run[]>('/activity')]); setHeads(library); setRuns(activity); }
    catch (e) { setError(errorMessage(e)); }
  }
  useEffect(() => { void refresh(); void read<{ mode: string; model: string }>('/provider').then(info => { setProvider(info.mode); setModel(info.model); }).catch(e => setError(errorMessage(e))); }, []);
  function newChat(snapshotIds?: string[]) {
    setSession(null); setPins(snapshotIds); setMode('chat'); setInherit(false); setTab('chat'); setQuestion(''); setError('');
  }
  async function inspect(id: string) {
    setError(''); setArtifact(null); setBrief(null);
    try { const selected = await read<Revision>('/snapshot/' + encodeURIComponent(id)); setRevision(selected);
      setHistory(await read<Revision[]>('/history/' + encodeURIComponent(selected.snapshot.specialistId))); setTab('specialists'); }
    catch (e) { setError(errorMessage(e)); }
  }
  async function inspectArtifact(id: string) {
    try { setArtifact(await read<Artifact>('/artifact/' + encodeURIComponent(id))); } catch (e) { setError(errorMessage(e)); }
  }
  async function context() {
    if (!revision) return;
    try { setBrief(await post<Context>('/context', { task: revision.snapshot.name, snapshotIds: [revision.snapshotId] })); }
    catch (e) { setError(errorMessage(e)); }
  }
  async function send() {
    if (!question.trim() || busy || (mode === 'learn' && !name.trim())) return;
    const requestKey = crypto.randomUUID(); setKey(requestKey); setBusy(true); setError('');
    const text = question; setQuestion('');
    try {
      const result = await post<Run>('/run', { idempotencyKey: requestKey, question: text, mode,
        sessionId: mode === 'chat' ? session : undefined, snapshotIds: pins,
        specialistName: mode === 'learn' ? name : undefined, parentSnapshotIds: mode === 'learn' && inherit ? pins : undefined });
      setSession(result.sessionId); setPins(result.snapshotIds); setRuns(old => [result, ...old.filter(x => x.id !== result.id)]);
      if (result.publication) { setNotice('Published revision ' + result.publication.revision + '. Previous snapshots remain unchanged.'); }
      if (result.error) setError(result.error);
      setMode('chat');
      if (result.mode === 'learn') { setSession(null); setPins(undefined); setTab('activity'); }
    } catch (e) { setError(errorMessage(e) + ' Check Activity before starting another request.'); setQuestion(text); }
    finally { setBusy(false); setKey(null); await refresh(); }
  }
  async function saveNote() {
    if (!name.trim() || !note.trim() || !provenance.trim() || busy) return;
    setBusy(true); setError('');
    try { const published = await post<{snapshotId: string}>('/remember', { idempotencyKey: crypto.randomUUID(), name, text: note, provenance, constraints, kind,
      parentSnapshotIds: inherit ? pins : undefined }); setNote(''); setRemember(false); await refresh(); await inspect(published.snapshotId); }
    catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); }
  }
  async function cancel() {
    if (!key) return;
    try { await post<Run>('/cancel', { idempotencyKey: key }); } catch (e) { setError(errorMessage(e)); }
  }
  async function configure() {
    try { await request('/provider/config', { method: 'POST', body: JSON.stringify({ mode: provider, model: model || undefined }) }, null);
      setNotice('Provider preferences saved. Provider credentials stay in existing Atlas settings.'); setSettingsOpen(false); }
    catch (e) { setError(errorMessage(e)); }
  }
  const turns = runs.filter(run => run.sessionId === session).sort((a,b) => a.createdAt.localeCompare(b.createdAt));
  return <div className="specialist-shell">
    <aside className="specialist-sidebar"><div className="brand"><AtlasMark/><span>ATLAS</span></div><p>Specialist library <small>Experimental</small></p>
      <button className="button primary" disabled={busy} onClick={() => newChat()}><Plus size={16}/>New chat</button>
      <nav aria-label="Specialist navigation">
        <button disabled={busy} aria-current={tab === 'chat' ? 'page' : undefined} onClick={() => setTab('chat')}><MessageSquare size={16}/>Chat</button>
        <button disabled={busy} aria-current={tab === 'specialists' ? 'page' : undefined} onClick={() => setTab('specialists')}><GitBranch size={16}/>Specialists</button>
        <button aria-current={tab === 'activity' ? 'page' : undefined} onClick={() => { setTab('activity'); void refresh(); }}><History size={16}/>Activity</button>
        <button onClick={() => setSettingsOpen(v => !v)}><Settings2 size={16}/>Settings</button>
      </nav>
      <a href="/research"><ArrowLeft size={15}/>Research workspaces</a><a href="/">Specialist chat</a>
      <div className="specialist-side-list">{heads.map(h => <button disabled={busy} key={h.specialistId} onClick={() => void inspect(h.snapshotId)}>{h.name}<small>Revision {h.revision}</small></button>)}</div>
    </aside>
    <main className="specialist-main">
      {error && <p role="alert" className="inline-error">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      {settingsOpen && <section className="specialist-card"><h2>Provider settings</h2><p>Existing providers and credentials are shared with legacy Atlas. Changing these preferences changes the installation's provider.</p>
        <label>Provider <select value={provider} onChange={e => setProvider(e.target.value)}><option value="demo">Demo — simulated</option><option value="openai">OpenAI API</option><option value="chatgpt">ChatGPT subscription</option></select></label>
        <label>Model <input value={model} onChange={e => setModel(e.target.value)} placeholder="Keep configured model"/></label><button className="button secondary" disabled={busy} onClick={() => void configure()}>Save provider preferences</button>
        <p><a href="/research">Open existing provider authentication, limits and connection settings</a></p></section>}
      {tab === 'chat' && <><header><h1>Chat</h1><p>Ask normally. Relevant saved specialists are selected when a new chat starts. Chat never publishes knowledge.</p>
        <p>{pins === undefined ? 'Discover relevant expertise automatically' : pins.length ? 'Pinned snapshots: ' + pins.map(x => x.slice(0,12)).join(', ') : 'No specialist context pinned'}</p></header>
        <div className="specialist-turns">{turns.map(run => <article key={run.id} className="specialist-card"><strong>You</strong><p>{run.question}</p><strong>Atlas · {run.status}</strong><p className="specialist-text">{run.answer || run.error || 'Execution in progress'}</p></article>)}</div>
        <section className="specialist-card specialist-composer">
          <label>Request type <select disabled={busy} value={mode} onChange={e => { setMode(e.target.value as 'chat' | 'learn'); setInherit(false); }}><option value="chat">Ask</option><option value="learn">Research and preserve expertise</option></select></label>
          {mode === 'learn' && <><label>Specialist name <input disabled={busy} value={name} onChange={e => setName(e.target.value)} list="specialist-names" placeholder="Use an existing specialist or name a new one"/></label>
            <datalist id="specialist-names">{heads.map(h => <option key={h.specialistId} value={h.name}/>)}</datalist>
            {!!pins?.length && <label><input type="checkbox" checked={inherit} onChange={e => setInherit(e.target.checked)}/> Inherit the selected snapshots for a new specialist</label>}
            <p>Authorizes one bounded provider research invocation and a new knowledge revision; demo results are explicitly simulated.</p></>}
          <label>Your question <textarea maxLength={6000} value={question} disabled={busy} onChange={e => setQuestion(e.target.value)} placeholder="What are we investigating?"/></label>
          <div className="specialist-actions"><button className="button primary" disabled={busy || !question.trim() || (mode === 'learn' && !name.trim())} onClick={() => void send()}>{busy ? 'Running…' : mode === 'learn' ? 'Learn' : 'Send'}</button>
            {busy && <button className="button secondary" onClick={() => void cancel()}>Cancel execution</button>}
            <button className="button secondary" disabled={busy} onClick={() => setRemember(v => !v)}><BookOpen size={15}/>Remember a finding</button></div>
        </section>
      </>}
      {tab === 'specialists' && <><header><h1>Specialists</h1><p>Every revision is immutable. Inspect original artifacts, ancestry and what each revision added.</p></header>
        {!revision && <div className="specialist-card">{heads.length ? heads.map(h => <p key={h.specialistId}><button className="button secondary" onClick={() => void inspect(h.snapshotId)}>{h.name} · revision {h.revision}</button></p>) : <p>No specialists yet. Learn about a subject or remember a finding.</p>}</div>}
        {revision && <section className="specialist-card"><h2>{revision.snapshot.name} · revision {revision.snapshot.revision}</h2><p>{revision.snapshot.description}</p><p className="specialist-id">{revision.snapshotId}</p>
          <div className="specialist-actions"><button className="button primary" onClick={() => newChat([revision.snapshotId])}>Chat from this snapshot</button><button className="button secondary" onClick={() => void context()}>Inspect accumulated context</button>
          <button className="button secondary" onClick={() => { newChat([revision.snapshotId]); setName(''); setMode('learn'); setInherit(true); }}>Specialize from this snapshot</button></div>
          <h3>Historical revisions</h3><div className="specialist-actions">{history.map(item => <button className="button secondary" aria-pressed={item.snapshotId === revision.snapshotId} key={item.snapshotId} onClick={() => void inspect(item.snapshotId)}>Revision {item.snapshot.revision}</button>)}</div>
          <h3>Pinned ancestry</h3>{revision.snapshot.parents.length ? revision.snapshot.parents.map(id => <p key={id}><button className="button secondary" onClick={() => void inspect(id)}>{id.slice(0, 16)}…</button></p>) : <p>Independent specialist</p>}
          <h3>Added in this revision</h3>{revision.snapshot.artifacts.map(id => <p key={id}><button className="button secondary" onClick={() => void inspectArtifact(id)}>Artifact {id.slice(0, 16)}…</button></p>)}
          {brief && <div className="specialist-card"><h3>Bounded context {brief.truncated ? '(partial)' : ''}</h3><pre className="specialist-text">{brief.brief}</pre>{brief.artifactIds.map(id => <button key={id} className="button secondary" onClick={() => void inspectArtifact(id)}>Read {id.slice(0,12)}</button>)}</div>}
          {artifact && <article className="specialist-card"><h3>{artifact.item.kind} · {artifact.origin}</h3><p className="specialist-text">{artifact.item.text}</p><p>Provenance: {artifact.item.provenance}</p><p>Constraints: {artifact.item.constraints || 'Not specified'}</p>{artifact.item.sources.map((source,i) => <div key={i}><strong>{source.title}</strong><p className="specialist-text">{source.url}</p><p>{source.excerpt}</p></div>)}</article>}
        </section>}
        <button className="button secondary" disabled={busy} onClick={() => { setRemember(v => !v); if(revision) setName(revision.snapshot.name); }}>Remember a finding</button>
      </>}
      {tab === 'activity' && <><header><h1>Activity</h1><p>Saved execution receipts. Interrupted work is never replayed automatically.</p><button className="button secondary" onClick={() => void refresh()}>Refresh</button></header>
        {runs.map(run => <article key={run.id} className="specialist-card"><strong>{run.mode} · {run.status}</strong><p>{run.question}</p><p className="specialist-text">{run.answer || run.error}</p>
          {run.publication && <button className="button secondary" onClick={() => void inspect(run.publication!.snapshotId)}>Inspect published revision {run.publication.revision}</button>}
          {run.mode === 'chat' && !busy && <button className="button secondary" onClick={() => { setSession(run.sessionId); setPins(run.snapshotIds); setMode('chat'); setTab('chat'); }}>Open conversation</button>}</article>)}</>}
      {remember && <section className="specialist-card"><h2>Remember knowledge</h2><p>Stored as an external report, not independently verified evidence.</p>
        <label>Specialist name <input value={name} onChange={e => setName(e.target.value)}/></label><label>Kind <select value={kind} onChange={e => setKind(e.target.value)}>{['observation','benchmark','rejectedApproach','correction','hypothesis','decision','procedure','finding','limitation'].map(k => <option key={k}>{k}</option>)}</select></label>
        <label>Finding <textarea value={note} onChange={e => setNote(e.target.value)}/></label><label>Provenance <input value={provenance} onChange={e => setProvenance(e.target.value)} placeholder="Experiment, code revision, source or origin"/></label><label>Constraints <input value={constraints} onChange={e => setConstraints(e.target.value)}/></label>
        <button className="button primary" disabled={busy || !name.trim() || !note.trim() || !provenance.trim()} onClick={() => void saveNote()}>Publish contribution</button></section>}
    </main></div>;
}
