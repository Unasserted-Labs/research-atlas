import { useEffect, useState } from 'react';
import { Archive, FileText } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { Modal } from './Dialogs';
import { errorMessage, serverDate } from './api';
import { bytesLabel, contextApi } from './contextApi';
import type { ContextReport, ConversationMemory } from './contextApi';

export function ContextReportDetails({ report }: { report: ContextReport }) {
  const portions: [string, number][] = [
    ['Current message', report.currentMessageTokens], ['Workspace instructions', report.instructionsTokens],
    ['Research knowledge', report.knowledgeTokens], ['Recent and relevant messages', report.historyTokens],
    ['Conversation memory', report.memoryTokens], ['Attached text', report.attachmentTokens], ['System and tool allowance', report.systemReserveTokens],
    ['Reserved for retrieved details', report.toolReserveTokens || 0],
  ];
  return <div className="context-report">
    <div className="context-report-total"><strong>~{report.estimatedInputTokens.toLocaleString()} / {report.inputTokenBudget.toLocaleString()} input tokens</strong><span>{report.fits ? 'Within the current context capacity' : 'This message needs a larger budget or document processing'}</span></div>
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

export function ChatContextDialog({ conversationId, report, onClose }: { conversationId: string | null; report: ContextReport; onClose: () => void }) {
  const [memory, setMemory] = useState<ConversationMemory | null>(null), [error, setError] = useState('');
  useEffect(() => {
    if (!conversationId) return;
    const controller = new AbortController();
    contextApi.memory(conversationId, controller.signal).then(value => { if (!controller.signal.aborted) setMemory(value); }).catch(reason => { if (!controller.signal.aborted) setError(errorMessage(reason)); });
    return () => controller.abort();
  }, [conversationId]);
  return <Modal title="Context used for this reply" subtitle="The evidence, conversation memory, and original documents behind this answer." onClose={onClose} wide>
    <div className="chat-context-dialog"><ContextReportDetails report={report}/>{error && <div className="inline-error" role="alert">{error}</div>}
      <section className="conversation-memory"><div className="context-section-heading"><h3><Archive size={17}/>Conversation memory</h3><span className="outline-pill">{memory?.status === 'fresh' ? 'Current' : memory?.status === 'stale' ? 'Updating when needed' : 'No summary needed yet'}</span></div>
        <p>Atlas can maintain memory of older messages automatically. Original messages stay in this chat and its export. Manage memory for all workspaces in Settings.</p>
        {memory?.content && <details><summary>Read saved memory · {memory.coveredMessages} messages</summary><div className="markdown"><ReactMarkdown remarkPlugins={[remarkGfm]}>{memory.content}</ReactMarkdown></div>{memory.createdAt && <p className="field-hint">Updated {serverDate(memory.createdAt).toLocaleString()} · {memory.model}</p>}</details>}
      </section>
    </div><footer className="modal-footer"><button className="button secondary" onClick={onClose}>Done</button></footer>
  </Modal>;
}
