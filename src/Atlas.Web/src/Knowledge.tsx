import { useRef, useState } from 'react';
import { FilePlus2, FolderTree, GitBranch, GitCompare, GitFork, Link2, Plus, Search } from 'lucide-react';
import { Modal } from './Dialogs';
import { errorMessage, post } from './api';
import { kinds, short, time, useQuery, type Entry, type History, type Overview, type ProjectSetup, type Records, type Specialist } from './projectApi';

interface Workspace { base: string; data: Overview; locked: boolean; refresh: () => void }

function Pager({offset, next, step, move}: {offset: number; next?: number | null; step: number; move: (v: number) => void}) {
  if (offset === 0 && next == null) return null;
  return <div className="sp-actions pager">
    <button className="sp-chip" disabled={!offset} onClick={() => move(Math.max(0,offset - step))}>Previous</button>
    <small>Page {Math.floor(offset/step) + 1}</small>
    <button className="sp-chip" disabled={next == null} onClick={() => move(next!)}>Next</button>
  </div>;
}

function Directory({topics, selected, select}: {
  topics: Specialist[]; selected: string; select: (name: string) => void;
}) {
  const groups = new Map<string, Specialist[]>();
  for (const topic of topics) {
    const parent = topic.parent ?? '';
    if (!groups.has(parent)) groups.set(parent, []);
    groups.get(parent)!.push(topic);
  }
  const children = (name = ''): React.ReactNode => groups.get(name)?.map(t =>
    <li key={t.id}>
      <button aria-pressed={selected === t.name} onClick={() => select(t.name)} title={t.description}>
        <span>{t.name}</span><small>{t.count}</small>
      </button>
      {groups.has(t.name) && <ul>{children(t.name)}</ul>}
    </li>);
  return <aside className="project-directory" aria-label="Specialist directory">
    <h2 className="kicker">Specialists</h2>
    <button aria-pressed={!selected} onClick={() => select('')}><span>All lessons</span></button>
    <ul>{children()}</ul>
  </aside>;
}

export function Knowledge({base, data, locked, refresh, setup}: Workspace & {setup: () => void}) {
  const [offset, setOffset] = useState(0);
  const [specialist, setSpecialist] = useState('');
  const [filters, setFilters] = useState<{query?: string; kind?: string; includeHistory?: boolean}>({});
  const [checking, setChecking] = useState<Entry>();
  const [editing, setEditing] = useState<Entry | 'new'>();
  const [linking, setLinking] = useState<Entry>();
  const {data: result, error} = useQuery<Records>(base + '/find', {
    pin: data.head, offset, limit: 12, specialist: specialist || undefined, ...filters
  });
  const select = (name: string) => {setSpecialist(name); setOffset(0);};
  return <>
    {data.head === 'empty' ? <div className="empty-knowledge">
      <FilePlus2 size={30}/><h2>No checkpoints on this branch</h2>
      <p>When Codex saves its first lesson, the specialist tree will appear here. You can also add a lesson yourself.</p>
      {!locked && <button className="button primary" onClick={() => setEditing('new')}><Plus size={15}/>Add lesson</button>}
      <button className="button secondary" onClick={setup}>Check connection</button>
    </div> :
      <div className="knowledge-layout">
        <Directory topics={data.specialists} selected={specialist} select={select}/>
        <div>
          <div className="sp-actions section-heading">
            <h2>{specialist || 'All lessons'}</h2>
            {!locked && <button className="button primary" onClick={() => setEditing('new')}><Plus size={15}/>Add lesson</button>}
          </div>
          <form className="sp-actions knowledge-search" onSubmit={event => {
            event.preventDefault();
            const form = new FormData(event.currentTarget);
            setFilters({query: String(form.get('query')).trim() || undefined, kind: String(form.get('kind')) || undefined,
              includeHistory: form.has('history')});
            setOffset(0);
          }}>
            <input aria-label="Search expertise" name="query" type="search" placeholder="Text, aliases or paths"/>
            <select name="kind" aria-label="Filter by kind"><option value="">All kinds</option>{kinds.map(k => <option key={k}>{k}</option>)}</select>
            <button className="button secondary"><Search size={14}/>Search</button>
            <label className="checkbox-field"><input name="history" type="checkbox"/>Include superseded lessons</label>
          </form>
          {error ? <p role="alert">{error}</p> : !result ? <p role="status">Reading checkpoint…</p> :
            !result.records.length ? <p>No matching lessons at this checkpoint.</p> : <>
              {result.records.map(entry => <article key={entry.specialist + entry.id} className="knowledge-record">
                <div className="sp-actions"><strong>{entry.kind}</strong><small>{entry.specialist}{!entry.active && ' · Superseded'}</small></div>
                <p>{entry.text}</p>
                <div className="sp-actions">
                  <button className="sp-chip" onClick={() => setChecking(entry)}>View evidence</button>
                  {!locked && entry.active && <button className="sp-chip" onClick={() => setLinking(entry)}>
                    <Link2 size={14}/>Link to specialist
                  </button>}
                  {filters.query && entry.reason && <small>Matched {entry.reason}</small>}
                </div>
              </article>)}
              <Pager offset={offset} next={result.nextOffset} step={12} move={setOffset}/>
            </>}
        </div>
      </div>}
    {checking && <Evidence base={base} pin={data.head} specialist={checking.specialist} id={checking.id} close={() => setChecking(undefined)}
      correct={locked ? undefined : entry => {setChecking(undefined); setEditing(entry);}}/>}
    {editing && <RecordEditor base={base} initial={editing === 'new' ? undefined : editing} topics={data.specialists}
      selected={specialist} head={data.head} close={() => setEditing(undefined)} refresh={refresh}/>}
    {linking && <LinkLesson base={base} head={data.head} entry={linking} topics={data.specialists}
      close={() => setLinking(undefined)} refresh={refresh}/>}
  </>;
}

function Evidence({base, pin, id, specialist, close, correct}: {
  base: string; pin: string; id: string; specialist: string; close: () => void; correct?: (entry: Entry) => void;
}) {
  const [selected, setSelected] = useState(id);
  const {data, error} = useQuery<Records>(base + '/read', {pin, id: selected, specialist: selected === id ? specialist : undefined});
  const record = data?.records.find(r => r.id === selected);
  return <Modal title="Lesson evidence" onClose={close}>
    <div className="form-fields">
      {record ? <>
        <div><strong>{record.specialist} · {record.kind}</strong>
          <p>{time(record.created)}{!record.active && ' · Superseded'}</p>
          <small>Lesson <code>{record.id}</code></small>
          <p>{record.author}{record.revision && ' · Source ' + short(record.revision)}
            {record.revision && (record.dirty === true ? ' · Uncommitted changes' : record.dirty == null ? ' · Working tree state unknown' : ' · Clean')}</p></div>
        <p className="sp-original">{record.text}</p>
        {record.sourceChanged && <p role="alert">The project revision changed since this lesson. Recheck the result before relying on it.</p>}
        {!!record.missingSources?.length && <p role="alert">Missing evidence in this folder · {record.missingSources.join(", ")}</p>}
        {record.appliesWhen && <div><strong>Applies when</strong><p>{record.appliesWhen}</p></div>}
        {record.basis && <div><strong>Evidence</strong><p>{record.basis}</p></div>}
        {record.check && <div><strong>How to verify</strong><pre>{record.check}</pre></div>}
        {record.limitations && <div><strong>Limitations</strong><p>{record.limitations}</p></div>}
        {record.sources.length > 0 && <div><strong>Sources</strong>{record.sources.map(s => <p key={s}>{s}</p>)}</div>}
        <div className="sp-actions">
          {record.supersedes && <button className="sp-chip" onClick={() => setSelected(record.supersedes!)}>Previous lesson</button>}
          {id !== selected && <button className="sp-chip" onClick={() => setSelected(id)}>Return to selection</button>}
          {correct && record.active && <button className="button secondary" onClick={() => correct(record)}>Correct lesson</button>}
        </div>
      </> : error || data ? <p role="alert">{error || 'Lesson unavailable.'}</p> : <p role="status">Reading evidence…</p>}
    </div>
  </Modal>;
}

interface DialogProps { base: string; head: string; close: () => void; refresh: () => void }
function RecordEditor({base, head, topics, selected, initial, close, refresh}: DialogProps & {
  topics: Specialist[]; selected: string; initial?: Entry;
}) {
  const [text, setText] = useState('');
  const [kind, setKind] = useState(initial ? 'correction' : 'decision');
  const [sources, setSources] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const retry = useRef({payload: '', key: ''});
  const lines = (source: string) => source.split('\n').map(s => s.trim()).filter(Boolean);
  return <Modal title={initial ? 'Correct lesson' : 'Add lesson'} onClose={() => {if (!busy) close();}}>
    <form className="form-fields" onSubmit={async event => {
      event.preventDefault(); setBusy(true); setError('');
      const f = new FormData(event.currentTarget);
      const change = {
        specialist: f.get('specialist'), kind, text, supersedes: initial?.id, sources: lines(sources),
        appliesWhen: f.get('appliesWhen'), check: f.get('check'), basis: f.get('basis'), limitations: f.get('limitations'), parent: f.get('parent') || undefined,
        description: f.get('description') || undefined, renameTo: f.get('renameTo') || undefined,
        aliases: f.get('aliases') ? lines(String(f.get('aliases'))) : undefined,
        paths: f.get('paths') ? lines(String(f.get('paths'))) : undefined
      };
      const payload = {expectedHead: head, summary: f.get('summary'), changes: [change]};
      const json = JSON.stringify(payload);
      if (retry.current.payload !== json) retry.current = {payload: json, key: crypto.randomUUID()};
      try {
        await post(base + '/checkpoint', {...payload, retryKey: retry.current.key});
        refresh();
      } catch (e) {setError(errorMessage(e)); setBusy(false);}
    }}>
      <label>Specialist<input data-autofocus name="specialist" list="project-topics" maxLength={100} placeholder="Choose or name a specialist"
        required defaultValue={initial?.specialist ?? selected} readOnly={!!initial}/></label>
      <datalist id="project-topics">{topics.map(t => <option key={t.id}>{t.name}</option>)}</datalist>
      {initial ? <p>Replaces “{initial.text.slice(0,160)}”</p> :
        <label>Lesson type<select aria-label="Lesson type" value={kind} onChange={e => setKind(e.target.value)}>
          {kinds.filter(k => k !== 'correction').map(k => <option key={k}>{k}</option>)}
        </select></label>}
      <label>Lesson<textarea value={text} onChange={e => setText(e.target.value)} rows={4} maxLength={32000} required/></label>
      <label>Applies when<input name="appliesWhen" maxLength={1000} placeholder="Conditions and assumptions"/></label>
      <label>Evidence<input name="basis" maxLength={1000} placeholder="Observed result or rationale"/></label>
      <label>How to verify<textarea name="check" maxLength={1000} rows={2} placeholder="Reproduction steps or test command"/></label>
      <label>Sources, one per line<textarea value={sources} onChange={e => setSources(e.target.value)} rows={2}/></label>
      <label>Limitations<input name="limitations" maxLength={1000}/></label>
      <details>
        <summary>Update specialist details</summary>
        <div className="form-fields">
          <small>Leave fields blank to keep existing values. Entered lists replace previous values.</small>
          <label>Rename to<input name="renameTo" maxLength={100}/></label>
          <label>Parent specialist<input name="parent" list="project-topics" maxLength={100}/></label>
          <label>Description<input name="description" maxLength={1000}/></label>
          <label>Aliases, one per line<textarea name="aliases" rows={2}/></label>
          <label>Paths, one per line<textarea name="paths" rows={2}/></label>
        </div>
      </details>
      <label>Checkpoint summary<input name="summary" maxLength={1000}/></label>
      {error && <p role="alert">{error}</p>}
      <button className="button primary" disabled={busy}>Save checkpoint</button>
    </form>
  </Modal>;
}

function LinkLesson({base, head, entry, topics, close, refresh}: DialogProps & {entry: Entry; topics: Specialist[]}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const retry = useRef({name: '', key: ''});
  return <Modal title="Link to specialist" onClose={() => {if (!busy) close();}}>
    <form className="form-fields" onSubmit={async event => {
      event.preventDefault(); setBusy(true); setError('');
      const name = String(new FormData(event.currentTarget).get('name')).trim();
      if (name !== retry.current.name) retry.current = {name, key: crypto.randomUUID()};
      try {
        await post(base + '/checkpoint', {expectedHead: head, retryKey: retry.current.key,
          summary: 'Link lesson to ' + name, changes: [{specialist: name, kind: 'link', linkId: entry.id, text: ''}]});
        refresh();
      } catch (e) {setError(errorMessage(e)); setBusy(false);}
    }}>
      <p>{entry.text}</p>
      <small>Both specialists will use the same lesson, including future corrections.</small>
      <label>Target specialist<input data-autofocus name="name" required maxLength={100} list="other-topics"
        placeholder="Choose or name a specialist"/></label>
      <datalist id="other-topics">{topics.filter(t => t.name !== entry.specialist).map(t => <option key={t.id}>{t.name}</option>)}</datalist>
      {error && <p role="alert">{error}</p>}
      <button className="button primary" disabled={busy}>Save link</button>
    </form>
  </Modal>;
}

export function HistoryPanel({base, data, inspect}: Pick<Workspace, 'base' | 'data'> & {inspect: (id: string) => void}) {
  const [offset, setOffset] = useState(0);
  const [comparison, setComparison] = useState<{from: string; to: string}>();
  const {data: history, error} = useQuery<History>(base + '/history', {pin: data.head, offset, limit: 12});
  return <div className="checkpoint-history">
    {error && <p role="alert">{error}</p>}
    {history?.commits.length === 0 && <p>No checkpoints on this branch yet.</p>}
    {history?.commits.map(commit => <article key={commit.id}>
      <div className="sp-actions"><strong>{commit.summary}</strong>
        <code title={commit.id}>{short(commit.id)}</code></div>
      <small>{time(commit.created)} · {commit.author}
        {commit.git?.revision && ' · Git ' + short(commit.git.revision)}
        {commit.git?.revision && (commit.git.dirty ? ' · Modified' : commit.git?.dirty == null ? ' · Working tree state unknown' : ' · Clean')}</small>
      {commit.parents.length > 0 && <p>Based on {commit.parents.map(short).join(' + ')}</p>}
      <div className="sp-actions">
        <button className="sp-chip" onClick={() => inspect(commit.id)}>Inspect checkpoint</button>
        <button className="sp-chip" onClick={() => setComparison({from: commit.parents[0] || 'empty', to: commit.id})}>
          <GitCompare size={14}/>View changes</button>
        {commit.id !== data.head && <button className="sp-chip" onClick={() => setComparison({from: commit.id, to: data.head})}>
          Compare with current</button>}
      </div>
    </article>)}
    <Pager offset={offset} next={history?.nextOffset} step={12} move={setOffset}/>
    {comparison && <Comparison base={base} head={data.head} {...comparison} close={() => setComparison(undefined)}/>}
  </div>;
}

function Comparison({base, head, from, to, close}: Pick<DialogProps,'base'|'head'|'close'> & {from: string; to: string}) {
  const [offset, setOffset] = useState(0);
  const {data, error} = useQuery<History>(base + '/history', {pin: head, from, to, offset, limit: 24});
  return <Modal title="Checkpoint changes" subtitle={short(from) + ' → ' + short(to)} onClose={close}>
    {error && <p role="alert">{error}</p>}
    {data && <>
      {!data.changes.length && <p>No changes.</p>}
      {data.changes.map((line, index) => <pre key={index}>{line}</pre>)}
      <Pager offset={offset} next={data.changes.length < 24 ? null : data.nextOffset} step={24} move={setOffset}/>
    </>}
  </Modal>;
}

export function Branches({base, data, locked, connect, switchTo, refresh}: Workspace & {
  connect: (setup: ProjectSetup) => void; switchTo: (branch: string) => Promise<void>;
}) {
  const [action, setAction] = useState<'Fork' | 'Worktree' | 'Switch'>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [selected, setSelected] = useState('');
  const [existing, setExisting] = useState(false);
  const names = Object.keys(data.branches);
  const worktrees = names.filter(n => data.branches[n] === data.head);
  function show(next: typeof action, branch = '') {
    setAction(next); setError(''); setSelected(branch); setExisting(false);
  }
  return <>
    <div className="sp-actions branch-bar">
      <GitBranch size={16}/>
      <select aria-label="Expertise branch" value={data.branch} disabled={locked} onChange={e => show('Switch', e.target.value)}>
        {names.map(name => <option key={name}>{name}</option>)}
      </select>
      <code title={data.head}>{short(data.head)}</code>
      {data.head !== 'empty' && <button className="sp-chip" onClick={() => show('Fork')}><GitFork size={14}/>Fork</button>}
      {data.git?.revision && data.checkpointRevision && worktrees.length > 0 &&
        <button className="sp-chip" onClick={() => show('Worktree', worktrees[0])}><FolderTree size={14}/>Worktree</button>}
    </div>
    {action && <Modal title={action === 'Worktree' ? 'Connect a worktree' : action + ' expertise branch'}
      onClose={() => {if (!busy) show(undefined);}}>
      <form className="form-fields" onSubmit={async event => {
        event.preventDefault(); setBusy(true); setError('');
        const f = new FormData(event.currentTarget);
        try {
          if (action === 'Fork') {
            await post(base + '/fork', {pin: data.head, name: f.get('name')});
          } else if (action === 'Worktree') {
            connect(await post<ProjectSetup>(base + '/worktree', {pin: data.head, branch: selected, root: f.get('root'), existing}));
            return;
          } else {await switchTo(selected); return;}
          refresh();
        } catch (e) {setError(errorMessage(e));} finally {setBusy(false);}
      }}>
        {action === 'Fork' && <>
          <p>Start from {short(data.head)}. This creates a separate expertise branch and leaves Codex on its current binding.</p>
          <label>Branch name<input name="name" data-autofocus required maxLength={80} pattern="[a-zA-Z0-9][a-zA-Z0-9_\-]*" title="Start with a letter or number. Use letters, numbers, underscores or hyphens."/></label>
        </>}
        {action === 'Switch' && <p>Use <strong>{selected}</strong> for future Codex sessions in this folder. Project files stay unchanged. Open a fresh thread after switching.</p>}
        {action === 'Worktree' && <>
          <label>Expertise branch<select value={selected} onChange={e => setSelected(e.target.value)}>
            {worktrees.map(name => <option key={name}>{name}</option>)}</select></label>
          <label className="checkbox-field"><input type="checkbox" checked={existing} onChange={e => setExisting(e.target.checked)}/>Register an existing worktree</label>
          <label>Absolute path<input name="root" required maxLength={4096}/></label>
          <p>{existing ? 'The existing checkout keeps its own Git revision. Check compatibility with this expertise branch.' :
            'This creates a detached checkout at the saved Git revision. Uncommitted files cannot be restored.'} The new binding has its own token.</p>
        </>}
        {error && <p role="alert">{error}</p>}
        <button className="button primary" disabled={busy}>{action === 'Worktree' ? existing ? 'Register worktree' : 'Create worktree' :
          action + ' branch'}</button>
      </form>
    </Modal>}
  </>;
}
