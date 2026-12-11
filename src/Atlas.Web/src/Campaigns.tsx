import { useCallback, useEffect, useRef, useState } from 'react';
import { ArrowUpRight, BookOpen, Check, CheckCircle2, ChevronDown, Clock3, FlaskConical, Inbox, Link2, LoaderCircle, MessageSquare, Pause, Play, RotateCcw, ShieldCheck, Square, Target, X } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { Modal } from './Dialogs';
import { errorMessage, nodeScope, serverDate } from './api';
import { WaitingAge } from './Conversations';
import { ResearchResults } from './ResearchActivity';
import { campaignLabels, campaignsApi } from './campaignsApi';
import type { CampaignDetail, CampaignScope, CampaignTask, ResearchCampaign } from './campaignsApi';
import type { Conversation } from './conversationsApi';
import type { ResearchNode, Source } from './types';
import type { SourceSelection } from './ImportResearch';
import { MAX_MESSAGE_CHARACTERS } from './contextApi';
import { CampaignAccounting, PendingEvidenceNotice } from './CampaignAccounting';
import { CampaignBriefBasis, CampaignDirection, CampaignLifecycleDetails } from './CampaignLifecycle';

export function useCampaigns(workspaceId: string | null, conversationId: string | null) {
  const [items, setItems] = useState<ResearchCampaign[]>([]), [linked, setLinked] = useState<ResearchCampaign[]>([]), [error, setError] = useState('');
  const [selectedId, setSelectedId] = useState<string | null>(null), [detail, setDetail] = useState<CampaignDetail | null>(null), [chatDetail, setChatDetail] = useState<CampaignDetail|null>(null), [ready,setReady] = useState(false);
  const controller = useRef<AbortController | null>(null), sequence = useRef(0), currentConversation = useRef(conversationId), selected = useRef(selectedId);
  currentConversation.current = conversationId; selected.current = selectedId;
  const refresh = useCallback(async () => {
    if (!workspaceId) return;
    const signal = controller.current?.signal, serial = ++sequence.current, requestedConversation = conversationId;
    try {
      const [all, attached] = await Promise.all([campaignsApi.list(undefined,signal), conversationId ? campaignsApi.list(conversationId,signal) : Promise.resolve([])]);
      if (signal?.aborted || serial !== sequence.current || requestedConversation !== currentConversation.current) return;
      setItems(all); setLinked(attached); setError('');
      const chatId = attached.find(item => !['concluded','cancelled'].includes(item.status))?.id || attached[0]?.id;
      const id = selected.current || chatId;
      const [inspected, active] = await Promise.all([id && all.some(item=>item.id===id) ? campaignsApi.detail(id,signal) : Promise.resolve(null), chatId && chatId !== id ? campaignsApi.detail(chatId,signal) : Promise.resolve(null)]);
      if (!signal?.aborted && serial === sequence.current && requestedConversation === currentConversation.current) { setDetail(inspected); setChatDetail(chatId === id ? inspected : active); setReady(true); }
    } catch (reason) { if (!signal?.aborted && serial === sequence.current) { setError(errorMessage(reason)); setReady(true); } }
  }, [workspaceId,conversationId]);
  useEffect(() => {
    setLinked([]); setDetail(null); setChatDetail(null); setReady(false); selected.current = null; setSelectedId(null);
    const abort = new AbortController(); controller.current = abort; let active = false;
    const visibleRefresh = async () => { if (document.hidden || active) return; active = true; await refresh(); active = false; };
    void refresh(); const timer = setInterval(() => void visibleRefresh(),3000); document.addEventListener('visibilitychange',visibleRefresh);
    return () => { abort.abort(); clearInterval(timer); document.removeEventListener('visibilitychange',visibleRefresh); };
  },[refresh]);
  function accept(result: CampaignDetail) { ++sequence.current; setDetail(result); setSelectedId(result.campaign.id); selected.current = result.campaign.id; setItems(old => [result.campaign,...old.filter(item => item.id !== result.campaign.id)]); void refresh(); }
  async function open(id: string) { const requested = currentConversation.current; selected.current = id; setSelectedId(id); setDetail(null); try { const result = await campaignsApi.detail(id,controller.current?.signal); if (requested === currentConversation.current && selected.current === id && !controller.current?.signal.aborted) setDetail(result); } catch (reason) { if (!controller.current?.signal.aborted) setError(errorMessage(reason)); } }
  return {items,linked,detail:chatDetail,inspected:detail,selectedId,ready,error,refresh,open,accept};
}

export function CampaignCard({detail,nodes,compact=false,readOnly,onScope,onControl,onChanged,onDiscuss,onSelect,onSource,onInspectSource}:{detail:CampaignDetail;nodes:ResearchNode[];compact?:boolean;readOnly:boolean;onScope:(scope:CampaignScope)=>void;onControl:(action:'pause'|'resume'|'cancel'|'redirect')=>void;onChanged:(detail:CampaignDetail)=>void;onDiscuss:(conversation:Conversation)=>void;onSelect:(nodeId:string,evidence?:boolean)=>void;onSource:(selection:SourceSelection)=>void;onInspectSource:(source:Source)=>void}) {
  const {campaign,scopes,tasks,events}=detail;
  const stopped=['concluded','needsExperiment','noProgress','cancelled'].includes(campaign.status);
  const pending=scopes.filter(scope=>scope.objectiveVersion===campaign.version&&scope.status==='pending'&&!stopped);
  const currentScopes=scopes.filter(scope=>scope.objectiveVersion===campaign.version);
  const working=['queued','running','awaitingApproval'].includes(campaign.status);
  const resumable=['paused','failed','budgetExhausted','needsExperiment','noProgress'].includes(campaign.status);
  const retryAllowed=!working&&!['cancelled','concluded'].includes(campaign.status)&&!tasks.some(task=>task.status==='running');
  const activeRetry=detail.retries?.find(retry=>!retry.completedAt);
  const sources=nodes.flatMap(node=>node.sources);
  const [expanded,setExpanded]=useState(!compact), [decisionBusy,setDecisionBusy]=useState(''), [decisionError,setDecisionError]=useState('');
  async function decide(scope: CampaignScope, decision: 'approve'|'reject'|'defer') {
    setDecisionBusy(scope.id);setDecisionError('');
    try { onChanged(await campaignsApi.decide(campaign.id, scope.id, decision)); }
    catch(reason) { setDecisionError(errorMessage(reason)); }
    finally { setDecisionBusy(''); }
  }
  async function discuss(scope: CampaignScope) {
    setDecisionBusy(scope.id);setDecisionError('');
    try { onDiscuss(await campaignsApi.discuss(campaign.id, scope.id)); }
    catch(reason) { setDecisionError(errorMessage(reason)); }
    finally { setDecisionBusy(''); }
  }
  async function retry(task: CampaignTask) {
    setDecisionBusy(task.id);setDecisionError('');
    try { onChanged(await campaignsApi.retry(campaign, task)); }
    catch(reason) { setDecisionError(errorMessage(reason)); }
    finally { setDecisionBusy(''); }
  }
  async function stopRetry() {
    if(!activeRetry)return;
    setDecisionBusy(activeRetry.id);setDecisionError('');
    try { onChanged(await campaignsApi.stopRetry(campaign, activeRetry.id)); }
    catch(reason) { setDecisionError(errorMessage(reason)); }
    finally { setDecisionBusy(''); }
  }
  useEffect(()=>{if(!compact)setExpanded(true);},[compact]);
  return <section className={`campaign-card ${compact?'compact-campaign':''}`} aria-label="Research activity" data-campaign-id={campaign.id}>
    <div className="campaign-heading"><span className={`campaign-status ${campaign.status}`}>{['queued','running'].includes(campaign.status)?<LoaderCircle size={16} className="spin"/>:campaign.status==='concluded'?<CheckCircle2 size={16}/>:campaign.status==='needsExperiment'?<FlaskConical size={16}/>:<Target size={16}/>}<strong>{campaignLabels[campaign.status]}</strong></span><time dateTime={campaign.updatedAt} title={serverDate(campaign.updatedAt).toLocaleString()}>{serverDate(campaign.updatedAt).toLocaleTimeString([],{hour:'numeric',minute:'2-digit'})}</time></div>
    {campaign.objective.length > 700 ? <details className="campaign-full-objective"><summary><strong>{campaign.objective.slice(0, 240)}…</strong><span>Read full objective · {campaign.objective.length.toLocaleString()} characters</span><ChevronDown size={15}/></summary><p>{campaign.objective}</p></details> : <h3 className="campaign-objective">{campaign.objective}</h3>}
    <CampaignDirection detail={detail}/>
    {campaign.summary&&<div className="campaign-summary markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{campaign.summary}</ReactMarkdown></div>}
    {campaign.conclusion&&<section className="campaign-conclusion"><h4>{campaign.status==='needsExperiment'?'What the evidence can establish':'Conclusion'}</h4><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{campaign.conclusion}</ReactMarkdown></div></section>}
    {campaign.status==='needsExperiment'&&!detail.evidenceReceipts?.some(receipt=>receipt.status==='accepted')&&<div className="campaign-next-step"><FlaskConical size={20}/><p>Further progress needs an experiment or external measurement. Add your observations to the relevant topic in the map, then resume research to assess what they mean.</p></div>}
    <PendingEvidenceNotice detail={detail}/>
    {campaign.error&&<div className="inline-error" role="alert">{campaign.error}</div>}
    {activeRetry&&<section className="campaign-focused-retry" aria-label="Focused investigation retry">
      <p className="field-hint" role="status">This campaign is restricted to one investigation and its assessment. Other investigations remain stopped.</p>
      {retryAllowed&&activeRetry.objectiveVersion===campaign.version&&<>
        <p className="field-hint">Ending the focused retry keeps this campaign paused. You can then choose ordinary continuation using the saved evidence.</p>
        <button className="button secondary small" disabled={readOnly||!!decisionBusy} onClick={()=>void stopRetry()}>{decisionBusy===activeRetry.id?<LoaderCircle size={14} className="spin"/>:<Square size={14}/>}End focused retry</button>
      </>}
    </section>}
    {pending.length>0&&<div className="campaign-approval-list"><div className="campaign-section-label"><Inbox size={15}/><strong>{pending.length} {pending.length===1?'area needs':'areas need'} approval</strong></div>{pending.map(scope=><article key={scope.id} className="inline-research-approval"><button className="approval-title text-button" onClick={()=>onScope(scope)}><strong>{scope.title}</strong><ArrowUpRight size={14}/></button><p>{scope.expectedOutcome||scope.question}</p><WaitingAge proposal={{status:'pending',createdAt:scope.createdAt}}/><div className="inline-approval-actions"><button className="button primary small" disabled={readOnly||!!decisionBusy} onClick={()=>void decide(scope,'approve')}><Check size={14}/>Approve</button><button className="button secondary small" disabled={readOnly||!!decisionBusy} onClick={()=>void discuss(scope)}><MessageSquare size={14}/>Discuss</button><button className="text-button" disabled={readOnly||!!decisionBusy} onClick={()=>void decide(scope,'defer')}>Later</button><button className="text-button" disabled={readOnly||!!decisionBusy} onClick={()=>void decide(scope,'reject')}>Reject</button><button className="text-button" onClick={()=>onScope(scope)}>Why this area?</button></div></article>)}</div>}
    {decisionError&&<div className="inline-error" role="alert">{decisionError}</div>}
    {['queued','running'].includes(campaign.status) ? <p className="field-hint campaign-provider-selection">Current execution: <strong>{campaign.model}</strong> ({campaign.provider}). Earlier calls retain their recorded models.</p> : (resumable || retryAllowed) && detail.providerSelection && <p className="field-hint campaign-provider-selection">{detail.providerSelection.configured ? <>Resume and retry use <strong>{detail.providerSelection.currentModel}</strong> ({detail.providerSelection.currentProvider}), the currently selected provider.{detail.providerSelection.selectionChanged && <> The previous execution selected {campaign.model} ({campaign.provider}); its call records stay unchanged.</>}</> : <>Connect an AI provider in Settings before resuming research.</>}</p>}
    <div className="campaign-controls">{working&&<button className="button secondary small" disabled={readOnly||!!decisionBusy} onClick={()=>onControl('pause')}><Pause size={14}/>Pause</button>}{resumable&&<button className="button primary small" disabled={readOnly||!!decisionBusy} onClick={()=>onControl('resume')}><Play size={14}/>Resume research</button>}<button className="button subtle-button small" disabled={readOnly||!!decisionBusy} onClick={()=>onControl('redirect')}><RotateCcw size={14}/>Change direction</button>{!['cancelled','concluded'].includes(campaign.status)&&<button className="button subtle-button small" disabled={readOnly||!!decisionBusy} onClick={()=>onControl('cancel')}><Square size={13}/>Stop research</button>}</div>
    {compact&&<button className="campaign-expand text-button" aria-expanded={expanded} onClick={()=>setExpanded(value=>!value)}>{expanded?'Hide research details':'Show what Atlas did'}<ChevronDown size={15}/></button>}
    {expanded&&<div className="campaign-expanded">
      <CampaignBriefBasis detail={detail} onSelect={onSelect}/>
      {campaign.prototypeBrief&&<section className="campaign-prototype"><h4>Prototype or experiment brief</h4><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{campaign.prototypeBrief}</ReactMarkdown></div></section>}
      <CampaignLifecycleDetails detail={detail} readOnly={readOnly} onChanged={onChanged} onSelect={onSelect}/>
      {!!campaign.openQuestions.length&&<section><h4>Remaining questions</h4><ul className="campaign-open-questions">{campaign.openQuestions.map((question,index)=><li key={index}>{question}</li>)}</ul></section>}
      {!!campaign.citedSourceIds.length&&<div className="campaign-citations">{campaign.citedSourceIds.map(id=>{const source=sources.find(item=>item.id===id);return source&&<button className="reference-chip" key={id} onClick={()=>onInspectSource(source)}><BookOpen size={14}/>{source.title}</button>;})}</div>}
      {currentScopes.some(scope=>scope.status!=='pending'||stopped)&&<section><h4>Research areas</h4><div className="campaign-scope-list">{currentScopes.filter(scope=>scope.status!=='pending'||stopped).map(scope=><button key={scope.id} onClick={()=>onScope(scope)}><span>{scope.title}</span><span className="outline-pill">{scope.status==='deferred'?'Saved for later':scope.status==='approved'?'Approved':scope.status}</span><ArrowUpRight size={14}/></button>)}</div></section>}
      {!!tasks.length&&<section><h4>Investigations</h4><div className="campaign-tasks">{tasks.map(task=>{
        const previousAttempts=detail.retries?.filter(retry=>retry.taskId===task.id)||[];
        const canRetry=retryAllowed&&task.objectiveVersion===campaign.version
          &&(task.status==='failed'||task.status==='cancelled'&&task.startedAt!==null)
          &&currentScopes.some(scope=>scope.id===task.scopeId&&scope.status==='approved'&&scope.nodeId===task.nodeId);
        return <details key={task.id} className="campaign-task" data-task-id={task.id}>
          <summary><span className={`task-state ${task.status}`}>{task.status==='running'?<LoaderCircle size={15} className="spin"/>:task.status==='completed'?<CheckCircle2 size={15}/>:<Clock3 size={15}/>}</span><span><strong>{task.question}</strong><small>{task.status}{task.objectiveVersion!==campaign.version?' · earlier objective':''}{activeRetry?.taskId===task.id?' · selected retry':''}</small></span><ChevronDown size={15}/></summary>
          <div className="campaign-task-content">
            {task.summary&&<div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{task.summary}</ReactMarkdown></div>}
            {task.error&&<p className="inline-error">{task.error}</p>}
            <ResearchResults findingIds={task.findingIds} sourceIds={task.sourceIds} nodes={nodes} onSelect={onSelect} onSource={onSource}/>
            {(task.reusedFindingIds?.length||task.reusedSourceIds?.length)>0&&<p className="field-hint">Reused {task.reusedFindingIds.length} existing findings and {task.reusedSourceIds.length} existing sources.</p>}
            {task.contextTruncated&&<p className="field-hint">This investigation used a bounded selection of saved knowledge.</p>}
            {canRetry&&<div className="campaign-task-retry">
              <p className="field-hint">Run this investigation once, then assess its result. This uses the remaining research allowance and leaves other investigations stopped.</p>
              <button className="button secondary small" disabled={readOnly||!!decisionBusy} onClick={()=>void retry(task)}>{decisionBusy===task.id?<LoaderCircle size={14} className="spin"/>:<RotateCcw size={14}/>}Retry this investigation</button>
            </div>}
            {!!previousAttempts.length&&<section className="campaign-previous-attempts" aria-label="Previous investigation attempts"><h5>Previous attempts</h5>
              {previousAttempts.map(attempt=><article key={attempt.id}>
                <p className="field-hint">{attempt.previousStatus} · Before retry requested <time dateTime={attempt.createdAt}>{serverDate(attempt.createdAt).toLocaleString()}</time></p>
                {attempt.previousError&&<p className="inline-error">{attempt.previousError}</p>}
                {attempt.previousSummary&&<div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{attempt.previousSummary}</ReactMarkdown></div>}
                <ResearchResults findingIds={attempt.previousFindingIds} sourceIds={attempt.previousSourceIds} nodes={nodes} onSelect={onSelect} onSource={onSource}/>
                {attempt.followUpProposal&&<p className="field-hint">Proposed follow-up: {attempt.followUpProposal}</p>}
              </article>)}
            </section>}
          </div>
        </details>;
      })}</div></section>}
      <CampaignAccounting detail={detail} onSelect={onSelect}/>
      <details className="campaign-history"><summary>Research history<ChevronDown size={15}/></summary><ol>{events.map(event=><li key={event.id}><time dateTime={event.createdAt} title={serverDate(event.createdAt).toLocaleString()}>{serverDate(event.createdAt).toLocaleTimeString([],{hour:'numeric',minute:'2-digit'})}</time><span>{event.summary}</span></li>)}</ol>{detail.accounting&&detail.accounting.totalEvents>detail.accounting.returnedEvents?<p className="field-hint">Showing {detail.accounting.returnedEvents.toLocaleString()} of {detail.accounting.totalEvents.toLocaleString()} saved events. Usage totals above cover the full history.</p>:events.length>=200&&<p className="field-hint">Showing the latest 200 events. A workspace backup includes the complete saved history.</p>}</details>
      {campaign.contextTruncated&&<p className="field-hint">This research used a selection of saved knowledge. Its conclusion may omit relevant saved material.</p>}
    </div>}
  </section>;
}

export function CampaignScopeDialog({detail,scope,nodes,readOnly,onClose,onChanged,onDiscuss}:{detail:CampaignDetail;scope:CampaignScope;nodes:ResearchNode[];readOnly:boolean;onClose:()=>void;onChanged:(detail:CampaignDetail)=>void;onDiscuss:(conversation:Conversation)=>void}) {
  const [busy,setBusy]=useState(''),[error,setError]=useState('');
  const actionable=['pending','deferred','rejected'].includes(scope.status)&&scope.objectiveVersion===detail.campaign.version&&!['concluded','needsExperiment','noProgress','cancelled'].includes(detail.campaign.status);
  const parent=nodes.find(node=>node.id===scope.nodeId);
  async function decide(decision:'approve'|'reject'|'defer') {setBusy(decision);setError('');try{onChanged(await campaignsApi.decide(detail.campaign.id,scope.id,decision));}catch(reason){setError(errorMessage(reason));}finally{setBusy('');}}
  return <Modal title="Review research area" subtitle={scope.title} onClose={()=>{if(!busy)onClose();}} wide><div className="form-fields campaign-scope-review"><span className="outline-pill">{scope.status==='pending'?'Awaiting approval':scope.status==='deferred'?'Saved for later':scope.status}</span>{scope.status==='pending'&&<WaitingAge proposal={{status:'pending',createdAt:scope.createdAt}}/>}<p className="campaign-scope-description">{scope.description}</p>{scope.objectiveVersion!==detail.campaign.version&&<p className="field-hint">This saved area belongs to an earlier objective (version {scope.objectiveVersion}). Its approval does not authorize work for the current objective.</p>}<section><h3>{scope.objectiveVersion===detail.campaign.version?'Objective this serves':'Current research objective'}</h3><p>{detail.campaign.objective}</p></section><section><h3>What this research should establish</h3><p>{scope.question}</p></section><section><h3>Expected outcome</h3><p>{scope.expectedOutcome}</p></section><section className="scope-boundaries"><h3>What you would authorize</h3><p>{scope.boundaries}</p><p className="field-hint">{scope.createTopic?'Creates a research branch under':'Uses the existing branch'} {parent?.title||'the selected knowledge scope'}. Routine investigations stay inside this area and the direction you have approved.</p></section>{!!scope.taskQuestions.length&&<section><h3>Initial questions</h3><ul>{scope.taskQuestions.map((question,index)=><li key={index}>{question}</li>)}</ul></section>}<button className="button secondary" disabled={!!busy||readOnly} onClick={async()=>{setBusy('discuss');setError('');try{onDiscuss(await campaignsApi.discuss(detail.campaign.id,scope.id));}catch(reason){setError(errorMessage(reason));setBusy('');}}}>{busy==='discuss'?<LoaderCircle size={15} className="spin"/>:<MessageSquare size={15}/>}Discuss before deciding<ArrowUpRight size={14}/></button>{detail.campaign.status==='paused'&&<p className="field-hint">This research is paused. Any approval is saved until you resume it.</p>}{error&&<div className="inline-error" role="alert">{error}</div>}</div><footer className="modal-footer"><button className="button subtle-button" disabled={!!busy} onClick={onClose}>Close</button>{actionable&&<><button className="button subtle-button" disabled={!!busy||readOnly} onClick={()=>void decide('reject')}><X size={15}/>Reject area</button>{scope.status!=='deferred'&&<button className="button secondary" disabled={!!busy||readOnly} onClick={()=>void decide('defer')}>Save for later</button>}<button className="button primary" disabled={!!busy||readOnly} onClick={()=>void decide('approve')}>{busy==='approve'?<LoaderCircle size={15} className="spin"/>:<Check size={15}/>}Approve area</button></>}</footer></Modal>;
}

export function CampaignControlDialog({campaign,action,onClose,onChanged}:{campaign:ResearchCampaign;action:'redirect'|'cancel';onClose:()=>void;onChanged:(detail:CampaignDetail)=>void}) {
  const [objective,setObjective]=useState(campaign.objective),[busy,setBusy]=useState(false),[error,setError]=useState('');
  async function save() {
    if(action==='redirect'&&objective.length>MAX_MESSAGE_CHARACTERS){setError('Your full revised direction is preserved. Keep it within 100,000 characters before saving.');return;}
    setBusy(true);setError('');
    try { onChanged(await campaignsApi.control(campaign,action,action==='redirect'?objective:undefined,'auto'));onClose(); }
    catch(reason){setError(errorMessage(reason));setBusy(false);}
  }
  return <Modal title={action==='redirect'?'Change research direction':'Stop this research'} subtitle="Your completed findings and conversation remain available." onClose={()=>{if(!busy)onClose();}}>
    <form onSubmit={event=>{event.preventDefault();void save();}}><div className="form-fields">{action==='redirect'?<><label>What should Atlas work toward?<textarea aria-label="Revised research objective" data-autofocus value={objective} onChange={event=>setObjective(event.target.value)} rows={6} disabled={busy}/></label><p className="field-hint">Atlas will use existing research, reassess the new direction, and ask before entering new areas.</p></>:<p>Stop the current investigations and return to your conversation. All saved research stays in the map.</p>}{error&&<div className="inline-error" role="alert">{error}</div>}</div><footer className="modal-footer"><button type="button" className="button subtle-button" disabled={busy} onClick={onClose}>Keep current state</button><button className="button primary" disabled={busy||(action==='redirect'&&(!objective.trim()||objective.length>MAX_MESSAGE_CHARACTERS||objective===campaign.objective))}>{busy&&<LoaderCircle size={15} className="spin"/>}{action==='redirect'?'Change direction':'Stop research'}</button></footer></form>
  </Modal>;
}

export function LinkCampaignDialog({items,nodes,scopeNodeIds,linkedIds,onClose,onLink}:{items:ResearchCampaign[];nodes:ResearchNode[];scopeNodeIds:string[];linkedIds:string[];onClose:()=>void;onLink:(campaign:ResearchCampaign)=>Promise<void>}) {
  const allowed=new Set(scopeNodeIds.flatMap(id=>nodeScope(nodes,id)).map(node=>node.id));
  const candidates=items.filter(item=>allowed.has(item.scopeNodeId)&&!linkedIds.includes(item.id));
  const [busy,setBusy]=useState(''),[error,setError]=useState('');
  return <Modal title="Use existing research" subtitle="Follow research already happening in this workspace from this chat." onClose={()=>{if(!busy)onClose();}}><div className="form-fields"><div className="campaign-link-list">{candidates.map(item=><button key={item.id} disabled={!!busy} onClick={async()=>{setBusy(item.id);setError('');try{await onLink(item);onClose();}catch(reason){setError(errorMessage(reason));setBusy('');}}}><span>{busy===item.id?<LoaderCircle size={17} className="spin"/>:<Link2 size={17}/>}</span><div><strong>{item.objective}</strong><small>{campaignLabels[item.status]} · {nodes.find(node=>node.id===item.scopeNodeId)?.title}</small></div><ArrowUpRight size={16}/></button>)}</div>{!candidates.length&&<p className="field-hint">No other research is available within this chat’s selected knowledge scope. Expand the conversation scope to use research from another branch.</p>}<div className="note-card"><ShieldCheck size={18}/><p>Following existing research keeps its progress and decisions visible here.</p></div>{error&&<div className="inline-error" role="alert">{error}</div>}</div><footer className="modal-footer"><button className="button secondary" onClick={onClose} disabled={!!busy}>Done</button></footer></Modal>;
}
