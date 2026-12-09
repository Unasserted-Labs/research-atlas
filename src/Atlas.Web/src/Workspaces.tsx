import { useState } from 'react';
import { Archive, Check, ChevronRight, FolderOpen, LoaderCircle, Pencil, Plus, RotateCcw, X } from 'lucide-react';
import { Modal } from './Dialogs';
import { errorMessage, request } from './api';
import type { Workspace } from './types';

export const workspacesApi = {
  list: (signal?:AbortSignal) => request<Workspace[]>('/workspaces', {signal}, null),
  create: (body:{name:string;instructions:string;seedExample:boolean}) => request<Workspace>('/workspaces',{method:'POST',body:JSON.stringify(body)},null),
  rename: (id:string,name:string) => request<Workspace>(`/workspaces/${id}`,{method:'PATCH',body:JSON.stringify({name})},null),
  archive: (id:string) => request<Workspace>(`/workspaces/${id}/archive`,{method:'POST',body:'{}'},null),
  restore: (id:string) => request<Workspace>(`/workspaces/${id}/restore`,{method:'POST',body:'{}'},null),
};

export function WorkspacesDialog({workspaces,activeId,onClose,onSelect,onChanged}: {workspaces:Workspace[];activeId:string|null;onClose:()=>void;onSelect:(id:string)=>void;onChanged:(preferredId?:string)=>Promise<void>}) {
  const [showArchived,setShowArchived]=useState(false),[creating,setCreating]=useState(workspaces.length===0),[editing,setEditing]=useState<string|null>(null);
  const [name,setName]=useState(''),[instructions,setInstructions]=useState(''),[seed,setSeed]=useState(false);
  const [busy,setBusy]=useState(false),[error,setError]=useState('');
  async function run(action:()=>Promise<unknown>,preferred?:string){setBusy(true);setError('');try{await action();await onChanged(preferred);}catch(e){setError(errorMessage(e));}finally{setBusy(false);}}
  return <Modal title="Your workspaces" subtitle="Keep independent projects separate, with a research root and history for each." onClose={onClose} wide>
    <div className="workspace-manager">
      <div className="workspace-manager-tools"><label className="inline-checkbox"><input type="checkbox" checked={showArchived} onChange={e=>setShowArchived(e.target.checked)}/>Show archived workspaces</label><button className="button secondary small" onClick={()=>{setCreating(true);setEditing(null);setName('');setInstructions('');setError('');}}><Plus size={15}/>New workspace</button></div>
      {error&&<div className="inline-error" role="alert">{error}</div>}
      <div className="workspace-list">{workspaces.filter(item=>showArchived||!item.archivedAt).map(item=><div key={item.id} className={`workspace-list-row ${item.id===activeId?'selected':''} ${item.archivedAt?'archived':''}`}>
        {editing===item.id?<form className="workspace-inline-rename" onSubmit={e=>{e.preventDefault();void run(async()=>{await workspacesApi.rename(item.id,name.trim());setEditing(null);});}}><label className="sr-only" htmlFor="rename-workspace">Workspace name</label><input id="rename-workspace" value={name} autoFocus maxLength={120} onChange={e=>setName(e.target.value)} required/><button className="icon-button" type="submit" aria-label="Save workspace name" disabled={busy||!name.trim()}><Check size={17}/></button><button className="icon-button" type="button" aria-label="Cancel rename" onClick={()=>setEditing(null)}><X size={16}/></button></form>:<><button className="workspace-list-select" onClick={()=>{onSelect(item.id);onClose();}}><FolderOpen size={20}/><span><strong>{item.name}</strong><small>{item.archivedAt?'Archived · available to restore':item.id===activeId?'Current workspace':'Research workspace'}</small></span>{item.id===activeId?<Check size={16}/>:<ChevronRight size={16}/>}</button><div className="workspace-row-actions"><button className="icon-button" aria-label={`Rename ${item.name}`} title="Rename workspace" disabled={busy||!!item.archivedAt} onClick={()=>{setEditing(item.id);setCreating(false);setName(item.name);}}><Pencil size={15}/></button>{item.archivedAt?<button className="icon-button" title="Restore workspace" aria-label={`Restore ${item.name}`} disabled={busy} onClick={()=>void run(()=>workspacesApi.restore(item.id),item.id)}><RotateCcw size={16}/></button>:<button className="icon-button" title="Archive workspace" aria-label={`Archive ${item.name}`} disabled={busy} onClick={()=>void run(()=>workspacesApi.archive(item.id))}><Archive size={16}/></button>}</div></>}
      </div>)}</div>
      {creating&&<form className="workspace-create-form" onSubmit={async e=>{e.preventDefault();setBusy(true);setError('');try{const created=await workspacesApi.create({name:name.trim(),instructions:instructions.trim(),seedExample:seed});await onChanged(created.id);onClose();}catch(err){setError(errorMessage(err));setBusy(false);}}}><h3>Create a workspace</h3><div className="form-fields"><label>Workspace name<input data-autofocus value={name} onChange={e=>setName(e.target.value)} maxLength={120} placeholder="e.g. SorcerySandbox research" required/></label><label>Research instructions<textarea value={instructions} onChange={e=>setInstructions(e.target.value)} rows={3} maxLength={8000} placeholder="The goals, constraints, and approach for this project."/></label><label className="inline-checkbox"><input type="checkbox" checked={seed} onChange={e=>setSeed(e.target.checked)}/>Include the example research tree</label></div><div className="inline-form-actions"><button type="button" className="button subtle-button" onClick={()=>setCreating(false)}>Cancel</button><button type="submit" className="button primary" disabled={busy||!name.trim()}>{busy?<LoaderCircle size={16} className="spin"/>:<Plus size={16}/>}Create workspace</button></div></form>}
      {!creating&&workspaces.filter(item=>showArchived||!item.archivedAt).length===0&&<div className="empty-state"><FolderOpen size={29}/><h3>No active workspaces.</h3><p>Create a workspace or show archived workspaces to restore one.</p></div>}
    </div><footer className="modal-footer"><button className="button secondary" onClick={onClose}>Done</button></footer>
  </Modal>;
}
