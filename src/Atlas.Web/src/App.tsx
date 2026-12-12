import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { CSSProperties } from 'react';
import { Archive, ArrowLeft, ArrowRight, ArrowUpRight, BookOpen, CheckCircle2, ChevronDown, ChevronRight, CircleHelp, FileText, FileUp, GitBranch, Inbox, List, LoaderCircle, Menu, MessageSquare, MoreHorizontal, Network, PanelLeftClose, PanelLeftOpen, Play, Plus, RotateCcw, Search, Settings2, Sparkles, Workflow, X } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { activateWorkspace, api, errorMessage, nodePath, nodeScope, safeUrl, workspaceHeaders } from './api';
import type { AppState, Proposal, Source, Workspace } from './types';
import Graph, { categoryLabels, ResearchList } from './Graph';
import ChatPane from './ChatPane';
import SpecialistHome from './SpecialistHome';
import { AtlasMark, CreateTopic, EditTopic, Modal, Setup } from './Dialogs';
import ImportsView, { importKindLabel } from './ImportsView';
import { ImportResearchDialog, ImportSourceViewer } from './ImportResearch';
import type { SourceSelection } from './ImportResearch';
import { WorkspacesDialog, workspacesApi } from './Workspaces';
import { AddNoteDialog, ConnectKnowledgeDialog, knowledgeApi, ManageResearchView, NodeActionsDialog, noteKinds } from './KnowledgeTools';
import KnowledgeConnections from './KnowledgeConnections';
import OrganizationView from './OrganizationView';
import { RestoreBackupDialog } from './RestoreBackup';
import { ChatDivider, useWorkspaceLayout } from './WorkspaceLayout';
import { GlobalSettings } from './GlobalSettings';
import type { SettingsTab } from './GlobalSettings';
import { WorkspaceInstructions } from './WorkspaceInstructions';
import { ReviewInbox } from './ReviewInbox';
import { integrationsApi } from './integrationsApi';
import { ConversationList, ConversationSettingsDialog, useConversations } from './Conversations';
import { ProposalInspector, SourceInspector } from './ProposalInspector';
import { conversationsApi } from './conversationsApi';
import type { Conversation } from './conversationsApi';
import { CampaignCard, CampaignControlDialog, CampaignScopeDialog, LinkCampaignDialog, useCampaigns } from './Campaigns';
import { campaignsApi } from './campaignsApi';
import type { CampaignDetail, ResearchCampaign } from './campaignsApi';
import { KnowledgeInspector, KnowledgeSearchDialog } from './KnowledgeInspector';
import type { KnowledgeSelection } from './KnowledgeInspector';
import { ResearchSummary } from './ResearchSummary';

type View = 'map' | 'evidence' | 'imports' | 'organization' | 'manage';
export default function App() {
  const [workspaces,setWorkspaces]=useState<Workspace[]>([]);
  const [activeId,setActiveId]=useState<string|null>(null);
  const [ready,setReady]=useState(false),[error,setError]=useState(''),[manage,setManage]=useState(false);
  const current=useRef<string|null>(null), workspaceRequest=useRef(0);
  const switchWorkspace=useCallback((id:string|null)=>{current.current=id;activateWorkspace(id);setActiveId(id);try{localStorage.removeItem('atlas.workspace');}catch{/* browser storage is optional */}},[]);
  const selectWorkspace=useCallback((id:string)=>{current.current=id;activateWorkspace(id);setActiveId(id);try{localStorage.setItem('atlas.workspace',id);}catch{/* optional */}},[]);
  const reloadWorkspaces=useCallback(async(preferredId?:string)=>{
    const serial=++workspaceRequest.current;
    try{const list=await workspacesApi.list();if(serial!==workspaceRequest.current)return;setWorkspaces(list);setError('');let saved:string|null=null;try{saved=localStorage.getItem('atlas.workspace');}catch{/* optional */}
      const preferred=preferredId||current.current||saved;
      const selected=list.find(item=>item.id===preferred&&!item.archivedAt)||list.find(item=>!item.archivedAt)||list.find(item=>item.id===preferred)||list[0];
      if(selected)selectWorkspace(selected.id);else switchWorkspace(null);
      setReady(true);
    }catch(e){if(serial===workspaceRequest.current){setError(errorMessage(e));setReady(true);}}
  },[selectWorkspace,switchWorkspace]);
  useEffect(()=>{void reloadWorkspaces();return()=>activateWorkspace(null);},[reloadWorkspaces]);
  if(!ready||error&&!workspaces.length)return <div className="boot-screen"><AtlasMark/><h1>Atlas</h1>{error?<><p>{error}</p><button className="button primary" onClick={()=>void reloadWorkspaces()}>Try again</button></>:<><LoaderCircle size={22} className="spin"/><p>Opening your workspaces…</p></>}</div>;
  if (window.location.pathname !== '/research') return <SpecialistHome workspaces={workspaces.filter(w => !w.archivedAt)} activeId={activeId}/>;
  return <><WorkspaceApp key={activeId||'first-workspace'} workspaceId={activeId} onWorkspaces={()=>setManage(true)} onWorkspaceChanged={reloadWorkspaces}/>{manage&&<WorkspacesDialog workspaces={workspaces} activeId={activeId} onClose={()=>setManage(false)} onSelect={selectWorkspace} onChanged={reloadWorkspaces}/>}</>;
}

function WorkspaceApp({workspaceId,onWorkspaces,onWorkspaceChanged}:{workspaceId:string|null;onWorkspaces:()=>void;onWorkspaceChanged:(preferredId?:string)=>Promise<void>}) {
  const [data, setData] = useState<AppState | null>(null);
  const [selectedId, setSelectedId] = useState(() => { try { return localStorage.getItem(`atlas.selectedNode.${workspaceId||'default'}`) || localStorage.getItem('atlas.selectedNode') || ''; } catch { return ''; } });
  const [view, setKnowledgeView] = useState<View>('map');
  const [primaryView, setPrimaryView] = useState<'chat'|'knowledge'>(() => { try { return localStorage.getItem(`atlas.primaryView.${workspaceId}`) === 'knowledge' ? 'knowledge' : 'chat'; } catch { return 'chat'; } });
  const [mapHistory, setMapHistory] = useState<{ids:string[];index:number}>({ids:[],index:-1});
  const [composePrefill, setComposePrefill] = useState('');
  const [reviewOpen,setReviewOpen]=useState(false);
  useEffect(() => { if (workspaceId) { try { localStorage.setItem(`atlas.primaryView.${workspaceId}`, primaryView); } catch { /* Storage is optional. */ } } }, [workspaceId, primaryView]);
  const conversations = useConversations(workspaceId);
  const campaigns = useCampaigns(workspaceId, conversations.selected?.id || null);
  const [campaignScopeInspection, setCampaignScopeInspection] = useState<{detail:CampaignDetail;scopeId:string}|null>(null);
  const [campaignControl, setCampaignControl] = useState<{campaign:ResearchCampaign;action:'redirect'|'cancel'}|null>(null);
  const [linkCampaign, setLinkCampaign] = useState(false);
  const [messagesVersion, setMessagesVersion] = useState(0);
  const [inspectedProposalId, setInspectedProposalId] = useState<string | null>(null);
  const [inspectedSource, setInspectedSource] = useState<Source | null>(null);
  const [knowledgeSearch, setKnowledgeSearch] = useState(false);
  const [knowledgeInspection, setKnowledgeInspection] = useState<KnowledgeSelection | null>(null);
  function setView(next: View) { setKnowledgeView(next); setPrimaryView('knowledge'); if(primaryView!=='knowledge')setChatOpen(false); }
  const [listView, setListView] = useState(false);
  const [dialog, setDialog] = useState<'new' | 'settings' | 'edit' | 'help' | 'import' | 'restore' | 'note' | 'connect' | 'instructions' | 'conversation' | null>(null);
  const [actionBusy, setActionBusy] = useState<string | null>(null);
  const [connectionError, setConnectionError] = useState('');
  const [notice, setNotice] = useState<{message:string;error:boolean} | null>(null);
  const [sidebarOpen, setSidebarOpen] = useState(false);
  const [chatOpen, setChatOpen] = useState(false);
  const [detailsOpen, setDetailsOpen] = useState(false);
  const [agentPending, setAgentPending] = useState(0);
  const [settingsTarget, setSettingsTarget] = useState<SettingsTab>('research');
  const [agentRequestsInitially, setAgentRequestsInitially] = useState(false);
  const layout = useWorkspaceLayout();
  const [focusedImportId, setFocusedImportId] = useState<string | null>(null);
  const [conversationJump, setConversationJump] = useState<{nodeId:string;messageId:string|null}|null>(null);
  const [originalSource, setOriginalSource] = useState<SourceSelection | null>(null);
  const [actionNodeId,setActionNodeId]=useState<string|null>(null);
  const sequence = useRef(0);
  const mounted = useRef(true);
  const refresh = useCallback(async (signal?: AbortSignal) => {
    const serial = ++sequence.current;
    try { const state = await api.state(signal, workspaceId); if (!mounted.current || signal?.aborted || serial !== sequence.current) return; setData(state); setConnectionError(''); }
    catch (error) { if (!signal?.aborted && mounted.current && serial === sequence.current) setConnectionError(errorMessage(error)); }
  }, [workspaceId]);
  useEffect(() => {
    mounted.current = true;
    const controller = new AbortController(); let active = false;
    void refresh(controller.signal);
    const interval = setInterval(async () => { if (active || document.hidden) return; active = true; await refresh(controller.signal); active = false; }, 3000);
    const onVisibility = () => { if (!document.hidden) void refresh(controller.signal); };
    document.addEventListener('visibilitychange', onVisibility);
    return () => { mounted.current = false; controller.abort(); clearInterval(interval); document.removeEventListener('visibilitychange', onVisibility); };
  }, [refresh]);
  useEffect(() => {
    if (!workspaceId) return;
    const controller = new AbortController(); let active = false;
    const refreshAgentAttention = async () => { if (active || document.hidden) return; active = true; try { const requests = await integrationsApi.submissions(controller.signal); if (!controller.signal.aborted) setAgentPending(requests.filter(item => item.kind !== 'investigation' && item.status === 'pendingReview').length); } catch { /* Model research remains usable if optional agent connections are unavailable. */ } finally { active = false; } };
    void refreshAgentAttention(); const timer = setInterval(() => void refreshAgentAttention(), 3000);
    document.addEventListener('visibilitychange', refreshAgentAttention);
    return () => { controller.abort(); clearInterval(timer); document.removeEventListener('visibilitychange', refreshAgentAttention); };
  }, [workspaceId]);
  useEffect(() => { if (!notice) return; const timer = setTimeout(() => setNotice(null), 8000); return () => clearTimeout(timer); }, [notice]);
  useEffect(() => {
    const params = new URLSearchParams(window.location.search);
    if (params.has('auth')) { const connected = params.get('auth') === 'connected'; setNotice({ message: connected ? 'ChatGPT connected. Select it in Model connection settings to start using it.' : params.get('detail') || 'Sign-in did not complete. You can try again in Settings.', error: !connected }); setSettingsTarget('model'); setDialog('settings'); params.delete('auth'); params.delete('detail'); window.history.replaceState({}, '', `${window.location.pathname}${params.toString() ? `?${params}` : ''}${window.location.hash}`); }
  }, []);
  const activeNodes = data?.nodes.filter(n=>!n.archivedAt)||[];
  const selected = data?.nodes.find(n => n.id === selectedId) || data?.nodes.find(n => n.id === data.workspace?.rootNodeId);
  const path = useMemo(() => data && selected ? nodePath(data.nodes, selected.id) : [], [data, selected]);
  const scoped = useMemo(() => data && selected ? nodeScope(selected.archivedAt ? data.nodes : activeNodes, selected.id) : [], [data, selected]);
  const scopeIds = useMemo(() => new Set(scoped.map(n => n.id)), [scoped]);
  const pendingAll = data?.proposals.filter(p => p.status === 'pending' && activeNodes.some(n=>n.id===p.parentNodeId)).length || 0;
  const findings = scoped.flatMap(n => n.findings);
  const sources = scoped.flatMap(n => n.sources);
  function select(id: string, nextView?: View) {
    if (id !== selectedId) { setFocusedImportId(null); setMapHistory(old => { const ids = old.index < 0 ? [selected?.id || id] : old.ids.slice(0, old.index + 1); if (ids.at(-1) !== id) ids.push(id); return { ids, index: ids.length - 1 }; }); }
    setSelectedId(id); if (nextView) setView(nextView); setSidebarOpen(false);
    try { localStorage.setItem(`atlas.selectedNode.${workspaceId||'default'}`, id); } catch { /* Browser storage may be disabled. */ }
  }
  function moveMapHistory(direction: number) {
    const index=mapHistory.index+direction, id=mapHistory.ids[index];
    if (!id || !data?.nodes.some(node=>node.id===id)) return;
    setMapHistory(old=>({...old,index}));setSelectedId(id);setFocusedImportId(null);setView('map');
    try { localStorage.setItem(`atlas.selectedNode.${workspaceId||'default'}`, id); } catch { /* Storage optional. */ }
  }
  function openAgentSubmissions() { setSettingsTarget('agents'); setAgentRequestsInitially(true); setDialog('settings'); setSidebarOpen(false); }
  function chooseConversation(item: Conversation) { setComposePrefill('');conversations.choose(item); setConversationJump(null); setPrimaryView('chat'); setChatOpen(true); setSidebarOpen(false); }
  async function openConversation(id: string, messageId?: string | null) {
    let item = conversations.items.find(candidate => candidate.id === id || candidate.legacyNodeId === id);
    if (!item) { try { item = await conversationsApi.read(id); } catch (reason) { toast(errorMessage(reason), true); return; } }
    setComposePrefill('');conversations.choose(item);setConversationJump({nodeId:item.id,messageId:messageId||null});setPrimaryView('chat');setChatOpen(true);setSidebarOpen(false);
  }
  async function discussTopic(id: string) {
    const parentScope=conversations.scopes.length?conversations.scopes:[data?.workspace?.rootNodeId || selectedId];
    if (!parentScope.some(scopeId=>nodeScope(data?.nodes || [],scopeId).some(node=>node.id===id))) { newChat(id);return; }
    try {
      const parent=await conversations.ensure(data?.workspace?.rootNodeId || selectedId);
      const topic=data?.nodes.find(node=>node.id===id);
      const child=await conversationsApi.branch(parent.id,{scopeNodeIds:[id],title:`Discuss ${topic?.kind==='workspace'?'all research':topic?.title||'research'}`.slice(0,160)});
      await conversations.refresh();chooseConversation(child);
    } catch(reason) {toast(errorMessage(reason),true);}
  }
  async function viewCampaign(id: string) { try { const campaign=campaigns.items.find(item=>item.id===id)||(await campaignsApi.detail(id)).campaign;await openConversation(campaign.conversationId); } catch(reason) { toast(errorMessage(reason),true); } }
  async function campaignChanged(result: CampaignDetail) { campaigns.accept(result); setCampaignScopeInspection(old => old?.detail.campaign.id === result.campaign.id ? {...old,detail:result} : old); await refresh(); await conversations.refresh(); setMessagesVersion(value => value + 1); }
  async function controlCampaign(campaign: ResearchCampaign, control: 'pause'|'resume'|'cancel'|'redirect') { if(control==='redirect'||control==='cancel'){setCampaignControl({campaign,action:control});return;} await action(`campaign:${campaign.id}`,async()=>campaignChanged(await campaignsApi.control(campaign,control))); }
  async function inspectCampaignScope(scopeId: string) { try { const result = await campaignsApi.scope(scopeId); setCampaignScopeInspection({detail:result,scopeId}); } catch(reason) { toast(errorMessage(reason),true); } }
  function resumeResearch(nodeId?: string) {
    const id=nodeId || conversations.scopes[0] || data?.workspace?.rootNodeId || selectedId;
    const existing=campaigns.items.find(item=>item.scopeNodeId===id&&!['concluded','cancelled'].includes(item.status));
    if(existing){viewCampaign(existing.id);return;}
    const node=data?.nodes.find(item=>item.id===id);
    newChat(id,`/research ${node?.question || (node?.kind==='workspace'?'':node?.title)||''}`);
  }
  function newChat(scopeId?: string, draft = '') { setComposePrefill(draft);conversations.start([scopeId || data?.workspace?.rootNodeId || selectedId]); setConversationJump(null); setPrimaryView('chat'); setChatOpen(true); setSidebarOpen(false); }
  function openProposal(id?: string) { if (id && data?.proposals.some(item => item.id === id)) setInspectedProposalId(id); else setReviewOpen(true); }
  function toast(message: string, error = false) { setNotice({ message, error }); }
  async function action(key: string, perform: () => Promise<unknown>, success?: string) { if (actionBusy) return; setActionBusy(key); try { await perform(); await refresh(); if (success) toast(success); } catch (e) { toast(errorMessage(e), true); } finally { setActionBusy(null); } }
  async function exportWorkspace() { await action('export', async () => { const response = await fetch('/api/export', {headers:workspaceHeaders(workspaceId)}); if (!response.ok) throw new Error('Could not export this workspace. Please try again.'); const blob = await response.blob(); const url = URL.createObjectURL(blob); const link = document.createElement('a'); link.href = url; link.download = `atlas-workspace-${new Date().toISOString().slice(0, 10)}.json`; link.click(); setTimeout(() => URL.revokeObjectURL(url), 1000); }, 'Workspace exported with research and conversation history.'); }
  async function decide(proposal: Proposal, decision: 'approve' | 'reject' | 'defer' | 'pending') { await action(proposal.id, async () => { const result = await api.decide(proposal.id, decision); setData(old=>old?{...old,proposals:old.proposals.map(p=>p.id===result.proposal.id?result.proposal:p)}:old); }, decision === 'approve' ? `“${proposal.title}” approved and queued.` : decision === 'defer' ? 'Proposal saved for later.' : decision === 'pending' ? 'Proposal returned to review.' : 'Proposal rejected.'); }
  if (!data) return <div className="boot-screen"><AtlasMark/><h1>Atlas</h1>{connectionError ? <><p>We couldn’t reach your research workspace.</p><div className="inline-error" role="alert">{connectionError}</div><button className="button primary" onClick={() => void refresh()}>Try again</button><small>Check that the .NET API is running.</small></> : <><LoaderCircle className="spin" size={19}/><p>Opening your workspace…</p></>}</div>;
  if (!data.workspace) return <><a className="specialist-preview-link" href="/?specialists=1">Specialists preview — no workspace required</a><Setup provider={data.provider} onRestore={()=>setDialog('restore')} onComplete={state => { setData(state); setSelectedId(state.workspace?.rootNodeId || ''); void onWorkspaceChanged(state.workspace?.id); }}/>{dialog==='restore'&&<RestoreBackupDialog onClose={()=>setDialog(null)} onRestored={async workspace=>{await onWorkspaceChanged(workspace.id);}}/>}</>;
  if (!selected) return <div className="boot-screen"><p>The workspace root is unavailable.</p><button className="button primary" onClick={() => void refresh()}>Reload workspace</button></div>;
  const readOnly=!!data.workspace.archivedAt||!!selected.archivedAt;
  const actionNode=data.nodes.find(n=>n.id===actionNodeId);
  const activeRelations=(data.nodeRelations||[]).filter(link=>!link.archivedAt&&(scopeIds.has(link.fromNodeId)||scopeIds.has(link.toNodeId)));
  const activeEvidenceLinks=(data.evidenceLinks||[]).filter(link=>!link.archivedAt&&scopeIds.has(link.nodeId));
  const root = data.nodes.find(n => n.id === data.workspace!.rootNodeId)!;
  const chatScopeIds = conversations.scopes.length ? conversations.scopes : [root.id];
  const chatSelected = data.nodes.find(node => node.id === chatScopeIds[0]) || root;
  const inspectedProposal = data.proposals.find(item => item.id === inspectedProposalId);
  const chatReadOnly = !!data.workspace.archivedAt || !!conversations.selected?.archivedAt || chatScopeIds.some(id => !!data.nodes.find(node => node.id === id)?.archivedAt);
  return <div className={`app-shell flexible-layout chat-first-layout ${primaryView === 'chat' ? 'chat-primary' : `knowledge-primary ${chatOpen ? 'map-with-chat' : 'map-only'}`} simplified-experience ${layout.sidebarCollapsed ? 'sidebar-collapsed' : ''} ${layout.chatFocused ? 'chat-focused' : ''} ${layout.resizingChat ? 'resizing-chat' : ''}`} style={{ '--chat-width': `${layout.chatWidth}px` } as CSSProperties}>
    {sidebarOpen && <div className="sidebar-scrim" onClick={() => setSidebarOpen(false)}/>}
    <aside id="topic-navigation" className={`sidebar ${sidebarOpen ? 'mobile-open' : ''}`} aria-label="Chats"><a className="brand" href="#" onClick={event=>{event.preventDefault();setPrimaryView('chat');}}><AtlasMark/><span>ATLAS</span></a><button className="workspace-switch" aria-label="Switch workspace" onClick={onWorkspaces}><div className="workspace-initial">{data.workspace.name.slice(0,1).toUpperCase()}</div><div><strong>{data.workspace.name}</strong><span>{data.workspace.archivedAt?'Archived workspace':'Research workspace'}</span></div><ChevronDown size={15}/></button><button className="new-topic-button" disabled={!!data.workspace.archivedAt} onClick={()=>newChat()}><Plus size={17}/><span>New chat</span></button><ConversationList items={conversations.items} selectedId={conversations.selectedId} error={conversations.error} onSelect={chooseConversation} onRetry={()=>void conversations.refresh()}/><div className="sidebar-bottom"><a href="/" className="sidebar-utility"><BookOpen size={17}/>Specialist library</a><button className="sidebar-utility" onClick={()=>{setReviewOpen(true);setSidebarOpen(false);}}><Inbox size={17}/><span>Needs review</span>{pendingAll+agentPending+campaigns.items.filter(item=>item.status==='awaitingApproval').length>0&&<span className="count-pill">{pendingAll+agentPending+campaigns.items.filter(item=>item.status==='awaitingApproval').length}</span>}</button><button className="sidebar-utility" onClick={()=>{setSettingsTarget('research');setAgentRequestsInitially(false);setDialog('settings');setSidebarOpen(false);}}><Settings2 size={17}/><span>Settings</span></button><div className="sidebar-footer"><span><span className={`provider-dot ${data.provider.mode==='demo'?'demo':''}`}/>{data.provider.mode==='demo'?'Demo mode':data.provider.label}</span><button aria-label="About this workspace" onClick={()=>setDialog('help')}><CircleHelp size={15}/></button></div></div></aside>
    <div className="workspace-shell"><header className="topbar workspace-chrome"><button className="icon-button desktop-sidebar-toggle" aria-label={layout.sidebarCollapsed?'Expand chat navigation':'Collapse chat navigation'} title={layout.sidebarCollapsed?'Show chats':'Hide chats'} aria-expanded={!layout.sidebarCollapsed} aria-controls="topic-navigation" onClick={layout.toggleSidebar}>{layout.sidebarCollapsed?<PanelLeftOpen size={19}/>:<PanelLeftClose size={19}/>}</button><button className="icon-button mobile-menu" aria-label="Open chat navigation" onClick={()=>setSidebarOpen(true)}><Menu size={19}/></button><nav className="primary-navigation" aria-label="Workspace view"><button aria-current={primaryView==='chat'?'page':undefined} className={primaryView==='chat'?'active':''} onClick={()=>{setPrimaryView('chat');setChatOpen(true);}}><MessageSquare size={16}/>Chat</button><button aria-current={primaryView==='knowledge'?'page':undefined} className={primaryView==='knowledge'?'active':''} onClick={()=>{setView('map');}}><Network size={16}/>Map</button></nav><div className="topbar-actions"><button className="icon-button" aria-label="Search saved knowledge" title="Search research, findings, and sources" disabled={!!data.workspace.archivedAt} onClick={()=>setKnowledgeSearch(true)}><Search size={18}/></button>{primaryView==='knowledge'&&<button className={`icon-button ${chatOpen?'active':''}`} aria-label={chatOpen?'Hide chat beside map':'Show chat beside map'} aria-pressed={chatOpen} title="Keep the current chat beside the map" onClick={()=>setChatOpen(value=>!value)}><MessageSquare size={17}/></button>}</div></header><div className="workspace-body"><main className="main-panel">
      {connectionError && <div className="connection-banner" role="status"><span>Connection interrupted. Showing your last loaded workspace.</span><button onClick={() => void refresh()}>Reconnect</button></div>}
      {readOnly&&<div className="archive-banner"><Archive size={18}/><span>{data.workspace.archivedAt?'This workspace is archived.':'This research branch is archived.'}</span><button className="button small secondary" disabled={!!actionBusy} onClick={()=>void action('restore',()=>data.workspace!.archivedAt?workspacesApi.restore(data.workspace!.id).then(()=>onWorkspaceChanged(data.workspace!.id)):knowledgeApi.restore(selected.id,data.workspace!.structureVersion),'Restored research.')}><RotateCcw size={15}/>Restore</button></div>}
      <div className="map-navigation"><div className="map-history"><button className="icon-button" aria-label="Back in research map" disabled={mapHistory.index<=0} onClick={()=>moveMapHistory(-1)}><ArrowLeft size={17}/></button><button className="icon-button" aria-label="Forward in research map" disabled={mapHistory.index<0||mapHistory.index>=mapHistory.ids.length-1} onClick={()=>moveMapHistory(1)}><ArrowRight size={17}/></button></div><nav className="map-breadcrumbs" aria-label="Research map breadcrumb"><button aria-current={selected.id===root.id?'page':undefined} onClick={()=>select(root.id,'map')}>All research</button>{path.slice(1).map(item=><span key={item.id}><ChevronRight size={14}/><button aria-current={item.id===selected.id?'page':undefined} title={item.title} onClick={()=>select(item.id,'map')}>{item.title}</button></span>)}</nav></div>
      <section className="topic-header compact-topic-header" aria-label="Current research scope"><div className="topic-heading-toolbar"><div className="topic-title-row"><h1 title={selected.kind==='workspace'?'Your research':selected.title}>{selected.kind==='workspace'?'Your research':selected.title}</h1></div><div className="topic-actions"><button className="button small secondary" aria-label="Chat about this topic" disabled={readOnly} onClick={()=>void discussTopic(selected.id)}><MessageSquare size={15}/>Discuss</button><button className="icon-button" aria-label="Research map actions" title="Organize, import, and edit this part of the map" onClick={()=>setActionNodeId(selected.id)}><MoreHorizontal size={18}/></button><button className="icon-button topic-details-toggle" aria-label={detailsOpen?'Hide research details':'Show research details'} aria-expanded={detailsOpen} aria-controls="research-scope-details" onClick={()=>setDetailsOpen(value=>!value)}><ChevronDown size={18}/></button></div></div><div id="research-scope-details" className="topic-details" hidden={!detailsOpen}><p className="topic-description">{selected.kind==='workspace'?data.workspace.instructions||'Your questions, findings, and sources in one connected map.':selected.question}</p><div className="topic-meta-row"><span>{selected.kind==='workspace'?'All research':categoryLabels[selected.category]||'Topic'}</span><span>{findings.length} findings · {sources.length} sources</span>{selected.kind==='workspace'&&<button className="text-button" onClick={()=>setDialog('instructions')}>Edit workspace instructions</button>}</div></div></section>
      <div className="view-tabs"><div role="tablist" aria-label="Research view"><button role="tab" aria-selected={view==='map'} className={view==='map'?'active':''} onClick={()=>setView('map')}><Network size={15}/>Map</button><button role="tab" aria-selected={view==='evidence'} className={view==='evidence'?'active':''} onClick={()=>setView('evidence')}><BookOpen size={15}/>Summary & evidence</button>{view==='imports'&&<button role="tab" aria-selected className="active"><FileUp size={15}/>Imported documents</button>}{view==='organization'&&<button role="tab" aria-selected className="active"><Sparkles size={15}/>Organize</button>}{view==='manage'&&<button role="tab" aria-selected className="active"><Archive size={15}/>Saved research</button>}</div>{view==='map'&&<div className="view-toggle"><button aria-label="Graph view" aria-pressed={!listView} className={!listView?'active':''} onClick={()=>setListView(false)}><Workflow size={14}/></button><button aria-label="List view" aria-pressed={listView} className={listView?'active':''} onClick={()=>setListView(true)}><List size={15}/></button></div>}</div>
      <div className={`view-content ${view === 'map' && !listView ? 'canvas-content' : ''}`}>
        {view==='organization'&&<OrganizationView key={selected.id} selected={selected} nodes={activeNodes} workspace={data.workspace} configured={data.provider.configured&&!readOnly} onChanged={refresh}/>}
        {view==='manage'&&<ManageResearchView state={data} onChanged={refresh} onSelect={id=>select(id,'evidence')}/>}
        {view === 'imports' && <ImportsView disabled={readOnly} key={selected.id} selected={selected} nodes={activeNodes} provider={data.provider} focusedId={focusedImportId} onFocus={setFocusedImportId} onNew={() => setDialog('import')} onSelectNode={id => select(id, 'map')} onSource={setOriginalSource} onWorkspaceChange={refresh} onReviewQueue={() => setReviewOpen(true)} onResume={nodeId => resumeResearch(nodeId)}/>}
        {view === 'map' && (listView ? <ResearchList nodes={activeNodes} selected={selected} onSelect={id => select(id, 'map')}/> : <Graph nodes={activeNodes} selected={selected} proposals={data.proposals} onSelect={id => select(id, 'map')} onNew={() => {if(!readOnly)setDialog('new');}} onActions={readOnly?undefined:node=>setActionNodeId(node.id)}/>)}
        {view === 'evidence' && <div className="evidence-view"><div className="section-heading"><div><span className="tiny-eyebrow">KNOWLEDGE IN THIS SCOPE</span><h2>What you’ve discovered</h2></div><div className="evidence-actions"><button className="button small secondary" disabled={readOnly} onClick={()=>setDialog('connect')}><Plus size={15}/>Connect evidence</button><button className="button small primary-soft" disabled={readOnly} onClick={()=>setDialog('note')}><Plus size={15}/>Add note</button></div></div><ResearchSummary key={selected.id} node={selected} nodes={data.nodes} readOnly={readOnly} providerConfigured={data.provider.configured} version={`${data.workspace.structureVersion}:${selected.updatedAt}:${findings.length}:${sources.length}`} onInspect={setKnowledgeInspection} onSource={setInspectedSource}/>{selected.summary && <section className="summary-card"><span className="summary-icon"><Sparkles size={17}/></span><div><h3>Research brief</h3><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{selected.summary}</ReactMarkdown></div></div></section>}{findings.length === 0 && !selected.summary && <div className="empty-state"><BookOpen size={31}/><h3>The evidence starts here.</h3><p>Run research on a topic to collect findings and sources. Every finding stays connected to the question that uncovered it.</p>{selected.kind !== 'workspace' && <button className="button secondary" disabled={readOnly || !!actionBusy || !data.provider.configured || ['queued', 'researching'].includes(selected.status)} onClick={() => resumeResearch(selected.id)}><Play size={14}/>Start research</button>}</div>}<div className="findings-list">{findings.map((finding, index) => { const origin = data.nodes.find(n => n.id === finding.nodeId); return <article className="finding-card" key={finding.id}><div className="finding-number">{String(index + 1).padStart(2, '0')}</div><div className="finding-main"><div className="finding-meta"><button onClick={() => select(finding.nodeId, 'evidence')}><GitBranch size={11}/>{origin?.title}</button><span className={`confidence ${finding.importId ? 'imported' : finding.confidence}`}>{finding.importId ? `Imported · ${importKindLabel(finding.kind || 'finding')}${!finding.kind || finding.kind === 'finding' ? ' · unverified' : ''}` : finding.text.startsWith('[Agent-supplied;') ? 'Agent-supplied · unverified' : `${finding.kind && finding.kind !== 'finding' ? (noteKinds[finding.kind]||finding.kind)+' · ' : ''}${finding.confidence} confidence`}</span></div><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{finding.text}</ReactMarkdown></div><div className="finding-sources">{finding.importId && <button className="import-line-link" onClick={() => setOriginalSource({ importId: finding.importId!, startLine: finding.startLine, endLine: finding.endLine })}><FileText size={11}/>Original{finding.startLine ? ` · lines ${finding.startLine}${finding.endLine && finding.endLine !== finding.startLine ? `–${finding.endLine}` : ''}` : ''}</button>}{finding.sourceIds.map(id => { const source = sources.find(s => s.id === id); const href = source && safeUrl(source.url); return href && source ? source.origin === 'importedMarkdown' && source.importId ? <button className="import-line-link" key={id} onClick={() => setOriginalSource({importId:source.importId!,fileName:source.title,startLine:source.startLine,endLine:source.endLine})}><FileText size={11}/>{source.title}</button> : <a key={id} href={href} target="_blank" rel="noopener noreferrer"><BookOpen size={11}/>{source.title}{['importedCitation','externalAgent'].includes(source.origin || '') && <span className="source-unverified-label">Unverified link</span>}<ArrowUpRight size={11}/></a> : null; })}{finding.sourceIds.length === 0 && <span className="uncited-note">No linked source</span>}</div></div></article>; })}</div><KnowledgeConnections nodes={activeNodes} relations={activeRelations} evidenceLinks={activeEvidenceLinks} version={data.workspace.structureVersion} readOnly={readOnly} onChanged={refresh} onSelect={id=>select(id,'evidence')} onSource={setOriginalSource}/>{sources.length > 0 && <section className="sources-section"><div className="section-heading"><h2>Source library</h2><span className="outline-pill">{sources.length} references</span></div><div className="sources-grid">{sources.map(source => <a key={source.id} className="source-card" href={safeUrl(source.url)} target="_blank" rel="noopener noreferrer" onClick={event => { if (source.origin === 'importedMarkdown' && source.importId) { event.preventDefault(); setOriginalSource({importId:source.importId,fileName:source.title,startLine:source.startLine,endLine:source.endLine}); } }}><div><span className="source-icon"><FileText size={17}/></span><ArrowUpRight size={14}/></div><strong>{source.title}</strong>{source.origin === 'importedMarkdown' ? <span className="source-origin-label">Original imported Markdown</span> : source.origin === 'importedCitation' ? <span className="source-origin-label unverified">Imported source pointer · not fetched</span> : source.origin === 'externalAgent' ? <span className="source-origin-label unverified">Agent source pointer · unverified</span> : source.origin === 'conversation-web' ? <span className="source-origin-label">Saved from a conversation web lookup</span> : null}<span>{(() => { try { return new URL(source.url).hostname.replace(/^www\./, ''); } catch { return source.origin === 'importedMarkdown' ? `Original lines ${source.startLine || 1}${source.endLine ? `–${source.endLine}` : ''}` : 'Reference'; } })()}</span>{source.excerpt && <p>{source.excerpt}</p>}</a>)}</div></section>}</div>}

      </div>
      <footer className="main-statusbar"><span><span className="live-dot"/>{connectionError ? 'Reconnecting' : 'Workspace saved locally'}</span><span>{data.provider.mode === 'demo' ? 'DEMO · ILLUSTRATIVE CONTENT' : 'HUMAN-DIRECTED RESEARCH'}<span className="status-separator"/>ATLAS 0.4</span></footer>
    </main>
    <ChatDivider width={layout.chatWidth} minWidth={layout.minChatWidth} maxWidth={layout.maxChatWidth} onResize={layout.resizeChat} onReset={layout.resetChatWidth} onDragging={layout.setResizingChat}/>
    <div id="research-chat-panel" className={`chat-wrapper ${chatOpen?'mobile-open':''}`}><ChatPane key={conversations.session} draftKey={`${data.workspace.id}:${conversations.session}`} initialDraft={composePrefill} selected={chatSelected} nodes={activeNodes} provider={data.provider} readOnly={chatReadOnly} structureVersion={data.workspace.structureVersion} focused={layout.chatFocused} primary={primaryView==='chat'} conversation={conversations.selected} conversationReady={conversations.loaded&&campaigns.ready} campaign={campaigns.detail} messagesVersion={messagesVersion} clearDraftVersion={0} onLinkCampaign={()=>setLinkCampaign(true)} onImport={()=>{setSelectedId(chatSelected.id);setDialog('import');}} onInspectCampaignScope={inspectCampaignScope} campaignElement={campaigns.detail?<CampaignCard detail={campaigns.detail} compact nodes={data.nodes} readOnly={chatReadOnly||!!actionBusy} onScope={scope=>setCampaignScopeInspection({detail:campaigns.detail!,scopeId:scope.id})} onControl={control=>void controlCampaign(campaigns.detail!.campaign,control)} onChanged={result=>void campaignChanged(result)} onDiscuss={chooseConversation} onSelect={(id,evidence)=>select(id,evidence?'evidence':'map')} onSource={setOriginalSource} onInspectSource={setInspectedSource}/>:null} conversationTitle={conversations.title} scopeNodeIds={chatScopeIds} onEnsureConversation={()=>conversations.ensure(chatSelected.id)} onConversationSettings={()=>setDialog('conversation')} onInspectProposal={proposal=>setInspectedProposalId(proposal.id)} onInspectSource={setInspectedSource} referenceSources={data.nodes.flatMap(node=>node.sources)} onInspectTopic={id=>setKnowledgeInspection({kind:'topic',id})} onToggleFocus={()=>{layout.setChatFocused(value=>!value);setSidebarOpen(false);}} onSource={setOriginalSource} onClose={()=>setChatOpen(false)} proposals={data.proposals} jobs={data.jobs} busy={actionBusy} onDecision={(proposal,decision)=>void decide(proposal,decision)} onSelect={(id,evidence)=>select(id,evidence?'evidence':'map')} onConversation={openConversation} onWorkspaceChange={async()=>{await Promise.all([refresh(),conversations.refresh(),campaigns.refresh()]);}} jumpToMessageId={conversationJump?.nodeId===conversations.selected?.id?conversationJump?.messageId:null} onJumpComplete={()=>setConversationJump(null)}/></div>
    </div></div>
    {campaignScopeInspection && (()=>{const scope=campaignScopeInspection.detail.scopes.find(item=>item.id===campaignScopeInspection.scopeId);return scope&&<CampaignScopeDialog key={scope.id} detail={campaignScopeInspection.detail} scope={scope} nodes={data.nodes} readOnly={!!data.workspace.archivedAt} onClose={()=>setCampaignScopeInspection(null)} onChanged={result=>void campaignChanged(result)} onDiscuss={item=>{setCampaignScopeInspection(null);chooseConversation(item);}}/>;})()}
    {campaignControl && <CampaignControlDialog campaign={campaignControl.campaign} action={campaignControl.action} onClose={()=>setCampaignControl(null)} onChanged={result=>void campaignChanged(result)}/>}
    {linkCampaign && <LinkCampaignDialog items={campaigns.items} nodes={activeNodes} scopeNodeIds={chatScopeIds} linkedIds={campaigns.linked.map(item=>item.id)} onClose={()=>setLinkCampaign(false)} onLink={async campaign=>{const chat=await conversations.ensure(chatSelected.id);const result=await campaignsApi.link(campaign.id,chat.id);await campaignChanged(result);toast('This chat now follows the existing research.');}}/>}
    {dialog === 'conversation' && <ConversationSettingsDialog conversation={conversations.selected} title={conversations.title} scopes={chatScopeIds} nodes={activeNodes} onClose={() => setDialog(null)} onSave={conversations.update}/>}
    {inspectedProposal && <ProposalInspector key={inspectedProposal.id} proposal={inspectedProposal} nodes={data.nodes} busy={actionBusy} readOnly={!!data.workspace.archivedAt} configured={data.provider.configured} onClose={() => setInspectedProposalId(null)} onDecision={(proposal,decision) => void decide(proposal,decision)} onSelect={id => { setInspectedProposalId(null); select(id,'map'); }} onOpenChat={item => { setInspectedProposalId(null); chooseConversation(item); }} onConversation={(id,messageId) => { setInspectedProposalId(null); void openConversation(id,messageId); }}/>}
    {knowledgeSearch && <KnowledgeSearchDialog nodes={data.nodes} initialScopeId={selected.id} onClose={()=>setKnowledgeSearch(false)} onInspect={selection=>{setKnowledgeSearch(false);setKnowledgeInspection(selection);}} onSource={source=>{setKnowledgeSearch(false);setInspectedSource(source);}}/>}
    {knowledgeInspection && <KnowledgeInspector key={`${knowledgeInspection.kind}:${knowledgeInspection.id}`} selection={knowledgeInspection} state={data} onClose={()=>setKnowledgeInspection(null)} onInspect={setKnowledgeInspection} onSource={source=>{setKnowledgeInspection(null);setInspectedSource(source);}} onOriginal={source=>{setKnowledgeInspection(null);setOriginalSource(source);}} onDiscuss={nodeId=>{setKnowledgeInspection(null);void discussTopic(nodeId);}} onNavigate={nodeId=>{setKnowledgeInspection(null);select(nodeId,'evidence');}}/>}
    {inspectedSource && <SourceInspector source={inspectedSource} onClose={() => setInspectedSource(null)} onOriginal={setOriginalSource}/>}
    {notice && <div className={`toast ${notice.error ? 'error' : ''}`} role={notice.error ? 'alert' : 'status'}>{notice.error ? <CircleHelp size={17}/> : <CheckCircle2 size={17}/>}<span>{notice.message}</span><button aria-label="Dismiss notification" onClick={() => setNotice(null)}><X size={15}/></button></div>}
    {actionNode&&<NodeActionsDialog configured={data.provider.configured} node={actionNode} nodes={activeNodes} workspace={data.workspace} onClose={()=>setActionNodeId(null)} onSaved={refresh} onCreate={()=>{select(actionNode.id);setActionNodeId(null);setDialog('new');}} onImport={()=>{select(actionNode.id);setActionNodeId(null);setDialog('import');}} onResearch={()=>{setActionNodeId(null);resumeResearch(actionNode.id);}} onNote={()=>{select(actionNode.id,'evidence');setActionNodeId(null);setDialog('note');}} onLink={()=>{select(actionNode.id,'evidence');setActionNodeId(null);setDialog('connect');}}/>}

    {dialog==='note'&&<AddNoteDialog node={selected} onClose={()=>setDialog(null)} onSaved={refresh}/>}
    {dialog==='connect'&&<ConnectKnowledgeDialog node={selected} state={data} onClose={()=>setDialog(null)} onSaved={refresh}/>}
    {dialog==='restore'&&<RestoreBackupDialog onClose={()=>setDialog(null)} onRestored={async workspace=>{await onWorkspaceChanged(workspace.id);}}/>}
    {originalSource && <ImportSourceViewer selection={originalSource} onClose={() => setOriginalSource(null)}/>}
    {dialog === 'import' && <ImportResearchDialog nodes={activeNodes} selected={selected} provider={data.provider} onClose={() => setDialog(null)} onCreated={detail => { setDialog(null); select(detail.targetNodeId, 'imports'); setFocusedImportId(detail.id); toast(detail.status === 'applied' ? 'This document is already imported here. Opened the saved import.' : detail.status === 'ready' ? 'This document already has a review draft. Opened your saved draft.' : ['failed','cancelled'].includes(detail.status) ? 'Opened the saved import. You can retry its analysis here.' : 'Original saved. Atlas is preparing your review draft.'); }}/>}
    {dialog === 'new' && <CreateTopic nodes={activeNodes} parentId={selected.depth >= 8 ? selected.parentId || root.id : selected.id} onClose={() => setDialog(null)} onCreated={node => { setDialog(null); void refresh().then(() => select(node.id, 'map')); toast('Your new research topic is ready.'); }}/>} {dialog === 'edit' && <EditTopic node={selected} onClose={() => setDialog(null)} onSaved={() => { setDialog(null); void refresh(); toast('Research question updated.'); }}/>} {dialog === 'settings' && <GlobalSettings onDataAction={action=>{setDialog(null);if(action==='export'){void exportWorkspace();return;}if(action==='instructions'||action==='import'||action==='restore')setDialog(action);else setView(action);}} initialTab={settingsTarget} agentRequestsInitially={agentRequestsInitially} workspace={data.workspace} nodes={activeNodes} selectedId={selected.id} onOpenRequest={result=>{setDialog(null);if('campaignId' in result&&typeof result.campaignId==='string'){viewCampaign(result.campaignId);}else if(result.importId){select(result.scopeNodeId,'imports');setFocusedImportId(result.importId);}else if(result.proposalId)openProposal(result.proposalId);else select(result.resultNodeId||result.scopeNodeId,'evidence');}} provider={data.provider} onClose={() => setDialog(null)} onSaved={() => { void refresh(); void onWorkspaceChanged(workspaceId||undefined); }}/>}
    {dialog==='instructions'&&<WorkspaceInstructions workspace={data.workspace} onClose={()=>setDialog(null)} onSaved={()=>{void refresh();void onWorkspaceChanged(workspaceId||undefined);}}/>}
    {reviewOpen&&<ReviewInbox campaigns={campaigns.items} proposals={data.proposals.filter(proposal=>activeNodes.some(node=>node.id===proposal.parentNodeId))} nodes={data.nodes} readOnly={!!data.workspace.archivedAt} busy={actionBusy} agentPending={agentPending} onClose={()=>setReviewOpen(false)} onScope={id=>{setReviewOpen(false);void inspectCampaignScope(id);}} onChanged={result=>void campaignChanged(result)} onDiscuss={item=>{setReviewOpen(false);chooseConversation(item);}} onInspectProposal={proposal=>{setReviewOpen(false);setInspectedProposalId(proposal.id);}} onDecision={(proposal,decision)=>void decide(proposal,decision)} onSelect={id=>{setReviewOpen(false);select(id,'map');}} onConversation={(id,messageId)=>{setReviewOpen(false);void openConversation(id,messageId);}} onAgents={()=>{setReviewOpen(false);openAgentSubmissions();}}/>}
    {dialog === 'help' && <Modal title="Research starts with a conversation" subtitle="One place to ask, investigate, and understand." onClose={()=>setDialog(null)}><div className="help-content"><div><MessageSquare size={20}/><p><strong>Talk it through</strong><span>Ask about existing research, or tell Atlas what you want to investigate. Progress, findings, and decisions appear in the chat.</span></p></div><div><GitBranch size={20}/><p><strong>Follow your curiosity</strong><span>Approve new research areas and let Atlas handle the work within them. Open a side discussion from any answer or map topic; bring useful answers back to the parent chat.</span></p></div><div><Network size={20}/><p><strong>Browse the map</strong><span>Research is organized by concepts, with summaries and original evidence. The breadcrumbs take you toward the root. Browsing never changes which knowledge your current chat uses.</span></p></div></div><footer className="modal-footer"><button className="button primary" onClick={()=>setDialog(null)}>Back to Atlas</button></footer></Modal>}

  </div>;
}
