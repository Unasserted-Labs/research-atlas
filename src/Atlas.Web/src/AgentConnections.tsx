import { useCallback, useEffect, useRef, useState } from 'react';
import { ArrowLeft, ArrowUpRight, Check, CheckCircle2, ChevronRight, Copy, Eye, FileText, Inbox, KeyRound, Link2, LoaderCircle, Plus, ShieldCheck, Unplug, X } from 'lucide-react';
import { api, errorMessage, nodePath, serverDate } from './api';
import { workspacesApi } from './Workspaces';
import { integrationsApi } from './integrationsApi';
import { AgentSubmissionContent, SubmissionAge } from './AgentSubmissionContent';
import type { AgentCapability, AgentGrant, AgentStatus, AgentSubmission, AgentSubmissionDetail, AgentSubmissionKind, CreatedAgentGrant } from './integrationsApi';
import type { ResearchNode, Workspace } from './types';

const capabilities: Record<AgentCapability, { title: string; description: string }> = {
  controlAtlas: { title: 'Full Atlas control', description: 'Use the specialist library, all workspaces, private chats, research, imports, and operational settings. Approve areas, accept reports, and resume research autonomously.' },
  readSpecialists: { title: 'Read specialist library', description: 'Read all specialist knowledge and history across projects. Excludes private chat sessions and paid work.' },
  read: { title: 'Read saved research', description: 'Read topics, notes, and sources in the selected branch.' },
  requestResearch: { title: 'Suggest research', description: 'Request research objectives and investigations for your approval.' },
  submitEvidence: { title: 'Submit evidence for review', description: 'Offer notes, experiment reports, and source pointers. You decide whether to add them.' },
  submitImport: { title: 'Submit research handoffs', description: 'Offer Markdown imports. You approve analysis and review the resulting draft.' },
};
function CapabilityPicker({ allowed, onChange, disabled, available }: { allowed: AgentCapability[]; onChange: (value: AgentCapability[]) => void; disabled: boolean; available?: AgentCapability[] }) {
  const fullControl = allowed.includes('controlAtlas');
  return <fieldset className="agent-capabilities"><legend>What can this assistant do?</legend>{(Object.keys(capabilities) as AgentCapability[]).filter(key => !available || available.includes(key)).map(key => <label key={key} className="checkbox-field"><input type="checkbox" aria-label={capabilities[key].title} checked={fullControl || allowed.includes(key)} disabled={disabled || fullControl && key !== 'controlAtlas'} onChange={event => onChange(key === 'controlAtlas' && event.target.checked ? Object.keys(capabilities) as AgentCapability[] : event.target.checked ? [...allowed, key] : allowed.filter(item => item !== key && !(key === 'controlAtlas' && item === 'readSpecialists')))}/><span><strong>{capabilities[key].title}</strong><small>{capabilities[key].description}</small></span></label>)}</fieldset>;
}
function ConnectionLocationPicker({ workspaces, workspaceId, scopeNodeId, onChange, disabled, fullControl, currentWorkspace, currentNodes, savedScopeTitle }: {
  workspaces: Workspace[]; workspaceId: string; scopeNodeId: string; onChange: (workspaceId: string, scopeNodeId: string) => void;
  disabled: boolean; fullControl: boolean; currentWorkspace: Workspace; currentNodes: ResearchNode[]; savedScopeTitle?: string;
}) {
  const [loaded, setLoaded] = useState<{ workspaceId: string; nodes: ResearchNode[] } | null>(null), [error, setError] = useState('');
  useEffect(() => {
    if (workspaceId === currentWorkspace.id) { setError(''); return; }
    const active = new AbortController(); setError('');
    api.state(active.signal, workspaceId).then(state => { if (!active.signal.aborted) setLoaded({ workspaceId, nodes: state.nodes }); })
      .catch(reason => { if (!active.signal.aborted) setError(errorMessage(reason)); });
    return () => active.abort();
  }, [workspaceId, currentWorkspace.id]);
  const nodes = (workspaceId === currentWorkspace.id ? currentNodes : loaded?.workspaceId === workspaceId ? loaded.nodes : []).filter(node => !node.archivedAt);
  const hasSavedScope = nodes.some(node => node.id === scopeNodeId);
  const loading = workspaceId !== currentWorkspace.id && loaded?.workspaceId !== workspaceId && !error;
  return <div className="agent-connection-location">
    <label>{fullControl ? 'Default workspace' : 'Allowed workspace'}<select aria-label="Connection workspace" value={workspaceId} disabled={disabled} onChange={event => {
      const selected = workspaces.find(item => item.id === event.target.value); if (selected) onChange(selected.id, selected.rootNodeId);
    }}>{workspaces.filter(item => !item.archivedAt || item.id === workspaceId).map(item => <option key={item.id} value={item.id} disabled={!!item.archivedAt}>{item.name}{item.archivedAt ? ' · archived' : ''}</option>)}</select></label>
    <label>{fullControl ? 'Default research location' : 'Allowed research scope'}<select aria-label="Agent research scope" value={scopeNodeId} disabled={disabled || loading || !!error} onChange={event => onChange(workspaceId, event.target.value)}>
      {!hasSavedScope && <option value={scopeNodeId} disabled>{loading ? 'Loading topics…' : savedScopeTitle || 'Select an available topic'}</option>}
      {nodes.map(node => <option key={node.id} value={node.id}>{nodePath(nodes, node.id).map(item => item.title).join(' / ')}</option>)}
    </select><span className="field-hint">{fullControl ? 'The saved default is used by focused tools. Full control also lets the assistant choose other workspaces explicitly.' : 'Includes this topic and its descendants in this workspace. This boundary stays fixed for the connection.'}</span></label>
    {error && <p className="inline-error" role="alert">Could not load topics: {error}</p>}
  </div>;
}
const fullControlDescription = 'Full Atlas control applies to every workspace, including private conversations and global settings. This assistant can approve new research, accept its own submitted measurements, and continue the same investigation. Credentials, connection permissions, and relaxing owner-set ceilings stay owner-controlled.';
const statusLabels: Record<string,string> = { pendingReview: 'Awaiting your review', pendingApproval: 'Awaiting research approval', awaitingApproval: 'Awaiting area approval', deferred: 'Saved for later', approved: 'Accepted', rejected: 'Rejected', queued: 'Queued', running: 'Researching', completed: 'Research completed', concluded: 'Research concluded', needsExperiment: 'Ready for a prototype', noProgress: 'Stopped: no further progress', budgetExhausted: 'Research allowance exhausted', paused: 'Research paused', failed: 'Needs attention', cancelled: 'Cancelled', analyzing: 'Analyzing import', ready: 'Import ready to review', applied: 'Import applied' };
const kindLabels: Record<AgentSubmissionKind,string> = { investigation: 'Research proposal', evidence: 'Unverified evidence', import: 'Research handoff', campaign: 'Research objective', experiment: 'Unverified experiment' };
const acceptLabels: Record<AgentSubmissionKind,string> = { investigation: 'Open research proposal', import: 'Accept and analyze import', evidence: 'Accept unverified evidence', campaign: 'Accept and plan research', experiment: 'Accept experiment record' };
function dateLabel(value: string | null) { return value ? serverDate(value).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : 'Not used yet'; }

export default function AgentConnections({ workspace, nodes, selectedId, onBusy, onChanged, onOpenRequest, initialView = 'connections' }: { workspace: Workspace; nodes: ResearchNode[]; selectedId: string; onBusy: (busy: boolean) => void; onChanged: () => void; onOpenRequest: (submission: AgentSubmission) => void; initialView?: 'connections'|'submissions' }) {
  const [status, setStatus] = useState<AgentStatus | null>(null), [grants, setGrants] = useState<AgentGrant[]>([]), [submissions, setSubmissions] = useState<AgentSubmission[]>([]);
  const [tab, setTab] = useState<'connections'|'submissions'>(initialView);
  const [workspaces, setWorkspaces] = useState<Workspace[]>([workspace]), [connectionWorkspace, setConnectionWorkspace] = useState(workspace.id);
  const [editingWorkspace, setEditingWorkspace] = useState(workspace.id), [editingScope, setEditingScope] = useState(selectedId);
  const [loading, setLoading] = useState(true), [busy, setBusy] = useState(false), [error, setError] = useState('');
  const [editingId, setEditingId] = useState<string | null>(null), [editingAllowed, setEditingAllowed] = useState<AgentCapability[]>([]), [permissionNotice, setPermissionNotice] = useState('');
  const [creating, setCreating] = useState(false), [name, setName] = useState(''), [scope, setScope] = useState(selectedId), [allowed, setAllowed] = useState<AgentCapability[]>(['read']);
  const [created, setCreated] = useState<CreatedAgentGrant | null>(null), [showToken, setShowToken] = useState(false), [showConfig, setShowConfig] = useState(false), [copied, setCopied] = useState('');
  const [showRevoked, setShowRevoked] = useState(false), [reviewId, setReviewId] = useState<string | null>(null), [review, setReview] = useState<AgentSubmissionDetail | null>(null), [reviewLoading, setReviewLoading] = useState(false);
  const mounted = useRef(true), controller = useRef<AbortController | null>(null), submissionSequence = useRef(0);
  const mutating = useRef(false);
  const readOnly = !!workspace.archivedAt;
  const load = useCallback(async (signal?: AbortSignal) => {
    try { const [currentStatus, currentGrants, requests, availableWorkspaces] = await Promise.all([integrationsApi.status(signal), integrationsApi.grants(signal), integrationsApi.submissions(signal), workspacesApi.list(signal)]); if (mounted.current && !signal?.aborted) { setStatus(currentStatus); setGrants(currentGrants); setSubmissions(requests); setWorkspaces(availableWorkspaces); setError(''); } }
    catch (reason) { if (mounted.current && !signal?.aborted) setError(errorMessage(reason)); }
    finally { if (mounted.current && !signal?.aborted) setLoading(false); }
  }, []);
  useEffect(() => {
    mounted.current = true; const active = new AbortController(); controller.current = active; void load(active.signal);
    let refreshing = false;
    const refresh = async () => { if (document.hidden || refreshing || mutating.current) return; refreshing = true; const serial = ++submissionSequence.current; try { const requests = await integrationsApi.submissions(active.signal); if (!active.signal.aborted && serial === submissionSequence.current) setSubmissions(requests); } catch { /* Keep the last loaded submissions; explicit refresh reports connection errors. */ } finally { refreshing = false; } };
    const timer = setInterval(() => void refresh(), 3000); document.addEventListener('visibilitychange', refresh);
    return () => { mounted.current = false; active.abort(); clearInterval(timer); document.removeEventListener('visibilitychange', refresh); };
  }, [load]);
  useEffect(() => {
    if (!reviewId) { setReview(null); return; }
    const active = new AbortController(); setReviewLoading(true); setReview(null); setError('');
    integrationsApi.submission(reviewId, active.signal).then(result => { if (!active.signal.aborted) setReview(result); }).catch(reason => { if (!active.signal.aborted) setError(errorMessage(reason)); }).finally(() => { if (!active.signal.aborted) setReviewLoading(false); });
    return () => active.abort();
  }, [reviewId]);
  async function perform(action: () => Promise<void>) { if (busy || mutating.current) return; mutating.current = true; submissionSequence.current++; setBusy(true); onBusy(true); setError(''); try { await action(); } catch (reason) { if (mounted.current) setError(errorMessage(reason)); } finally { mutating.current = false; if (mounted.current) setBusy(false); onBusy(false); } }
  async function copy(value: string, label: string) { try { await navigator.clipboard.writeText(value); setCopied(label); } catch { setError('Clipboard access is unavailable. Show the configuration and copy it manually.'); setShowConfig(true); } }
  function discardSecret() { setCreated(null); setShowToken(false); setShowConfig(false); setCopied(''); setCreating(false); setName(''); setAllowed(['read']); }
  const pending = submissions.filter(item => ['pendingReview','pendingApproval'].includes(item.status)).length;
  const reviewing = review ? submissions.find(item => item.id === review.request.id) || review.request : null;
  return <section className="agent-settings">
    {!(tab === 'submissions' && reviewId) && <><div className="agent-settings-intro"><span><Link2 size={22}/></span><div><h3>Connect another research assistant.</h3><p>Manage connections for this Atlas instance from any workspace. Full Atlas control lets one trusted assistant use every workspace; scoped connections stay within their allowed research area.</p></div></div>
    <div className="agent-boundary-note"><ShieldCheck size={17}/><p>Switching workspaces in the browser does not change an assistant’s saved default. You can update a full-control connection’s default here without replacing its token or client configuration.</p></div></>}
    {error && <div className="inline-error" role="alert">{error}<button type="button" className="text-button" onClick={() => void load(controller.current?.signal)}>Refresh connections</button></div>}
    {permissionNotice && <p className="inline-success" role="status"><Check size={15}/>{permissionNotice}</p>}
    {status?.listenerError && <div className="inline-error" role="alert">{status.listenerError}</div>}
    {loading ? <div className="import-loading"><LoaderCircle size={20} className="spin"/>Opening agent connections…</div> : created ? <div className="agent-secret-card">
      <div className="agent-secret-heading"><CheckCircle2 size={23}/><div><h4>{created.grant.name} is ready to connect.</h4><p>Save this configuration now. The token is shown once and is discarded when you leave this view.</p></div></div>
      <div className="agent-secret-actions"><button type="button" className="button primary" onClick={() => void copy(JSON.stringify(created.configuration, null, 2), 'configuration')}>{copied === 'configuration' ? <Check size={15}/> : <Copy size={15}/>}Copy client configuration</button><button type="button" className="button secondary" onClick={() => void copy(created.token, 'token')}>{copied === 'token' ? <Check size={15}/> : <Copy size={15}/>}Copy access token</button></div>
      <p className="field-hint">Add the client configuration to your assistant’s MCP connections. It contains the local command and this connection’s private token.</p>
      <button className="text-button" type="button" onClick={() => setShowConfig(value => !value)}><Eye size={14}/>{showConfig ? 'Hide configuration' : 'Show configuration'}</button>
      {showConfig && <label>Client configuration<textarea className="agent-configuration" readOnly value={JSON.stringify(created.configuration, null, 2)} rows={11} aria-label="Agent client configuration" spellCheck={false}/></label>}
      <label>Access token<div className="agent-token-field"><input aria-label="Agent access token" type={showToken ? 'text' : 'password'} value={created.token} readOnly autoComplete="off"/><button type="button" className="button secondary small" onClick={() => setShowToken(value => !value)}>{showToken ? 'Hide' : 'Show'}</button></div></label>
      {copied && <p className="inline-success" role="status"><Check size={14}/>Copied {copied === 'token' ? 'access token' : 'client configuration'}.</p>}
      <button type="button" className="button secondary" onClick={discardSecret}>I’ve saved the connection</button>
    </div> : <>
      <div className="agent-tabs" role="tablist" aria-label="Agent connections view"><button type="button" role="tab" aria-selected={tab === 'connections'} onClick={() => { setTab('connections'); setReviewId(null); }}>Connections<span>{grants.filter(grant => !grant.revokedAt).length}</span></button><button type="button" role="tab" aria-selected={tab === 'submissions'} onClick={() => { setTab('submissions'); setCreating(false); }}>Submissions in this workspace{pending > 0 && <span>{pending}</span>}</button></div>
      {tab === 'connections' ? <>
        {!creating && <div className="agent-list-toolbar"><span>{status?.agentListenerEnabled ? 'All connections on this Atlas instance' : 'Your first connection will enable local agent access'}</span><button type="button" className="button primary small" disabled={busy || !workspaces.some(item => !item.archivedAt)} onClick={() => { const target = workspaces.find(item => item.id === workspace.id && !item.archivedAt) || workspaces.find(item => !item.archivedAt); if (target) { setConnectionWorkspace(target.id); setScope(target.id === workspace.id ? selectedId : target.rootNodeId); } setCreating(true); setEditingId(null); setPermissionNotice(''); }}><Plus size={15}/>New connection</button></div>}
        {creating && <div className="agent-create-form"><h4>Create an agent connection</h4><label>Connection name<input aria-label="Agent connection name" value={name} onChange={event => setName(event.target.value)} maxLength={120} disabled={busy} placeholder="e.g. My research assistant"/></label><ConnectionLocationPicker workspaces={workspaces} workspaceId={connectionWorkspace} scopeNodeId={scope} onChange={(id, nodeId) => { setConnectionWorkspace(id); setScope(nodeId); }} disabled={busy} fullControl={allowed.includes('controlAtlas')} currentWorkspace={workspace} currentNodes={nodes}/>
          <CapabilityPicker allowed={allowed} onChange={setAllowed} disabled={busy} available={status?.capabilities}/>{allowed.includes('controlAtlas') && <p className="agent-full-control-note">{fullControlDescription}</p>}
          <div className="agent-form-actions"><button type="button" className="button subtle-button" disabled={busy} onClick={() => setCreating(false)}>Cancel</button><button type="button" className="button primary" disabled={busy || !name.trim() || !allowed.length || !scope || !workspaces.some(item => item.id === connectionWorkspace && !item.archivedAt)} onClick={() => void perform(async () => { const result = await integrationsApi.create(name.trim(), scope, allowed, connectionWorkspace); if (mounted.current) { setCreated(result); setGrants(previous => [result.grant, ...previous]); setStatus(previous => previous ? {...previous, agentListenerEnabled: true} : previous); } })}>{busy ? <LoaderCircle size={15} className="spin"/> : <KeyRound size={15}/>}Create connection</button></div>
        </div>}
        <div className="agent-grant-list">{grants.filter(grant => showRevoked || !grant.revokedAt).map(grant => <article className={`agent-grant ${grant.revokedAt ? 'revoked' : ''}`} key={grant.id} data-grant-id={grant.id}>
          <div className="agent-grant-heading"><Link2 size={17}/><h4>{grant.name}</h4>{grant.revokedAt ? <span className="outline-pill">Revoked</span> : <div className="agent-grant-actions"><button type="button" className="button subtle-button small" aria-label={`Edit permissions for ${grant.name}`} disabled={busy} onClick={() => { setEditingId(grant.id); setEditingAllowed(grant.capabilities); setEditingWorkspace(grant.workspaceId); setEditingScope(grant.scopeNodeId); setCreating(false); setPermissionNotice(''); }}>Edit permissions</button><button type="button" className="button subtle-button small" aria-label={`Revoke ${grant.name}`} disabled={busy} onClick={() => void perform(async () => { const updated = await integrationsApi.revoke(grant.id); if (mounted.current) { setGrants(previous => previous.map(item => item.id === updated.id ? updated : item)); setEditingId(null); } })}><Unplug size={14}/>Revoke</button></div>}</div>
          <p>{grant.capabilities.includes('controlAtlas') ? 'Full control across all Atlas workspaces and private conversations' : `Scoped access in ${grant.workspaceName}: ${grant.scopeNodeTitle} and its descendants`}</p>
          <p className="agent-grant-location">{grant.capabilities.includes('controlAtlas') ? 'Saved default' : 'Allowed location'}: <strong>{grant.workspaceName}</strong> / {grant.scopeNodeTitle}{grant.workspaceArchived ? ' · workspace archived' : grant.scopeArchived ? ' · topic archived' : ''}</p>
          <div className="agent-permission-tags">{(grant.capabilities.includes('controlAtlas') ? ['controlAtlas' as AgentCapability] : grant.capabilities).map(key => <span key={key}>{capabilities[key]?.title || key}</span>)}</div>
          <small>Created {dateLabel(grant.createdAt)} · {grant.lastUsedAt ? `Last used ${dateLabel(grant.lastUsedAt)}` : 'Not used yet'}</small>
          {editingId === grant.id && !grant.revokedAt && <div className="agent-permission-editor" role="group" aria-label={`Permissions for ${grant.name}`}>
            <CapabilityPicker allowed={editingAllowed} onChange={value => { setEditingAllowed(value); if (!value.includes('controlAtlas')) { setEditingWorkspace(grant.workspaceId); setEditingScope(grant.scopeNodeId); } }} disabled={busy} available={status?.capabilities}/>
            {editingAllowed.includes('controlAtlas') ? <><p className="agent-full-control-note">{fullControlDescription}</p>{grant.capabilities.includes('controlAtlas') && <ConnectionLocationPicker workspaces={workspaces} workspaceId={editingWorkspace} scopeNodeId={editingScope} onChange={(id, nodeId) => { setEditingWorkspace(id); setEditingScope(nodeId); }} disabled={busy} fullControl currentWorkspace={workspace} currentNodes={nodes} savedScopeTitle={grant.scopeNodeTitle}/>}</> : <p className="field-hint">Scoped access stays within {grant.workspaceName} / {grant.scopeNodeTitle} and its descendants. Submissions require review. Create another scoped connection to allow a different location.</p>}
            <p className="field-hint">Saving keeps the existing connection token and client configuration. Changes apply to subsequent tool requests.</p>
            <div className="agent-form-actions"><button type="button" className="button subtle-button" disabled={busy} onClick={() => setEditingId(null)}>Cancel</button><button type="button" className="button primary" disabled={busy || !editingAllowed.length} onClick={() => void perform(async () => {
              const location = grant.capabilities.includes('controlAtlas') && editingAllowed.includes('controlAtlas') && (editingWorkspace !== grant.workspaceId || editingScope !== grant.scopeNodeId) ? { workspaceId: editingWorkspace, scopeNodeId: editingScope } : undefined;
              const updated = await integrationsApi.update(grant.id, editingAllowed, location);
              if (mounted.current) { setGrants(previous => previous.map(item => item.id === updated.id ? updated : item)); setEditingId(null); setPermissionNotice(`Connection saved for ${updated.name}. Its existing token continues to work; no client configuration change is needed.`); }
            })}>{busy ? <LoaderCircle size={15} className="spin"/> : <Check size={15}/>}Save permissions</button></div>
          </div>}
        </article>)}</div>
        {grants.some(grant => grant.revokedAt) && <label className="agent-show-revoked"><input type="checkbox" checked={showRevoked} onChange={event => setShowRevoked(event.target.checked)}/>Show revoked connections</label>}
        {!grants.length && !creating && <div className="agent-empty"><Link2 size={27}/><h4>No connected assistants yet.</h4><p>Create a scoped connection to read or submit research, or delegate Full Atlas control to a trusted coding assistant.</p></div>}
      </> : reviewId ? <div className="agent-submission-review"><button type="button" className="text-button" disabled={busy} onClick={() => setReviewId(null)}><ArrowLeft size={14}/>All submissions</button>{reviewLoading ? <div className="import-loading"><LoaderCircle size={19} className="spin"/>Loading the complete submission…</div> : review && reviewing ? <>
        <div className="agent-submission-meta"><span>{kindLabels[reviewing.kind]}</span><span>{statusLabels[reviewing.status] || reviewing.status}</span></div><h4>{reviewing.title}</h4><p className="agent-submission-origin">From {grants.find(grant => grant.id === reviewing.grantId)?.name || 'a connected agent'} · {nodes.find(node => node.id === reviewing.scopeNodeId)?.title || 'selected research scope'}</p><SubmissionAge submission={reviewing}/>
        <div className="note-card"><ShieldCheck size={17}/><p>{reviewing.kind === 'campaign' ? 'This assistant is requesting a research objective and an allowance. Review both before authorizing planning. New research areas need a decision from you or an assistant with Full Atlas control.' : 'Agent-supplied material is unverified. Review the complete content before accepting it. Source and artifact links are pointers that Atlas has not fetched.'}</p></div>
        <AgentSubmissionContent detail={review}/>
        {reviewing.error && <div className="inline-error" role="alert">{reviewing.error}</div>}
        {reviewing.status === 'pendingReview' && reviewing.kind !== 'investigation' ? <div className="agent-review-actions"><button type="button" className="button secondary" disabled={busy || readOnly} onClick={() => void perform(async () => { const updated = await integrationsApi.decide(reviewing.id, false); if (mounted.current) { setReview({...review,request:updated}); setSubmissions(previous => previous.map(item => item.id === updated.id ? updated : item)); } onChanged(); })}><X size={15}/>Reject submission</button><button type="button" className="button primary" disabled={busy || readOnly} onClick={() => void perform(async () => { const updated = await integrationsApi.decide(reviewing.id, true); if (mounted.current) { setReview({...review,request:updated}); setSubmissions(previous => previous.map(item => item.id === updated.id ? updated : item)); } onChanged(); })}>{busy ? <LoaderCircle className="spin" size={15}/> : <Check size={15}/>} {acceptLabels[reviewing.kind]}</button></div> : <div className="agent-submission-result-actions">
          {reviewing.campaignId && <button type="button" className="button secondary" onClick={() => onOpenRequest(reviewing)}><Inbox size={15}/>Open research campaign<ArrowUpRight size={14}/></button>}
          {(reviewing.proposalId || reviewing.importId || reviewing.findingId) && <button type="button" className="button secondary" onClick={() => onOpenRequest({...reviewing, campaignId: null})}>{reviewing.importId ? <FileText size={15}/> : <Inbox size={15}/>} {reviewing.importId ? 'Open import review' : reviewing.proposalId ? 'Open research proposal' : reviewing.kind === 'experiment' ? 'Open accepted experiment' : 'Open accepted evidence'}<ArrowUpRight size={14}/></button>}
        </div>}
      </> : null}</div> : <div className="agent-submission-list">{submissions.map(item => <button className="agent-submission-row" type="button" key={item.id} onClick={() => setReviewId(item.id)}><span className="agent-submission-row-icon">{item.kind === 'import' ? <FileText size={19}/> : <Inbox size={19}/>}</span><span><strong>{item.title}</strong><small>{kindLabels[item.kind]} · {statusLabels[item.status] || item.status}</small><SubmissionAge submission={item}/><span>{item.preview.slice(0,180)}{item.preview.length > 180 ? '…' : ''}</span></span><ChevronRight size={17}/></button>)}{!submissions.length && <div className="agent-empty"><Inbox size={27}/><h4>No submissions yet.</h4><p>Research objectives, experiments, evidence, and handoffs submitted to this workspace appear here for review.</p></div>}</div>}
    </>}
  </section>;
}
