import { useEffect, useState } from 'react';
import { Check, CirclePause, Copy, FolderOpen, GitBranch, History, Monitor, Pause, Play, Plus, RefreshCw, Settings2, Waypoints } from 'lucide-react';
import { errorMessage, post, request } from './api';
import { AtlasMark, Modal } from './Dialogs';
import { applyTheme, readTheme, type ThemeMode } from './theme';
import { short, time, useQuery, type Project, type ProjectSetup, type Overview, type Options } from './projectApi';
import { Knowledge, Branches, HistoryPanel } from './Knowledge';

const tabs = [['Expertise', Waypoints], ['History', History], ['Codex Desktop', Monitor], ['Project settings', Settings2]] as const;
type Tab = typeof tabs[number][0];
type Confirm = 'rotate' | 'delete';
type CodexStatus = {configured: boolean; managed: boolean; tracked?: boolean; message?: string};

function SetupScope() {
  return <>Adds MCP and hooks to this folder’s <code>.codex/config.toml</code>. ATLAS skips tracked files. For untracked files it excludes this path locally in the containing Git repository. Credentials stay outside the project.</>;
}

async function installCodex(base: string) {
  const status = await post<CodexStatus>(base + '/codex/install');
  if (!status.configured && !status.tracked) throw new Error(status.message || 'Check the folder permissions and try again.');
}

function Permissions({project}: {project?: Project}) {
  const [write, setWrite] = useState(project?.writable ?? false);
  return <>
    <label className="checkbox-field"><input type="checkbox" name="writable" checked={write} onChange={e => setWrite(e.target.checked)}/>
      Let Codex save expertise checkpoints</label>
    <label className="checkbox-field"><input name="autoContinue" type="checkbox" disabled={!write} defaultChecked={project?.autoContinue}/>
      Ask Codex once about edits missing a checkpoint. This can use extra tokens.</label>
    <small>ATLAS keeps hook metadata locally. Codex may share retrieved lessons with your model provider. Keep secrets out of checkpoints.</small>
  </>;
}
const permissions = (form: FormData) => ({
  writable: form.has('writable'), autoContinue: form.has('writable') && form.has('autoContinue'),
});

declare global {
  interface Window {
    atlasDesktop?: {chooseFolder: () => Promise<string | null>};
  }
}

function ProjectFields({busy, setBusy, setError}: {
  busy: boolean; setBusy: (busy: boolean) => void; setError: (error: string) => void;
}) {
  const [root, setRoot] = useState('');
  const [name, setName] = useState<string>();
  const [clonePath, setClonePath] = useState('');
  const picker = window.atlasDesktop?.chooseFolder;
  const suggestedName = root.split(/[\\/]/).filter(Boolean).at(-1)?.trim().slice(0, 100) ?? '';
  async function pick(setPath: (value: string) => void) {
    if (!picker || busy) return;
    setBusy(true);
    setError('');
    try {
      const path = await picker();
      if (path) setPath(path);
    } catch {
      setError('Could not open the folder picker. Enter the full folder path instead.');
    } finally {
      setBusy(false);
    }
  }
  return <>
    <FolderOpen size={34}/>
    <div><h1>Connect a project</h1>
      <p>Choose a local folder. ATLAS keeps expertise history separately.</p></div>
    <div className="folder-field">
      <label htmlFor="project-root">Project folder</label>
      <div>
        <input id="project-root" name="root" required maxLength={4096} value={root} title={root}
          onChange={e => setRoot(e.target.value)} autoComplete="off" spellCheck={false}
          placeholder={picker ? 'Choose a folder or enter its full path' : 'Enter the full path to your project folder'}/>
        {picker && <button type="button" className="button secondary" disabled={busy}
          aria-label="Browse for project folder" onClick={() => void pick(setRoot)}><FolderOpen size={16}/>Browse…</button>}
      </div>
    </div>
    <label>Project name<input name="name" maxLength={100} required placeholder="Simulation editor" autoComplete="off"
      value={name ?? suggestedName} onChange={e => setName(e.target.value)}
      onBlur={() => { if (!name?.trim()) setName(undefined); }}/></label>
    <details>
      <summary>Start from an existing expertise repository</summary>
      <div className="folder-field">
        <label htmlFor="expertise-folder">Local path to trusted expertise repository</label>
        <div>
          <input id="expertise-folder" name="clonePath" maxLength={4096} value={clonePath} title={clonePath}
            onChange={e => setClonePath(e.target.value)} autoComplete="off" spellCheck={false}
            placeholder="Full path to an ATLAS expertise repository"/>
          {picker && <button type="button" className="button secondary" disabled={busy}
            aria-label="Browse for expertise repository" onClick={() => void pick(setClonePath)}><FolderOpen size={16}/>Browse…</button>}
        </div>
      </div>
      <small>Leave blank to start fresh. Verify imported lessons against this project before using them.</small>
    </details>
  </>;
}

export default function Projects() {
  const [projects, setProjects] = useState<Project[]>([]);
  const [agentUrl, setAgentUrl] = useState('');
  const [selected, setSelected] = useState('');
  const [token, setToken] = useState('');
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [tab, setTab] = useState<Tab>('Expertise');
  const project = projects.find(p => p.id === selected);
  useEffect(() => {
    const ctl = new AbortController();
    void request<{projects: Project[]; agentUrl: string; error?: string}>('/projects', {signal: ctl.signal}).then(data => {
      if (ctl.signal.aborted) return;
      if (data.error) setError(data.error);
      setProjects(data.projects); setSelected(data.projects[0]?.id ?? ''); setAgentUrl(data.agentUrl);
    }).catch(e => {if (!ctl.signal.aborted) setError(errorMessage(e));}).finally(() => {if (!ctl.signal.aborted) setLoading(false);});
    return () => ctl.abort();
  }, []);
  function select(id: string) {
    setError(''); setSelected(id); setTab('Expertise');
  }
  function update(next: Project) {
    setProjects(old => old.some(p => p.id === next.id) ? old.map(p => p.id === next.id ? next : p) : [...old, next]);
  }
  function connect(setup: ProjectSetup, automatic = false) {
    update(setup.project); select(setup.project.id); setAgentUrl(setup.agentUrl);
    setToken(automatic ? '' : setup.token); setTab('Codex Desktop');
  }
  function remove() {
    const remaining = projects.filter(p => p.id !== selected);
    setProjects(remaining); select(remaining[0]?.id ?? '');
  }

  return <div className="library-shell projects">
    <aside className="sp-rail">
      <div className="sp-brand"><AtlasMark/> ATLAS</div>
      <button className="button secondary" disabled={busy || loading} onClick={() => select('')}><Plus size={15}/>Add project</button>
      <nav aria-label="Projects">
        <h2 className="kicker">Projects</h2>
        {projects.map(p => <button key={p.id} aria-current={selected === p.id || undefined} title={p.root}
          disabled={busy} onClick={() => {if (selected !== p.id) select(p.id);}}>
          <FolderOpen size={16}/><span>{p.name}</span>{p.paused && <CirclePause size={14} aria-label="Paused"/>}
        </button>)}
      </nav>
      <div className="sp-links">
        <select aria-label="Appearance" defaultValue={readTheme()} onChange={e => applyTheme(e.target.value as ThemeMode)}>
          <option value="system">System theme</option><option value="dark">Dark theme</option><option value="light">Light theme</option>
        </select>
      </div>
    </aside>
    <main className="sp-main">
      <div className="sp-scroll" key={selected}>
        {!project && error && <p className="inline-error" role="alert">{error}</p>}
        {loading ? <p className="sp-page" role="status">Loading projects…</p> : !project ?
          <form className="sp-page form-fields connect-form" onSubmit={async event => {
            event.preventDefault();
            if (busy) return;
            setBusy(true); setError('');
            const data = new FormData(event.currentTarget);
            try {
              const setup = await post<ProjectSetup>('/projects', {name: data.get('name'), root: data.get('root'),
                clonePath: data.get('clonePath') || undefined, ...permissions(data)});
              const automatic = data.has('setupCodex');
              let failure = '';
              if (automatic) {
                try {await installCodex('/projects/' + setup.project.id);}
                catch (e) {failure = 'Project added. Codex setup failed. ' + errorMessage(e);}
              }
              connect(setup, automatic);
              setError(failure);
            } catch (e) {setError(errorMessage(e));} finally {setBusy(false);}
          }}>
            <ProjectFields busy={busy} setBusy={setBusy} setError={setError}/>
            <h2>Codex access</h2>
            <div>
              <label className="checkbox-field"><input name="setupCodex" type="checkbox" defaultChecked disabled={busy}
                aria-describedby="setup-scope"/>Set up Codex Desktop</label>
              <small id="setup-scope"><SetupScope/></small>
            </div>
            <Permissions/>
            <div className="sp-actions"><button className="button primary" disabled={busy}>Connect project</button>
              {projects.length > 0 && <button type="button" className="button secondary" disabled={busy}
                onClick={() => select(projects[0].id)}>Cancel</button>}</div>
          </form> :
          <Workspace key={project.id} initialError={error} {...{project, tab, setTab, connect, remove, update, agentUrl}}/>}
      </div>
    </main>
    {token && <Modal title="Save your project token now" onClose={() => {if (window.confirm('Close the token without confirming you saved it?')) setToken('');}}>
      <div className="form-fields">
        <p>This token grants access to {project?.name}. Store it in a secret manager. You can replace it later, but you cannot reveal it again.</p>
        <label>ATLAS_PROJECT_TOKEN<input data-autofocus type="password" readOnly autoComplete="off" value={token} onFocus={e => e.target.select()}/></label>
        <div className="sp-actions"><CopyButton text={token} label="Copy token"/>
          <button className="button primary" onClick={() => setToken('')}>I’ve saved the token</button></div>
      </div>
    </Modal>}
  </div>;
}

function Workspace({project, update, remove, connect, tab, setTab, agentUrl, initialError}: {
  project: Project; update: (p: Project) => void; remove: () => void; connect: (s: ProjectSetup) => void;
  tab: Tab; setTab: (name: Tab) => void; agentUrl: string; initialError: string;
}) {
  const base = '/projects/' + project.id;
  const [revision, setRevision] = useState(0);
  const [busy, setBusy] = useState(false);
  const [confirming, setConfirming] = useState<Confirm>();
  const [error, setError] = useState(initialError);
  const [notice, setNotice] = useState('');
  const [preview, setPreview] = useState('');
  const {data, error: loadError} = useQuery<Overview>(base + '/open', {pin: preview || project.pin || 'latest', limit: 50}, revision);
  const refresh = () => setRevision(v => v + 1);
  function navigate(name: Tab) {
    setTab(name); refresh(); setError(''); setNotice('');
  }
  async function run(action: () => Promise<void>) {
    setBusy(true); setError(''); setNotice('');
    try {await action();} catch (e) {setError(errorMessage(e));} finally {setBusy(false);}
  }
  async function options(patch: Partial<Options>) {
    const {branch, pin, writable, autoContinue} = project;
    update(await post<Project>(base + '/options', {branch, pin, writable, autoContinue, ...patch}));
    setPreview(''); refresh(); setNotice('Project settings saved.');
  }
  const confirmLabels = {
    rotate: ['Replace project token?', 'This immediately revokes the old manual token. Update any clients using that token after saving its replacement.', 'Replace token'],
    delete: ['Delete project?', 'This revokes access and removes unmodified ATLAS entries from untracked Codex settings. Deleting the last connection can permanently delete its expertise repository. Clone it first if you need a backup. Your project folder stays in place.', 'Delete project data']
  };
  return <div className="sp-page project-workspace">
    <header className="project-title">
      <div>
        <div className="kicker"><GitBranch size={14}/> {project.branch} {project.pin && ' · pinned'} · {project.paused ? 'Paused' : project.writable && !project.pin ? 'Codex can contribute' : 'Codex read only'}</div>
        <h1>{project.name}</h1><code>{project.root}</code>
      </div>
      <div className="sp-actions">
        <button className="button secondary" disabled={busy} onClick={() => {setError(''); setNotice(''); refresh();}}><RefreshCw size={14}/>Reload</button>
        <button className="button secondary" disabled={busy} onClick={() => void run(async () => {
          update(await post<Project>(base + '/pause', {paused: !project.paused})); refresh();
        })}>{project.paused ? <><Play size={14}/>Resume access</> : <><Pause size={14}/>Pause access</>}</button>
      </div>
    </header>
    <nav className="project-tabs" aria-label="Project views">{tabs.map(([name, Icon]) =>
      <button key={name} disabled={busy} aria-current={tab === name ? 'page' : undefined} onClick={() => navigate(name)}>
        <Icon size={15}/>{name}</button>)}</nav>
    {project.paused && <p className="sp-note">Agent access is paused. You can still inspect the repository here.</p>}
    {notice && <p role="status">{notice}</p>}
    {(error || loadError) && <p role="alert">{error || loadError}</p>}
    {tab === 'Codex Desktop' && <Connection {...{base, revision, busy}} root={project.root} url={agentUrl} overview={data}
      rotate={() => setConfirming('rotate')} configure={install => void run(async () => {
        if (install) await installCodex(base);
        else await post(base + '/codex/remove');
        refresh();
      })}/>}
    {tab === 'Project settings' && <>
      <form className="form-fields connect-form" key={project.grantVersion} onSubmit={event => {
        event.preventDefault();
        const settings = permissions(new FormData(event.currentTarget));
        void run(() => options(settings));
      }}>
        <h2>Codex permissions</h2>
        {project.pin && <p>While pinned, Codex can only read historical knowledge.</p>}
        <Permissions project={project}/>
        <div><button className="button primary" disabled={busy}>Save permissions</button></div>
      </form>
      <section>
        <h2>Expertise repository</h2>
        {data?.repositoryPath && <>
          <p>Clone this local Git repository to carry your expertise to another project folder. Review the history before sharing it.</p>
          <label>Repository path<input readOnly value={data.repositoryPath} onFocus={e => e.currentTarget.select()}/></label>
        </>}
        <div className="sp-actions">
          <button className="sp-chip danger" onClick={() => setConfirming('delete')}>Delete project</button>
        </div>
      </section>
    </>}
    {(tab === 'Expertise' || tab === 'History') && (data ? <>
      {preview ? <div className="sp-actions branch-bar"><strong>Inspecting {short(preview)}</strong><small>Read only · Codex binding unchanged</small>
        <button className="sp-chip" onClick={() => setPreview('')}>Return to current</button>
        <button className="sp-chip" disabled={busy} onClick={() => void run(() => options({pin: preview}))}>Pin for Codex</button></div> :
        project.pin ? <div className="sp-actions branch-bar"><strong>Codex pinned to {short(project.pin)}</strong>
          <button className="sp-chip" disabled={busy} onClick={() => void run(() => options({pin: null}))}>Unpin and return to branch</button></div> : null}
      <Branches {...{base, data, connect, refresh}} locked={!!preview || !!project.pin} switchTo={branch => options({branch, pin: null})}/>
      {tab === 'History' ? <HistoryPanel {...{base, data}} inspect={id => {setPreview(id); setTab('Expertise');}}/> :
        <Knowledge key={data.head} {...{base, data, refresh}} locked={!!preview || !!project.pin} setup={() => navigate('Codex Desktop')}/>}
    </> : !loadError && <p role="status">Loading expertise…</p>)}
    {confirming && <Modal title={confirmLabels[confirming][0]} onClose={() => {if (!busy) setConfirming(undefined);}}>
      <div className="form-fields">
        <p>{confirmLabels[confirming][1]}</p>
        <div className="sp-actions">
          <button data-autofocus className="button secondary" disabled={busy} onClick={() => setConfirming(undefined)}>Cancel</button>
          <button className="button primary" disabled={busy} onClick={() => void run(async () => {
            setConfirming(undefined);
            if (confirming === 'rotate') connect(await post<ProjectSetup>(base + '/rotate'));
            else {
              await post(base + '/' + confirming);
              if (confirming === 'delete') remove();
            }
          })}>{confirmLabels[confirming][2]}</button>
        </div>
      </div>
    </Modal>}
  </div>;
}

function CopyButton({text, label}: {text: string; label: string}) {
  const [status, setStatus] = useState('');
  return <button className="button secondary" onClick={() => void navigator.clipboard.writeText(text)
    .then(() => setStatus('Copied'), () => setStatus('Select and copy manually'))}>
    {status === 'Copied' ? <Check size={14}/> : <Copy size={14}/>}{status || label}
  </button>;
}

const testPrompt = 'Call atlas_context with this thread’s ATLAS handle and tell me whether you found any prior project decisions.';

function Connection({base, revision, busy, root, url, overview, rotate, configure}: {
  base: string; revision: number; busy: boolean; root: string; url: string; overview?: Overview;
  rotate: () => void; configure: (install: boolean) => void;
}) {
  const h = overview?.health;
  const {data, error} = useQuery<CodexStatus>(base + '/codex', undefined, revision);
  const config = codexConfig(root);
  return <div className="connection">
    {!data && !error && <p role="status">Checking Codex settings…</p>}
    {error && <p role="alert">Could not check Codex settings. {error} Use Reload to check again.</p>}
    {data && <section>
      <h2>{data.tracked ? 'Git tracks this configuration' : data.configured ? 'MCP and hooks installed' : data.managed ? 'Codex setup needs attention' : 'Set up Codex Desktop'}</h2>
      {data.message && <p>{data.message}</p>}
      {data.tracked ? <p>Automatic setup is skipped. You can still use ATLAS here or connect a separate MCP client. Disconnecting leaves the tracked file in place.</p> : data.configured ? <>
        <ol>
          <li>Keep ATLAS running. Open this exact folder in Codex Desktop and confirm that you trust it.</li>
          <li>Review the ATLAS hooks in Codex and approve them if they look right. Start a fresh local thread and try the prompt below.</li>
          <li>Click <strong>Reload</strong> here. A new <strong>Hook received</strong> time confirms a hook ran.
            A new <strong>Brief requested</strong> time confirms Codex fetched context with its handle.</li>
        </ol>
        <div className="test-prompt"><p>{testPrompt}</p><CopyButton text={testPrompt} label="Copy test prompt"/></div>
        <small>Keep the machine-specific entries in <code>.codex/config.toml</code> local. If you move ATLAS, reapply setup and review the hooks again.</small>
      </> : <p><SetupScope/></p>}
      <div className="sp-actions">
        {!data.tracked && <button className={data.configured ? 'button secondary' : 'button primary'} disabled={busy}
          onClick={() => configure(true)}>{data.configured || data.managed ? 'Reapply setup' : 'Set up Codex Desktop'}</button>}
        {data.managed && <button className="sp-chip" disabled={busy} onClick={() => configure(false)}>{data.tracked ? 'Disconnect ATLAS' : 'Remove ATLAS entries'}</button>}
      </div>
    </section>}
    <section>
      <h2>Connection activity</h2>
      <small>Activity reflects the last observed events. Review History to see what Codex saved.</small>
      {h && <dl className="health">
        {Object.entries({'Hook received': time(h.lastEvent), 'Hint issued': time(h.lastHint), 'Brief requested': time(h.lastOpen),
          'Checkpoint': time(h.lastCheckpoint), 'Pending': h.pending, 'Replayed': h.replayed}).map(([item, value]) =>
          <div key={item}><dt>{item}</dt><dd>{value}</dd></div>)}
      </dl>}
    </section>
    <section>
      <details>
        <summary>Manual setup and project token</summary>
        <p>If you need a token for a manual connection, replace it here. Save the new token privately and update any clients that use it.</p>
        <button className="sp-chip" disabled={busy} onClick={rotate}>Replace project token</button>
        {data && !data.managed && !data.tracked && <>
          <ol>
            <li>Keep ATLAS running. Set <code>ATLAS_PROJECT_TOKEN</code> and <code>ATLAS_AGENT_URL</code> (<code>{url}</code>) in a local environment for this trusted folder only.</li>
            <li>With Atlas on your PATH, merge these entries into the project’s <code>.codex/config.toml</code>. Preserve existing settings and avoid duplicate hooks.</li>
            <li>Restart Codex Desktop, review the hooks and open a fresh thread in this folder.</li>
          </ol>
          <CopyButton text={config} label="Copy configuration"/>
          <pre>{config}</pre>
        </>}
      </details>
    </section>
  </div>;
}

const codexConfig = (root: string) => '[mcp_servers.atlas_project]\ncwd = ' + JSON.stringify(root) + '\ncommand = "Atlas"\nargs = ["--project-mcp"]\nenv_vars = ["ATLAS_PROJECT_TOKEN", "ATLAS_AGENT_URL"]\n' +
  ['SessionStart', 'UserPromptSubmit', 'PostToolUse', 'Stop', 'Interrupt'].map(event =>
    '\n[[hooks.' + event + ']]\n' + (event === 'PostToolUse' ? 'matcher = "^apply_patch$"\n' : '') +
    '[[hooks.' + event + '.hooks]]\ntype = "command"\ncommand = "Atlas --codex-hook"\ntimeout = ' + (event === 'Interrupt' ? 3 : 6) + '\n').join('');
