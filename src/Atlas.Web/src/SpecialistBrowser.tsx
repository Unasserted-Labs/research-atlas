import { useEffect, useState } from 'react';
import { ArrowUpRight, Copy, FileDown, GitBranch, MessageCircle, Search } from 'lucide-react';
import { api, errorMessage, safeUrl } from './api';
import { Modal } from './Dialogs';
import type { ResearchNode, Workspace } from './types';
import { libraryApi } from './specialistApi';
import type { Inspection, Package, Snapshot, Specialist } from './specialistApi';

interface Props {
  heads: Specialist[]; selected: string; workspaces: Workspace[]; activeId: string | null;
  inspect: (id: string) => void; start: (snapshot?: Snapshot) => void; refresh: () => Promise<void>;
}

export default function SpecialistBrowser({heads, selected, inspect, start, refresh, workspaces, activeId}: Props) {
  const [query, setQuery] = useState('');
  const [info, setInfo] = useState<Inspection>();
  const [task, setTask] = useState('');
  const [pack, setPack] = useState<Package>();
  const [copied, setCopied] = useState(false);
  const [importing, setImporting] = useState(false);
  const [error, setError] = useState('');
  const id = selected || heads[0]?.current;
  useEffect(() => {
    let alive = true;
    setPack(undefined); setCopied(false); setError(''); setInfo(undefined);
    if (id) libraryApi.inspect(id).then(detail => { if (alive) setInfo(detail); })
      .catch(e => { if (alive) setError(errorMessage(e)); });
    return () => {alive = false;};
  }, [id, heads.length, heads[0]?.current]);
  const snapshot = info?.snapshot;
  const revision = snapshot?.revision;
  const added = revision?.added;
  const current = heads.find(s => s.specialistId === revision?.specialistId);
  const tree: {item: Specialist; depth: number}[] = [];
  function visit(parent?: string, depth = 0) {
    for (const item of heads.filter(h => (h.parentSpecialistId ?? undefined) === parent)) {
      tree.push({item, depth});
      visit(item.specialistId, depth + 1);
    }
  }
  visit();
  const matches = tree.filter(({item: h}) => (h.name + ' ' + h.description).toLowerCase().includes(query.toLowerCase()));
  return <div className="sp-browser">
    <aside className="sp-index">
      <label><Search size={16}/><input type="search" aria-label="Find a specialist" value={query} placeholder="Find a specialist"
        onChange={e => setQuery(e.target.value)}/></label>
      <button className="button secondary" onClick={() => setImporting(true)}><FileDown size={16}/>Import a topic</button>
      {matches.map(({item: s, depth}) => <button key={s.specialistId} style={{paddingLeft: 10 + Math.min(depth, 6) * 13}} className="sp-index-item" onClick={() => inspect(s.current)}
        aria-current={current?.specialistId === s.specialistId ? 'true' : undefined}>
        <span>{s.parent && <GitBranch size={14}/>} {s.name}</span><small>v{s.version}</small>
      </button>)}
      {!matches.length && heads.length > 0 && <p>No matches</p>}
    </aside>
    <div className="sp-scroll" key={id}><div className="sp-page">
      {error && <p role="alert">{error}</p>}
      {!heads.length && <><h1>Your specialist library</h1><p>Research a topic in Chat or import a topic from an existing workspace to start a history.</p>
        <button className="button primary" onClick={() => start()}>Start a chat</button></>}
      {info && snapshot && revision && added && <>
        <small>{current?.current === id ? 'CURRENT' : 'HISTORICAL'} · {new Date(revision.created).toLocaleString()}</small>
        <h1>{revision.name}</h1>
        <div className="sp-actions">
          <select aria-label="Revision" value={snapshot.id} onChange={e => inspect(e.target.value)}>
            {info.history.map((item, i) => <option key={item} value={item}>v{info.history.length - i}{!i && ' · current'}</option>)}
          </select>
          <button className="button primary" onClick={() => start(snapshot)}><MessageCircle size={15}/>Chat with v{revision.version}</button>
          {current && current.current !== id && <button className="sp-chip" onClick={() => inspect(current.current)}>Latest · v{current.version}</button>}
        </div>
        <p className="sp-note">Snapshot <code>{snapshot.id}</code></p>
        <div className="sp-actions">
          {revision.parent && <button className="sp-chip" onClick={() => inspect(revision.parent!)}><GitBranch size={14}/>Pinned parent · {info.specialist.parentName} v{info.specialist.parentVersion}</button>}
          {revision.parents.slice(1).map(parent => <button className="sp-chip" key={parent} onClick={() => inspect(parent)}>Pinned parent · {parent.slice(0, 9)}</button>)}
          {info.related.map(item => <button className="sp-chip" key={item} onClick={() => inspect(item)}>Child · {heads.find(h => h.current === item)?.name || item.slice(0, 9)}</button>)}
        </div>
        <section>
          <h2>Added in v{revision.version}</h2>
          <small>{added.kind} · {added.provenance}</small>
          <p className="sp-original">{added.text}</p>
          <p className="sp-note">{added.limitations}</p>
          {added.findings.map((f, i) => <div className="sp-claim" key={i}><p>{f.text}</p>
            <small>{f.kind || 'Finding'} · {f.confidence} {f.sourceIndexes.map(n => <a key={n} href={'#source-' + n}>[{n + 1}] </a>)}</small></div>)}
          {added.sources.length > 0 && <h3>Sources</h3>}
          {added.sources.map((source, i) => <div key={i} id={'source-' + i}>
            [{i + 1}] {safeUrl(source.url) ? <a href={safeUrl(source.url)} target="_blank" rel="noreferrer">{source.title} <ArrowUpRight size={13}/></a> : source.title}
            <p className="sp-note">{source.excerpt}</p>
          </div>)}
          {revision.previous && <button className="sp-chip" onClick={() => inspect(revision.previous!)}>View previous revision · v{revision.version - 1}</button>}
        </section>
        <section>
          <h2>Knowledge through v{revision.version}</h2>
          <small>{revision.instructions}</small>
          {info.earlier.map(change => <button key={change.id} className="sp-earlier" onClick={() => inspect(change.id)}>
            <strong>v{change.version} · {change.kind}</strong><span>{change.excerpt}</span>
          </button>)}
          <p>Prepare a focused brief from this revision, earlier contributions and its pinned ancestors.</p>
          <form className="sp-actions" onSubmit={e => {
            e.preventDefault(); setCopied(false);
            libraryApi.context(task, [snapshot.id]).then(setPack).catch(e => setError(errorMessage(e)));
          }}>
            <input aria-label="Implementation task" required maxLength={4000} placeholder="Describe a task for your agent" value={task} onChange={e => {setTask(e.target.value);setPack(undefined);}}/>
            <button className="button secondary" disabled={!task.trim()}>Prepare context</button>
          </form>
          {pack && pack.snapshotIds[0] === snapshot.id && <div>
            <pre>{pack.evidence}</pre><p className="sp-note">{pack.limitations}</p>
            <button className="button secondary" onClick={() => navigator.clipboard.writeText(JSON.stringify(pack, null, 2))
              .then(() => setCopied(true)).catch(e => setError(errorMessage(e)))}><Copy size={15}/>{copied ? 'Copied' : 'Copy context'}</button>
          </div>}
        </section>
        <details><summary>Revision details</summary><pre>{JSON.stringify(snapshot, null, 2)}</pre></details>
      </>}
    </div></div>
    {importing && <TopicImport workspaces={workspaces} activeId={activeId} close={() => setImporting(false)}
      onSave={async item => {await refresh(); setImporting(false); inspect(item.id);}}/>}
  </div>;
}

function TopicImport({workspaces, activeId, close, onSave}: Pick<Props, 'workspaces'|'activeId'> &
  {close: () => void; onSave: (item: Snapshot) => Promise<void>}) {
  const [workspace, setWorkspace] = useState(activeId || workspaces[0]?.id || '');
  const [nodes, setNodes] = useState<ResearchNode[]>([]);
  const [id, setId] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    if (!workspace) return;
    const controller = new AbortController();
    setId(''); setNodes([]);
    api.state(controller.signal, workspace).then(data => setNodes(data.nodes.filter(n => !n.archivedAt)))
      .catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)); });
    return () => controller.abort();
  }, [workspace]);
  return <Modal title="Import a research topic" onClose={close}>
    <div className="form-fields">
      <p>Copy one topic’s summary, findings, sources and reported experiments into the shared library. Connections with library read access can see them. Matching names add a revision. The workspace stays unchanged.</p>
      {workspaces.length ? <>
        <label>Workspace<select value={workspace} disabled={busy} onChange={e => setWorkspace(e.target.value)}>
          {workspaces.map(w => <option key={w.id} value={w.id}>{w.name}</option>)}
        </select></label>
        <label>Research topic<select value={id} disabled={busy} onChange={e => setId(e.target.value)}>
          <option value="">Select a topic</option>
          {nodes.map(n => <option key={n.id} value={n.id}>{n.title} · {n.findings.length} findings</option>)}
        </select></label>
        <button className="button primary" disabled={!id || busy} onClick={() => {
          setBusy(true);
          libraryApi.importTopic(id, workspace).then(onSave).catch(e => {setError(errorMessage(e)); setBusy(false);});
        }}>Import into library</button>
      </> : <a href="/research">Open research workspaces to restore a backup</a>}
      {error && <p role="alert">{error}</p>}
    </div>
  </Modal>;
}
