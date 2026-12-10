import { categoryLabels } from './Graph';
import type { NodeCategory } from './types';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { ArrowLeft, ArrowRight, ArrowUpRight, Check, CheckCircle2, ChevronDown, ChevronRight, Clock3, FileText, FileUp, GitBranch, Inbox, Link2, LoaderCircle, Plus, RotateCcw, ShieldCheck, Sparkles, Square, X } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { errorMessage, nodePath, nodeScope, safeUrl } from './api';
import type { ProviderInfo, ResearchNode } from './types';
import { importsApi } from './importsApi';
import type { ImportDetail, ImportNodeChoice, ImportPlanNode, ImportStatus, ImportSummary } from './importsApi';
import type { SourceSelection } from './ImportResearch';
import './imports.css';

export function importKindLabel(kind: string) { return ({ finding: 'Claimed finding', hypothesis: 'Hypothesis', decision: 'Decision', rejectedApproach: 'Rejected approach', openQuestion: 'Open question', contradiction: 'Contradiction', nextStep: 'Next step', resumeBrief: 'Resume brief', experiment: 'Experiment', benchmark: 'Benchmark', paper: 'Paper' } as Record<string,string>)[kind] || kind.replace(/([a-z])([A-Z])/g, '$1 $2'); }
const statusLabels: Record<ImportStatus,string> = { queued: 'Queued', analyzing: 'Organizing', ready: 'Ready to review', applied: 'Added to research', failed: 'Needs attention', cancelled: 'Cancelled' };
function ImportStatusIcon({ status }: { status: ImportStatus }) { return status === 'queued' || status === 'analyzing' ? <LoaderCircle size={15} className="spin"/> : status === 'ready' ? <GitBranch size={15}/> : status === 'applied' ? <CheckCircle2 size={15}/> : status === 'failed' ? <X size={15}/> : <Clock3 size={15}/>; }
function descendants(nodes: ImportPlanNode[], key: string) { const keys = new Set([key]); let changed = true; while (changed) { changed = false; for (const node of nodes) if (node.parentKey && keys.has(node.parentKey) && !keys.has(node.key)) { keys.add(node.key); changed = true; } } return keys; }
function nodeDepth(nodes: ImportPlanNode[], key: string) { let depth = 0, node = nodes.find(item => item.key === key); const seen = new Set<string>(); while (node?.parentKey && !seen.has(node.parentKey)) { seen.add(node.parentKey); depth++; node = nodes.find(item => item.key === node!.parentKey); } return depth; }
function storageKey(id: string) { return `atlas.importReview.${id}`; }
function initialChoices(detail: ImportDetail): Record<string, ImportNodeChoice> {
  let saved: Record<string,ImportNodeChoice> = {}; try { saved = JSON.parse(localStorage.getItem(storageKey(detail.id)) || '{}') as Record<string,ImportNodeChoice>; } catch { /* Ready imports still open when browser storage is disabled. */ }
  const choices: Record<string,ImportNodeChoice> = {};
  for (const node of detail.plan?.nodes || []) { const previous = saved[node.key]; choices[node.key] = { category: previous?.category || node.category || 'investigation', key: node.key, included: typeof previous?.included === 'boolean' ? previous.included : true, title: typeof previous?.title === 'string' ? previous.title.slice(0,160) : node.title, existingNodeId: typeof previous?.existingNodeId === 'string' || previous?.existingNodeId === null ? previous.existingNodeId : node.existingNodeId }; }
  for (const node of detail.plan?.nodes || []) if (!choices[node.key]?.included) for (const key of descendants(detail.plan!.nodes, node.key)) choices[key].included = false;
  return choices;
}

export default function ImportsView({ selected, nodes, provider, focusedId, onFocus, onNew, onSelectNode, onSource, onWorkspaceChange, onReviewQueue, onResume, disabled = false }: { selected: ResearchNode; nodes: ResearchNode[]; provider: ProviderInfo; focusedId: string | null; onFocus: (id: string | null) => void; onNew: () => void; onSelectNode: (id: string) => void; onSource: (source: SourceSelection) => void; onWorkspaceChange: () => Promise<void>; onReviewQueue: () => void; onResume: (nodeId: string) => void; disabled?: boolean }) {
  const [history, setHistory] = useState<ImportSummary[]>([]), [detail, setDetail] = useState<ImportDetail | null>(null);
  const [loading, setLoading] = useState(true), [detailLoading, setDetailLoading] = useState(false), [busy, setBusy] = useState(false);
  const [error, setError] = useState(''), [historyError, setHistoryError] = useState('');
  const [choices, setChoices] = useState<Record<string,ImportNodeChoice>>({});
  const [openNode, setOpenNode] = useState<string | null>(null);
  const [showResume, setShowResume] = useState(false);
  const [showHistory, setShowHistory] = useState(false);
  const [retryInstructions, setRetryInstructions] = useState('');
  const [revising, setRevising] = useState(false);
  const instructionRevision = useRef('');
  const choicePlan = useRef('');
  const detailRef = useRef<ImportDetail | null>(null);
  const sourceId = useRef(focusedId); sourceId.current = focusedId;
  const listSequence = useRef(0), detailSequence = useRef(0);
  const refreshHistory = useCallback(async (signal?: AbortSignal) => { const serial = ++listSequence.current; try { const result = await importsApi.list(selected.id, signal); if (!signal?.aborted && serial === listSequence.current) { setHistory(result); setHistoryError(''); } } catch (e) { if (!signal?.aborted && serial === listSequence.current) setHistoryError(errorMessage(e)); } finally { if (!signal?.aborted && serial === listSequence.current) setLoading(false); } }, [selected.id]);
  useEffect(() => {
    const controller = new AbortController();
    const refreshVisible = () => { if (!document.hidden) void refreshHistory(controller.signal); };
    setLoading(true); void refreshHistory(controller.signal);
    const timer = setInterval(refreshVisible, 3000);
    document.addEventListener('visibilitychange', refreshVisible);
    return () => { controller.abort(); clearInterval(timer); document.removeEventListener('visibilitychange', refreshVisible); };
  }, [refreshHistory]);
  useEffect(() => {
    const controller = new AbortController(); let active = false;
    setDetail(null); detailRef.current = null; setError(''); setDetailLoading(!!focusedId); choicePlan.current = ''; setOpenNode(null); setChoices({});
    async function load() {
      if (!focusedId || active) return;
      const serial = ++detailSequence.current; active = true;
      try { const result = await importsApi.detail(focusedId, controller.signal); if (!controller.signal.aborted && serial === detailSequence.current && sourceId.current === focusedId) { detailRef.current = result; setDetail(result); setDetailLoading(false); } }
      catch (e) { if (!controller.signal.aborted) { setError(errorMessage(e)); setDetailLoading(false); } }
      finally { active = false; }
    }
    if (focusedId) void load();
    const refreshVisible = () => {
      if (!document.hidden && (!detailRef.current || ['queued','analyzing'].includes(detailRef.current.status))) void load();
    };
    const timer = setInterval(() => { if (!document.hidden && ['queued','analyzing'].includes(detailRef.current?.status || '')) void load(); }, 1800);
    document.addEventListener('visibilitychange', refreshVisible);
    return () => { controller.abort(); clearInterval(timer); document.removeEventListener('visibilitychange', refreshVisible); };
  }, [focusedId]);
  useEffect(() => { if (!detail || !['ready','applied'].includes(detail.status)) { choicePlan.current = ''; return; } if (!detail.plan || choicePlan.current === detail.id) return; choicePlan.current = detail.id; setChoices(initialChoices(detail)); setOpenNode(detail.plan.nodes.find(node => !node.parentKey)?.key || detail.plan.nodes[0]?.key || null); }, [detail]);
  useEffect(() => { if (!detail) return; const revision = `${detail.id}:${detail.instructionsVersion || 1}`; if (instructionRevision.current !== revision) { instructionRevision.current = revision; setRetryInstructions(detail.instructions || ''); setRevising(false); } }, [detail]);
  const planNodes = detail?.plan?.nodes || [];
  const orderedPlanNodes: ImportPlanNode[] = []; const orderedKeys = new Set<string>();
  const visit = (node: ImportPlanNode) => { if (orderedKeys.has(node.key)) return; orderedKeys.add(node.key); orderedPlanNodes.push(node); for (const child of planNodes.filter(candidate => candidate.parentKey === node.key)) visit(child); };
  for (const node of planNodes.filter(candidate => !candidate.parentKey)) visit(node); for (const node of planNodes) visit(node);
  const included = planNodes.filter(node => choices[node.key]?.included);
  const existingOptions = useMemo(() => nodeScope(nodes, detail?.targetNodeId || selected.id), [nodes, detail?.targetNodeId, selected.id]);
  const selectedNotes = included.reduce((sum,node) => sum + node.notes.length,0), selectedFollowUps = included.reduce((sum,node) => sum + node.followUps.length,0);
  const duplicates = included.filter((node,index,array) => choices[node.key]?.existingNodeId && array.findIndex(other => choices[other.key]?.existingNodeId === choices[node.key]?.existingNodeId) !== index);
  const invalidChoice = included.some(node => !choices[node.key].title.trim() || choices[node.key].existingNodeId && !existingOptions.some(existing => existing.id === choices[node.key].existingNodeId));
  function updateChoices(update: (previous:Record<string,ImportNodeChoice>) => Record<string,ImportNodeChoice>) {
    setChoices(old => { const next = update(old); if (detail) try { localStorage.setItem(storageKey(detail.id), JSON.stringify(next)); } catch { /* Editing remains available without local storage. */ } return next; });
  }
  function toggleNode(key: string, checked: boolean) { const affected = descendants(planNodes,key); updateChoices(old => Object.fromEntries(Object.entries(old).map(([id,value]) => [id, affected.has(id) ? {...value,included:checked} : value]))); }
  async function mutate(kind: 'apply'|'cancel'|'retry'|'reanalyze') {
    if (!detail || busy || disabled) return;
    setBusy(true); setError('');
    try {
      if (kind === 'retry' || kind === 'reanalyze') { choicePlan.current = ''; setChoices({}); try { localStorage.removeItem(storageKey(detail.id)); } catch { /* Best effort. */ } }
      if (kind === 'reanalyze') { const cancelled = await importsApi.cancel(detail.id); detailRef.current = cancelled; setDetail(cancelled); }
      const result = kind === 'apply' ? await importsApi.apply(detail.id, planNodes.map(node => choices[node.key])) : kind === 'cancel' ? await importsApi.cancel(detail.id) : await importsApi.retry(detail.id, retryInstructions === (detail.instructions || '') ? undefined : retryInstructions);
      if (kind === 'retry' || kind === 'reanalyze') setRevising(false);
      detailRef.current = result; setDetail(result); await refreshHistory();
      if (kind === 'apply') { try { localStorage.removeItem(storageKey(detail.id)); } catch { /* Best effort. */ } await onWorkspaceChange(); }
    } catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); }
  }
  const source = (startLine?:number,endLine?:number) => { if (detail) onSource({ importId: detail.id, fileName: detail.fileName, startLine, endLine }); };
  const historyList = <div className="import-history-list">{[...history].sort((a,b) => b.createdAt.localeCompare(a.createdAt)).map(item => <button className={`import-history-item ${item.status} ${item.id === focusedId ? 'active' : ''}`} key={item.id} onClick={() => { onFocus(item.id); setShowHistory(false); }}><span className="import-history-icon"><ImportStatusIcon status={item.status}/></span><span><strong>{item.fileName}</strong><small>{statusLabels[item.status]} · {new Date(item.createdAt).toLocaleDateString([], {month:'short',day:'numeric'})}</small></span><ChevronRight size={14}/></button>)}</div>;
  return <div className="imports-view">
    <header className="imports-header"><div><span className="tiny-eyebrow">PICK UP WHERE YOU LEFT OFF</span><h2>{focusedId ? 'Review your research handoff' : 'Bring the work you’ve already done.'}</h2></div><button className="button small primary-soft" onClick={onNew} disabled={disabled}><Plus size={13}/>Import research</button></header>
    {!focusedId && <p className="section-description">Import a conversation export, Markdown report, or working notes. Atlas organizes it into a draft tree you can review before it joins your research.</p>}
    {(error || historyError) && <div className="inline-error" role="alert">{error || historyError}</div>}
    {!focusedId ? loading ? <div className="import-loading"><LoaderCircle size={21} className="spin"/>Opening import history…</div> : history.length ? <><div className="import-history-heading"><span>IMPORTS IN THIS SCOPE</span><span>{history.length} documents</span></div>{historyList}<div className="import-history-note"><ShieldCheck size={13}/><p>Originals and analysis drafts are saved. Ready imports remain here until you apply or cancel them.</p></div></> : <div className="import-empty"><div className="import-empty-visual"><FileText size={28}/><span/><GitBranch size={28}/></div><h3>Your previous research is a head start.</h3><p>Start with a Markdown file or paste notes from a conversation. You’ll get connected topics, decisions, uncertainties, and a brief for resuming the work.</p><button className="button primary" onClick={onNew} disabled={disabled}><FileUp size={15}/>Import your first document</button><span>Markdown or plain text · Up to 1 MB</span></div> : <>
      <div className="import-detail-nav"><button className="text-button" onClick={() => onFocus(null)}><ArrowLeft size={13}/>All imports</button>{history.length > 1 && <button className="text-button" aria-expanded={showHistory} onClick={() => setShowHistory(!showHistory)}>Recent imports<ChevronDown size={12}/></button>}</div>{showHistory && historyList}
      {detailLoading || !detail ? <div className="import-loading"><LoaderCircle size={21} className="spin"/>Opening saved draft…</div> : <>
        <div className="import-document-card"><span className={`import-document-icon ${detail.status}`}><ImportStatusIcon status={detail.status}/></span><div><h3>{detail.fileName}</h3><span>{detail.lineCount.toLocaleString()} lines · Into {nodes.find(node => node.id === detail.targetNodeId)?.title || 'selected research scope'}</span></div><button className="button small secondary" onClick={() => source()}><FileText size={12}/>Original</button><span className={`import-status ${detail.status}`}>{statusLabels[detail.status]}</span></div>
        <details className="import-instruction-record"><summary><FileText size={15}/><span>Import instructions · version {detail.instructionsVersion || 1}</span><ChevronDown size={14}/></summary><div><p className="preserved-instructions">{detail.instructions || 'No additional instructions were supplied. Workspace research instructions still apply.'}</p>{(detail.instructionsHistory?.length || 0) > 1 && <details className="import-instruction-history"><summary>Earlier analysis instructions</summary>{detail.instructionsHistory!.slice(0,-1).map((revision,index) => <section key={index}><strong>Version {revision.version} · {new Date(revision.createdAt).toLocaleString()}</strong><p className="preserved-instructions">{revision.instructions || 'No additional instructions.'}</p></section>)}</details>}{detail.status === 'ready' && <button type="button" className="text-button" disabled={busy || disabled} onClick={() => setRevising(value => !value)}><RotateCcw size={14}/>{revising ? 'Keep current draft' : 'Revise instructions and reanalyze'}</button>}</div></details>
        {(revising || ['failed','cancelled'].includes(detail.status)) && <section className="import-retry-instructions"><label>Instructions for the next analysis<textarea aria-label="Retry import instructions" value={retryInstructions} onChange={event => setRetryInstructions(event.target.value)} rows={4} maxLength={8000} disabled={busy || disabled}/><span className="field-hint">Your original document stays unchanged. Revised instructions are saved as a new version.</span></label>{revising && detail.status === 'ready' && <><p className="field-hint">Reanalysis cancels this unapplied draft and prepares a new review. It does not modify research you have already saved.</p><button type="button" className="button secondary" disabled={busy || disabled || !provider.configured} onClick={() => void mutate('reanalyze')}>{busy ? <LoaderCircle size={15} className="spin"/> : <RotateCcw size={15}/>}Cancel draft and reanalyze</button></>}</section>}
        {detail.provider === 'demo' && <div className="import-demo-note"><span className="provider-dot demo"/><p>This draft was organized from headings using demo rules. Use a live model for semantic analysis; review the structure and note types before applying.</p></div>}
        {['queued','analyzing'].includes(detail.status) && <section className="import-progress-card" aria-live="polite"><div className="import-progress-icon"><Sparkles size={26}/></div><h3>{detail.status === 'queued' ? 'Your document is in the queue.' : 'Connecting the threads in your research.'}</h3><p>Identifying topics, preserving decisions and open questions, and preparing a draft structure for you to review.</p><div className="import-progress-track" role="progressbar" aria-valuemin={0} aria-valuemax={Math.max(1,detail.totalSteps)} aria-valuenow={detail.completedSteps} aria-label="Import analysis progress"><div style={{width:`${detail.totalSteps > 0 ? Math.max(4,Math.min(100,detail.completedSteps/detail.totalSteps*100)) : 4}%`}}/></div><span>{detail.totalSteps > 0 ? `${detail.completedSteps} of ${detail.totalSteps} analysis steps complete` : 'Preparing document'}</span><p className="import-progress-saved"><ShieldCheck size={12}/>You can leave this view. The import will stay in your history.</p><button className="button small subtle-button" disabled={busy || disabled} onClick={() => void mutate('cancel')}><Square size={11}/>Cancel analysis</button></section>}
        {['failed','cancelled'].includes(detail.status) && <section className="import-stopped"><span className={`import-document-icon ${detail.status}`}><ImportStatusIcon status={detail.status}/></span><h3>{detail.status === 'failed' ? 'The import needs another look.' : 'This import was cancelled.'}</h3><p>{detail.error || 'Your original document is preserved. You can retry the analysis when you’re ready.'}</p><div><button className="button secondary" onClick={() => source()}><FileText size={14}/>View original</button><button className="button primary" disabled={busy || disabled || !provider.configured} onClick={() => void mutate('retry')}>{busy ? <LoaderCircle size={14} className="spin"/> : <RotateCcw size={14}/>}Retry analysis</button></div></section>}
        {detail.plan && ['ready','applied'].includes(detail.status) && <>
          {detail.status === 'applied' && <section className="import-applied-banner"><CheckCircle2 size={22}/><div><h3>Your research is connected.</h3><p>Imported notes are attached to the selected topics. Follow-up questions wait in your review queue.</p><div>{detail.appliedNodeIds.map(id => <button className="button small primary-soft" key={id} onClick={() => onSelectNode(id)}><GitBranch size={12}/>{nodes.find(node => node.id === id)?.title || 'Open topic'}<ArrowUpRight size={11}/></button>)}</div><div className="import-next-actions"><button className="text-button" onClick={onReviewQueue}><Inbox size={14}/>Review follow-up questions<ArrowRight size={14}/></button><button className="button secondary small" disabled={disabled || !provider.configured} onClick={() => onResume(detail.targetNodeId)}><Sparkles size={14}/>Resume research</button></div></div></section>}
          {detail.status === 'applied' && <div className="import-analysis-archive"><FileText size={13}/><p><strong>Original analysis, kept for reference.</strong> The draft below includes every analyzed topic, including any you skipped. The topics added to your research are linked above.</p></div>}
          {detail.plan.summary && <div className="import-plan-summary markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{detail.plan.summary}</ReactMarkdown></div>}
          {detail.plan.resumeBrief && <section className="import-resume"><button className="import-resume-heading" aria-expanded={showResume} onClick={() => setShowResume(!showResume)}><span><Sparkles size={15}/><strong>{detail.status === 'applied' ? 'Original analysis brief' : 'Where the research stands'}</strong><small>RESUME BRIEF</small></span>{showResume ? <ChevronDown size={14}/> : <ChevronRight size={14}/>}</button>{showResume && <div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{detail.plan.resumeBrief}</ReactMarkdown></div>}</section>}
          {detail.plan.warnings.length > 0 && <div className="import-plan-warnings"><span>Review notes</span><ul>{detail.plan.warnings.map((warning,index) => <li key={index}>{warning}</li>)}</ul></div>}
          <div className="import-tree-heading"><div><h3>{detail.status === 'ready' ? 'Proposed research tree' : 'Analyzed research structure'}</h3><p>{detail.status === 'ready' ? 'The structure is ready. Keep it as is, or adjust only what you need.' : 'Your original analysis is preserved alongside the applied topics.'}</p></div><span className="outline-pill">{detail.status === 'ready' ? `${included.length} of ${planNodes.length} selected` : `${planNodes.length} topics analyzed`}</span></div>
          <div className="import-trust-note"><ShieldCheck size={13}/><p>Imported claims are unverified notes. Links in the document are source pointers, not independently retrieved evidence.</p></div>
          <div className="import-review-tree">
            {orderedPlanNodes.map(node => {
              const choice = choices[node.key] || {key:node.key,included:true,title:node.title,existingNodeId:node.existingNodeId,category:node.category||'investigation'};
              const depth = nodeDepth(planNodes,node.key);
              const parentExcluded = !!node.parentKey && !choices[node.parentKey]?.included;
              const open = openNode === node.key;
              const readOnly = detail.status !== 'ready' || disabled;
              return <article key={node.key} className={`import-review-node ${choice.included || readOnly ? '' : 'excluded'} ${open ? 'open' : ''}`} style={{'--branch-depth':Math.min(depth,4)} as React.CSSProperties}>
                <div className="import-review-node-heading">{!readOnly && <input type="checkbox" checked={choice.included} disabled={busy || parentExcluded} aria-label={`Include ${node.title}`} onChange={event => toggleNode(node.key,event.target.checked)}/>}<button className="import-node-expand" aria-expanded={open} aria-label={`${open ? 'Collapse' : 'Review'} ${node.title}`} onClick={() => setOpenNode(open ? null : node.key)}>{open ? <ChevronDown size={13}/> : <ChevronRight size={13}/>}<span className="import-node-heading-icon">{choice.existingNodeId ? <Link2 size={14}/> : <GitBranch size={14}/>}</span><span><strong>{choice.title || node.title}</strong><small>{choice.existingNodeId ? 'Attach to existing topic' : categoryLabels[choice.category || 'investigation']} · {node.notes.length} notes{node.followUps.length ? ` · ${node.followUps.length} follow-ups` : ''}</small></span></button><span className="import-node-type">{choice.existingNodeId ? 'EXISTING' : 'NEW'}</span></div>
                {open && <div className="import-node-detail">
                  {!readOnly && <div className="import-node-fields"><label>Topic title<input value={choice.title} maxLength={160} disabled={!choice.included || busy} onChange={event => updateChoices(old => ({...old,[node.key]:{...choice,title:event.target.value}}))} aria-label={`Title for ${node.title}`}/></label><label>Category<select aria-label={`Category for ${node.title}`} value={choice.existingNodeId ? existingOptions.find(existing=>existing.id===choice.existingNodeId)?.category || 'investigation' : choice.category || 'investigation'} disabled={!choice.included || busy || !!choice.existingNodeId} onChange={event => updateChoices(old=>({...old,[node.key]:{...choice,category:event.target.value as NodeCategory}}))}>{Object.entries(categoryLabels).filter(([value])=>value!=='topic').map(([value,label])=><option value={value} key={value}>{label}</option>)}</select></label><label>Place this research<select value={choice.existingNodeId || ''} disabled={!choice.included || busy} onChange={event => updateChoices(old => ({...old,[node.key]:{...choice,existingNodeId:event.target.value || null}}))} aria-label={`Destination for ${node.title}`}><option value="">Create a new topic in this branch</option>{existingOptions.map(existing => <option value={existing.id} key={existing.id}>{nodePath(nodes,existing.id).filter(item => existingOptions.some(candidate => candidate.id === item.id)).map(item => item.title).join(' / ')}</option>)}</select></label>{choice.existingNodeId && <p className="field-hint import-existing-hint">Adds notes to this topic. Its current title, category, parent, and existing research stay intact.</p>}</div>}
                  {node.question && <p className="import-node-question">{node.question}</p>}{node.summary && <div className="import-node-summary markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{node.summary}</ReactMarkdown></div>}
                  <div className="import-notes">{node.notes.map((note,index) => <section className={`import-note ${note.kind}`} key={index}><div><span className="import-note-kind">{importKindLabel(note.kind)}</span><button className="import-line-link" onClick={() => source(note.startLine,note.endLine)}><FileText size={10}/>Lines {note.startLine}{note.endLine !== note.startLine ? `–${note.endLine}` : ''}</button></div><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{note.text}</ReactMarkdown></div>{note.sourceUrls.length > 0 && <div className="import-note-pointers"><span>Unverified source pointers</span>{note.sourceUrls.map((url,i) => safeUrl(url) ? <a key={i} href={safeUrl(url)} target="_blank" rel="noopener noreferrer"><Link2 size={10}/>{(()=>{try{return new URL(url).hostname.replace(/^www\./,'');}catch{return 'Source link';}})()}<ArrowUpRight size={10}/></a> : null)}</div>}</section>)}</div>
                  {node.followUps.length > 0 && <section className="import-followups"><h4><Inbox size={14}/>Questions for your approval</h4><p>Applying this import sends these questions to your review queue. Research begins only after you approve it.</p>{node.followUps.map((follow,index) => <div className="import-followup" key={index}><span className="followup-origin">{follow.origin==='inferred'?'Analyst suggestion · inferred':'Open question from source'}</span><strong>{follow.title}</strong><p>{follow.question}</p>{follow.rationale && <small>{follow.rationale}</small>}<button className="import-line-link" onClick={() => source(follow.startLine,follow.endLine)}><FileText size={10}/>Lines {follow.startLine}{follow.endLine !== follow.startLine ? `–${follow.endLine}` : ''}</button></div>)}</section>}
                </div>}
              </article>;
            })}
          </div>
          {detail.status === 'ready' && <footer className="import-apply-bar"><div><strong>{included.length} {included.length === 1 ? 'topic' : 'topics'} · {selectedNotes} notes</strong><span>{selectedFollowUps} follow-up {selectedFollowUps === 1 ? 'question' : 'questions'} will wait for approval.</span>{duplicates.length > 0 && <small>Branches assigned to the same existing topic will combine their notes there. Existing topics keep their current place in the tree.</small>}{included.length === 0 && <small>Select at least one topic to apply this import.</small>}</div><div><button className="button small subtle-button" disabled={busy || disabled} onClick={() => void mutate('cancel')}>Cancel import</button><button className="button primary" disabled={busy || disabled || included.length === 0 || invalidChoice} onClick={() => void mutate('apply')}>{busy ? <LoaderCircle size={14} className="spin"/> : <Check size={14}/>}Apply selected branches</button></div></footer>}
        </>}
      </>}
    </>}
  </div>;
}
