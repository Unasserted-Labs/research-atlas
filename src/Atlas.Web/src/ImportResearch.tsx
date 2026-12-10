import { useEffect, useRef, useState } from 'react';
import { ArrowLeft, ArrowRight, Check, Copy, FileText, FileUp, GitBranch, LoaderCircle, Quote, Upload, X } from 'lucide-react';
import { Modal } from './Dialogs';
import { errorMessage, nodePath } from './api';
import type { ProviderInfo, ResearchNode } from './types';
import { formatSize, importsApi, MAX_IMPORT_BYTES, utf8Size } from './importsApi';
import type { ImportDetail } from './importsApi';
import './imports.css';

export const CHATGPT_EXPORT_PROMPT = `Create a downloadable Markdown research handoff from the research available in this conversation and the files I have provided. Preserve enough detail that another research assistant can continue without starting over.

Where useful, propose a conceptual organization: domain → problem → method family or method → bounded investigation. This hierarchy is optional: preserve the material faithfully even when its taxonomy is unclear. Do not turn every dated session, experiment, paper, or decision into a separate organizational branch. Attach those items as evidence under the relevant concepts, retaining dates only where known.

Include:
- What I am trying to build or understand, and my constraints and preferences.
- Findings and their supporting source URLs, using only references actually available here.
- Hypotheses, assumptions, unresolved disagreements, and uncertain claims, clearly labelled.
- Decisions I explicitly made, approaches I rejected or abandoned, and why. Keep tentative suggestions distinct from my decisions.
- Experiments, implementations, benchmarks, and papers considered: what happened, what was measured, known dates, and remaining failures. Keep these as evidence attached to the relevant concepts.
- Important equations, code fragments, parameters, terminology, and links.
- Open questions explicitly present in the conversation or supplied files.
- In a separately labelled “Inferred follow-up suggestions” section, any new gaps or investigations you infer from this material. Explain each suggestion, identify its supporting source passages or evidence, and distinguish it from a user decision, a source question, or an established finding.
- A final “Where we left off” section describing the current direction, immediate blockers, and the next useful steps.

Preserve the chronology within the relevant concept notes. Retain conflicting or superseded ideas with their status instead of silently replacing them. Use dates only where known; do not infer that a later paragraph is necessarily a newer decision. Identify gaps in the available history. Do not invent citations, results, quotations, decisions, or missing context. Keep meaningful technical detail rather than compressing everything into a short summary.

Save it as a readable .md file. No special metadata or JSON is required.`;

export function ImportResearchDialog({ nodes, selected, provider, onClose, onCreated }: { nodes: ResearchNode[]; selected: ResearchNode; provider: ProviderInfo; onClose: () => void; onCreated: (detail: ImportDetail) => void }) {
  const [mode, setMode] = useState<'file' | 'paste'>('file');
  const [target, setTarget] = useState(selected.id);
  const [fileName, setFileName] = useState('Research handoff.md');
  const [markdown, setMarkdown] = useState('');
  const [instructions, setInstructions] = useState('');
  const [reading, setReading] = useState(false), [busy, setBusy] = useState(false), [dragging, setDragging] = useState(false);
  const [error, setError] = useState(''), [showPrompt, setShowPrompt] = useState(false), [copied, setCopied] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);
  const fileRead = useRef(0);
  const bytes = utf8Size(markdown);
  const tooLarge = bytes > MAX_IMPORT_BYTES;
  async function readFile(file: File | undefined) {
    if (!file) return;
    if (!/\.(md|markdown|txt)$/i.test(file.name)) { setError('Choose a Markdown or plain-text file (.md, .markdown, or .txt).'); return; }
    if (file.size > MAX_IMPORT_BYTES) { setError('This document is larger than 1 MB. Split it into smaller research handoffs.'); return; }
    const current = ++fileRead.current;
    setReading(true); setError('');
    try {
      const text = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(await file.arrayBuffer());
      if (current !== fileRead.current) return;
      if (utf8Size(text) > MAX_IMPORT_BYTES) throw new Error('This document is larger than 1 MB. Split it into smaller research handoffs.');
      if (text.includes('\0')) throw new Error('This file does not appear to contain plain text. Export it as UTF-8 Markdown and try again.');
      setMarkdown(text); setFileName(file.name);
    } catch (e) { if (current === fileRead.current) setError(e instanceof TypeError ? 'This file is not valid UTF-8 text. Save it as UTF-8 Markdown and try again.' : errorMessage(e)); }
    finally { if (current === fileRead.current) setReading(false); }
  }
  async function submit() {
    if (busy || reading || !markdown.trim() || tooLarge || !fileName.trim()) return;
    setBusy(true); setError('');
    try { onCreated(await importsApi.create(target, fileName.trim(), markdown, instructions)); }
    catch (e) { setError(errorMessage(e)); setBusy(false); }
  }
  return <Modal title="Bring your research with you" subtitle="Turn a Markdown handoff into connected topics, notes, and next questions." onClose={() => { if (!busy) onClose(); }} wide>
    <form className="import-form" onSubmit={event => { event.preventDefault(); void submit(); }}>
      <div className="form-fields">
        <label>Import into<select value={target} onChange={e => setTarget(e.target.value)} disabled={busy}>{nodes.map(node => <option value={node.id} key={node.id}>{nodePath(nodes, node.id).map(item => item.title).join(' / ')}</option>)}</select></label>
        <div className="import-input-tabs" role="tablist" aria-label="Import format"><button type="button" role="tab" aria-selected={mode === 'file'} className={mode === 'file' ? 'active' : ''} onClick={() => setMode('file')}><Upload size={14}/>Choose a file</button><button type="button" role="tab" aria-selected={mode === 'paste'} className={mode === 'paste' ? 'active' : ''} onClick={() => setMode('paste')}><FileText size={14}/>Paste Markdown</button></div>
        {mode === 'file' ? <div className={`import-dropzone ${dragging ? 'dragging' : ''} ${markdown ? 'has-file' : ''}`} onDragOver={event => { event.preventDefault(); if (!busy) setDragging(true); }} onDragLeave={event => { if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setDragging(false); }} onDrop={event => { event.preventDefault(); setDragging(false); if (event.dataTransfer.files.length > 1) { setError('Choose one document at a time. Each import gets its own review.'); return; } if (!busy) void readFile(event.dataTransfer.files[0]); }}>
          <input className="sr-only" type="file" accept=".md,.markdown,.txt,text/markdown,text/plain" ref={fileInput} aria-label="Choose research document" disabled={busy || reading} onChange={event => { void readFile(event.target.files?.[0]); event.target.value = ''; }}/>
          {reading ? <LoaderCircle className="spin" size={27}/> : markdown ? <FileText size={27}/> : <FileUp size={28}/>}<strong>{reading ? 'Reading your document…' : markdown ? fileName : 'Drop your research here'}</strong><p>{markdown ? `${formatSize(bytes)} · ${markdown.split(/\r\n|\n|\r/).length.toLocaleString()} lines of research` : 'Markdown and text files, up to 1 MB'}</p><button type="button" className="button secondary small" disabled={busy || reading} onClick={() => fileInput.current?.click()}>{markdown ? 'Choose another file' : 'Browse files'}<ArrowRight size={13}/></button>{markdown && <button type="button" className="text-button" onClick={() => setMode('paste')}>Preview or edit text</button>}
        </div> : <><label>Document name<input value={fileName} onChange={event => setFileName(event.target.value)} maxLength={180} required disabled={busy} placeholder="Research handoff.md"/></label><label>Research Markdown<textarea data-autofocus className="markdown-paste" aria-label="Research Markdown" aria-describedby="import-markdown-size" value={markdown} onChange={event => { setMarkdown(event.target.value); setError(''); }} rows={9} spellCheck={false} disabled={busy} placeholder={'# Research handoff\n\nPaste your notes, conversation export, or research report.\n\nHeadings help, but no special format is required.'}/><span id="import-markdown-size" className={`field-hint ${tooLarge ? 'import-limit-error' : ''}`}>{formatSize(bytes)} / 1 MB{tooLarge ? ' · Split this into smaller documents before importing.' : ' · No special template required.'}</span></label></>}
        <label>Instructions for this import<textarea aria-label="Import instructions" rows={4} value={instructions} onChange={event => setInstructions(event.target.value)} maxLength={8000} disabled={busy} placeholder="Optional: explain the context, what to preserve, or how this material should connect to your existing research."/><span className="field-hint">Separate from the original document. Atlas will use this guidance when preparing the review draft.</span></label>
        <div className="import-explainer"><span><GitBranch size={15}/></span><p><strong>You’ll review the proposed structure first.</strong> Your original text is preserved. Applying the import adds notes and topics; suggested follow-ups go to your approval queue.</p></div>
        {provider.mode === 'demo' && <div className="import-demo-note"><span className="provider-dot demo"/><p>Demo mode organizes headings with simple rules. Connect a live model for semantic analysis of decisions, hypotheses, and topic relationships.</p></div>}
        {!provider.configured && provider.mode !== 'demo' && <div className="inline-error">Your model connection needs attention. Update Model connection in Settings before analyzing this document.</div>}
        <div className="export-prompt-block"><button className="text-button" type="button" onClick={() => setShowPrompt(!showPrompt)}><Quote size={12}/>{showPrompt ? 'Hide export prompt' : 'Bringing a ChatGPT conversation? Get an export prompt.'}</button>{showPrompt && <><p>Paste this into your existing conversation, then bring the resulting Markdown back here.</p><textarea readOnly value={CHATGPT_EXPORT_PROMPT} rows={7} aria-label="ChatGPT research export prompt"/><button type="button" className="button secondary small" onClick={async () => { try { await navigator.clipboard.writeText(CHATGPT_EXPORT_PROMPT); setCopied(true); } catch { setError('Clipboard access is unavailable. Select the prompt above and copy it manually.'); } }}>{copied ? <Check size={13}/> : <Copy size={13}/>} {copied ? 'Copied' : 'Copy export prompt'}</button></>}</div>
        {error && <div className="inline-error" role="alert">{error}</div>}
      </div>
      <footer className="modal-footer"><button type="button" className="button subtle-button" onClick={onClose} disabled={busy}>Cancel</button><button type="submit" className="button primary" disabled={busy || reading || !markdown.trim() || !fileName.trim() || tooLarge || !provider.configured}>{busy ? <LoaderCircle className="spin" size={15}/> : <GitBranch size={15}/>}Analyze import</button></footer>
    </form>
  </Modal>;
}

export interface SourceSelection { importId: string; fileName?: string; startLine?: number | null; endLine?: number | null }
export function ImportSourceViewer({ selection, onClose }: { selection: SourceSelection; onClose: () => void }) {
  const [raw, setRaw] = useState<string | null>(null), [error, setError] = useState('');
  const [page, setPage] = useState(Math.floor((Math.max(1, selection.startLine || 1) - 1) / 120));
  const [copied, setCopied] = useState(false), [copyError, setCopyError] = useState('');
  const sourceLines = useRef<HTMLDivElement>(null);
  const pageSize = 120;
  const rows = raw?.split(/\r\n|\n|\r/) || [];
  const pages = Math.max(1, Math.ceil(rows.length / pageSize));
  const start = page * pageSize, end = Math.min(start + pageSize, rows.length);
  useEffect(() => { const controller = new AbortController(); setRaw(null); setError(''); setCopyError(''); setCopied(false); importsApi.source(selection.importId, controller.signal).then(text => { if (controller.signal.aborted) return; setRaw(text); const count = text.split(/\r\n|\n|\r/).length; setPage(Math.min(Math.floor((Math.max(1, selection.startLine || 1) - 1) / pageSize), Math.max(0, Math.ceil(count / pageSize) - 1))); }).catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)); }); return () => controller.abort(); }, [selection.importId, selection.startLine]);
  useEffect(() => { const highlighted = sourceLines.current?.querySelector<HTMLElement>('.highlighted'); if (highlighted) highlighted.scrollIntoView({ block: 'center', behavior: 'instant' }); else if (sourceLines.current) sourceLines.current.scrollTop = 0; }, [raw, page, selection.startLine]);
  return <Modal title={selection.fileName || 'Original research document'} subtitle={selection.startLine ? `Original lines ${selection.startLine}${selection.endLine && selection.endLine !== selection.startLine ? `–${selection.endLine}` : ''}. Imported text is preserved exactly.` : 'The original document, preserved exactly as it was imported.'} onClose={onClose} wide>
    <div className="source-viewer">{copyError && <div className="inline-error" role="alert">{copyError}</div>}{error ? <div className="inline-error" role="alert">{error}</div> : raw === null ? <div className="import-loading"><LoaderCircle className="spin" size={20}/>Opening original text…</div> : <><div className="source-viewer-toolbar"><span>{rows.length.toLocaleString()} lines · {formatSize(utf8Size(raw))}</span><button className="button small secondary" onClick={async () => { try { await navigator.clipboard.writeText(raw); setCopied(true); setCopyError(''); } catch { setCopyError('Could not copy automatically. Select the original text below to copy it.'); } }}>{copied ? <Check size={12}/> : <Copy size={12}/>} {copied ? 'Copied' : 'Copy original'}</button></div><div className="source-lines" ref={sourceLines} aria-label="Original Markdown with line numbers">{rows.slice(start, end).map((line, index) => { const number = start + index + 1; const highlighted = selection.startLine && number >= selection.startLine && number <= (selection.endLine || selection.startLine); return <div key={number} className={highlighted ? 'highlighted' : ''}><span aria-hidden="true">{number}</span><code>{line || ' '}</code></div>; })}</div><div className="source-pagination"><button className="button subtle-button small" disabled={page <= 0} onClick={() => setPage(old => old - 1)}><ArrowLeft size={13}/>Previous</button><span>Lines {start + 1}–{end}</span><button className="button subtle-button small" disabled={page >= pages - 1} onClick={() => setPage(old => old + 1)}>Next<ArrowRight size={13}/></button></div></>}</div><footer className="modal-footer"><button className="button secondary" onClick={onClose}><X size={14}/>Close original</button></footer>
  </Modal>;
}
