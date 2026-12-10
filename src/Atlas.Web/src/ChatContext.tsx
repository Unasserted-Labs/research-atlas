import { useEffect, useState } from 'react';
import { Archive, FileText, LoaderCircle, RefreshCw } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { Modal } from './Dialogs';
import { errorMessage, serverDate } from './api';
import { bytesLabel, contextApi } from './contextApi';
import type { ContextProfiles, ContextReport, ConversationMemory, MessageContextInput } from './contextApi';

export function ContextReportDetails({ report }: { report: ContextReport }) {
  const portions: [string, number][] = [
    ['Current message', report.currentMessageTokens], ['Workspace instructions', report.instructionsTokens],
    ['Research knowledge', report.knowledgeTokens], ['Recent and relevant messages', report.historyTokens],
    ['Conversation memory', report.memoryTokens], ['Attached text', report.attachmentTokens], ['System and tool allowance', report.systemReserveTokens],
    ['Reserved for retrieved details', report.toolReserveTokens || 0],
  ];
  return <div className="context-report">
    <div className="context-report-total"><strong>~{report.estimatedInputTokens.toLocaleString()} / {report.inputTokenBudget.toLocaleString()} input tokens</strong><span>{report.fits ? 'Within this profile’s budget' : 'This message needs a larger budget or document processing'}</span></div>
    <p className="field-hint">These are estimates used to select context, not a bill or a guarantee of the model’s token count. Budgets are ceilings, not a target to fill.{report.outputReserveTokens ? ` An additional ${report.outputReserveTokens.toLocaleString()} tokens are reserved for the answer.` : ''}</p>
    <dl className="context-portions">{portions.map(([label, count]) => <div key={label}><dt>{label}</dt><dd>~{count.toLocaleString()}</dd></div>)}</dl>
    <p className="context-coverage">{report.historyMessagesIncluded} saved messages included · {report.historyMessagesOmitted} outside this prompt{report.memoryUsed ? ' · conversation memory included' : ''}.</p>
    {report.attachments.length > 0 && <section><h3>Attached document coverage</h3><ul className="attachment-coverage">{report.attachments.map((attachment, index) => <li key={attachment.id || `${attachment.fileName}:${index}`}><FileText size={16}/><div><strong>{attachment.fileName}</strong><span>{attachment.includedCharacters.toLocaleString()} / {attachment.totalCharacters.toLocaleString()} characters included · {bytesLabel(attachment.bytes)}</span>{attachment.truncated && <span>Selected passages only. The complete file remains available in this chat.</span>}</div></li>)}</ul></section>}
    {report.notices.length > 0 && <div className="context-notices" role="status"><strong>Context notes</strong><ul>{report.notices.map((notice, index) => <li key={index}>{notice}</li>)}</ul></div>}
    {report.knowledgeTruncated && <p className="field-hint">Some research records are outside this prompt. Atlas can retrieve relevant supporting details from the selected knowledge scope.</p>}
    {!!report.retrievalCount && <p className="field-hint">Atlas used {report.retrievalCount} saved-record lookups across {report.modelRequests || 1} model requests for this answer.</p>}
    {(report.actualInputTokens != null || report.actualOutputTokens != null) && <p className="field-hint">Provider-reported usage: {report.actualInputTokens?.toLocaleString() ?? 'unknown'} input · {report.actualOutputTokens?.toLocaleString() ?? 'unknown'} output tokens.</p>}
  </div>;
}

export function ChatContextDialog({ conversationId, draft, profiles, savedReport, readOnly, onClose, onEnsureConversation }: {
  conversationId: string | null; draft: MessageContextInput; profiles: ContextProfiles | null; savedReport?: ContextReport;
  readOnly: boolean; onClose: () => void; onEnsureConversation: () => Promise<{ id: string }>;
}) {
  const [report, setReport] = useState<ContextReport | null>(savedReport || null), [memory, setMemory] = useState<ConversationMemory | null>(null);
  const [busy, setBusy] = useState(''), [error, setError] = useState(''), [id, setId] = useState(conversationId);
  const [notice, setNotice] = useState('');
  useEffect(() => {
    if (!id) return;
    const controller = new AbortController();
    contextApi.memory(id, controller.signal).then(value => { if (!controller.signal.aborted) setMemory(value); }).catch(reason => { if (!controller.signal.aborted) setError(errorMessage(reason)); });
    if (!savedReport && draft.content.trim()) {
      setBusy('preview');
      contextApi.preview(id, draft, controller.signal).then(value => { if (!controller.signal.aborted) setReport(value); }).catch(reason => { if (!controller.signal.aborted) setError(errorMessage(reason)); }).finally(() => { if (!controller.signal.aborted) setBusy(''); });
    }
    return () => controller.abort();
  }, [id]);
  async function preview() {
    setBusy('preview'); setError('');
    try { const current = id || (await onEnsureConversation()).id; const value = await contextApi.preview(current, draft); setId(current); setReport(value); }
    catch (reason) { setError(errorMessage(reason)); }
    finally { setBusy(''); }
  }
  async function compact() {
    if (!id) return;
    setBusy('compact'); setError(''); setNotice('');
    try {
      const result = await contextApi.compact(id);
      setMemory({ ...result.summary, status: 'fresh' });
      setNotice(`Conversation memory updated from ${result.summary.coveredMessages} saved messages. Your original transcript is unchanged.`);
      if (draft.content.trim() && !savedReport) setReport(await contextApi.preview(id, draft));
    } catch (reason) { setError(errorMessage(reason)); }
    finally { setBusy(''); }
  }
  return <Modal title={savedReport ? 'Context used for this reply' : 'Chat context'} subtitle="See what fits, what is summarized, and which details remain available to retrieve." onClose={() => { if (!busy) onClose(); }} wide>
    <div className="chat-context-dialog">
      {profiles && <p className="field-hint">{profiles.estimateNotice}{profiles.modelContextTokens ? ` Configured model window: ${profiles.modelContextTokens.toLocaleString()} tokens.` : ' The provider has not supplied a verified model window; Maximum is unavailable.'}</p>}
      {error && <div className="inline-error" role="alert">{error}</div>}{notice && <div className="copy-notice" role="status">{notice}</div>}
      {busy === 'preview' ? <div className="chat-loading"><LoaderCircle className="spin" size={18}/>Building a preview from saved context…</div> : report ? <ContextReportDetails report={report}/> : <div className="context-empty"><p>Preview the current draft before sending. This reads saved context and does not call the model.</p>{!id && <p className="field-hint">Preview creates an empty saved chat to keep its selected knowledge scope.</p>}<button className="button secondary" disabled={!!busy || !draft.content.trim() || readOnly} onClick={() => void preview()}><RefreshCw size={15}/>Preview this message</button></div>}
      <section className="conversation-memory"><div className="context-section-heading"><h3><Archive size={17}/>Conversation memory</h3><span className="outline-pill">{memory?.status === 'fresh' ? 'Current' : memory?.status === 'stale' ? 'Needs refresh' : 'No summary yet'}</span></div>
        <p>Compact older messages into a reusable summary of your objective, constraints, decisions, and unresolved questions. Original messages remain in this chat and its export.</p>
        {memory?.content && <details><summary>Read saved memory · {memory.coveredMessages} messages</summary><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{memory.content}</ReactMarkdown></div>{memory.createdAt && <p className="field-hint">Updated {serverDate(memory.createdAt).toLocaleString()} · {memory.model}</p>}</details>}
        <div className="memory-action"><button className="button secondary small" disabled={!!busy || !id || readOnly} onClick={() => void compact()}>{busy === 'compact' ? <LoaderCircle className="spin" size={15}/> : <Archive size={15}/>}Compact older messages</button><span>Uses one model call when there is new history to summarize. Starts no research.</span></div>
      </section>
    </div><footer className="modal-footer"><button className="button secondary" disabled={!!busy} onClick={onClose}>Done</button></footer>
  </Modal>;
}
