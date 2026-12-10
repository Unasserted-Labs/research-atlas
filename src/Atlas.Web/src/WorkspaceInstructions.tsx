import { useState } from 'react';
import { Check, LoaderCircle } from 'lucide-react';
import { Modal } from './Dialogs';
import { api, errorMessage } from './api';
import type { Workspace } from './types';

export function WorkspaceInstructions({ workspace, onClose, onSaved }: {workspace: Workspace; onClose: () => void; onSaved: () => void}) {
  const [name,setName]=useState(workspace.name),[instructions,setInstructions]=useState(workspace.instructions),[busy,setBusy]=useState(false),[error,setError]=useState('');
  return <Modal title="Workspace instructions" subtitle="The goals, constraints, and preferences Atlas should keep in mind for this project." onClose={() => {if(!busy)onClose();}}><form onSubmit={async event => {event.preventDefault();setBusy(true);setError('');try {await api.workspace({name:name.trim(),instructions});onSaved();onClose();}catch(reason){setError(errorMessage(reason));setBusy(false);}}}><div className="form-fields"><label>Workspace name<input value={name} maxLength={120} disabled={busy||!!workspace.archivedAt} onChange={event=>setName(event.target.value)} required/></label><label>Research instructions<textarea rows={12} value={instructions} maxLength={8000} disabled={busy||!!workspace.archivedAt} onChange={event=>setInstructions(event.target.value)}/><span className="field-hint">Used in every chat and investigation in this workspace. Provider, memory, and usage preferences are managed in global Settings.</span></label>{error&&<div className="inline-error" role="alert">{error}</div>}</div><footer className="modal-footer"><button type="button" className="button subtle-button" disabled={busy} onClick={onClose}>Cancel</button><button className="button primary" disabled={busy||!name.trim()||!!workspace.archivedAt}>{busy?<LoaderCircle size={15} className="spin"/>:<Check size={15}/>}Save instructions</button></footer></form></Modal>;
}
