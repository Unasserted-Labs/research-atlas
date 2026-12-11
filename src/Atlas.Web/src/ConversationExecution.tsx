import { useEffect, useState } from 'react';
import { LoaderCircle, RotateCcw, Sparkles, Square } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { safeUrl, serverDate } from './api';
import { isExecutionActive } from './conversationExecutionsApi';
import type { ConversationExecution } from './conversationExecutionsApi';

export function executionElapsed(execution: ConversationExecution, now = Date.now()) {
  const seconds = Math.max(0, Math.floor(((execution.completedAt ? serverDate(execution.completedAt).getTime() : now) - serverDate(execution.createdAt).getTime()) / 1000));
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  return minutes < 60 ? `${minutes}m ${seconds % 60}s` : `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
}
export function executionLabel(execution: ConversationExecution) {
  return ({ queued: 'Queued', running: 'Running', completed: 'Completed', failed: 'Response failed', stopped: 'Stopped', interrupted: 'Interrupted', expired: 'Duration limit reached' })[execution.status];
}
function usageLabel(execution: ConversationExecution) {
  const usage = execution.usage;
  return [typeof usage?.inputTokens === 'number' ? `${usage.inputTokens.toLocaleString()} input tokens` : '', typeof usage?.outputTokens === 'number' ? `${usage.outputTokens.toLocaleString()} output tokens` : ''].filter(Boolean).join(' · ');
}
function PartialAnswer({ content }: { content: string }) {
  return <div className="message-body"><ReactMarkdown remarkPlugins={[remarkGfm]} components={{ a: ({ href, children }) => <a href={href && safeUrl(href)} target="_blank" rel="noopener noreferrer">{children}</a> }}>{content}</ReactMarkdown></div>;
}

export function ActiveConversationExecution({ execution, reconnecting, disabled, stopping, onStop }: { execution: ConversationExecution; reconnecting: boolean; disabled: boolean; stopping: boolean; onStop: () => void }) {
  const [now, setNow] = useState(Date.now());
  useEffect(() => { const timer = setInterval(() => setNow(Date.now()), 1000); return () => clearInterval(timer); }, []);
  const quietFor = now - serverDate(execution.lastActivityAt || execution.startedAt || execution.createdAt).getTime();
  return <section className="conversation-execution" aria-label="Response in progress">
    <div className="execution-heading"><span className="mini-ai-avatar"><Sparkles size={12}/></span><strong>Atlas</strong><span className="execution-elapsed" aria-label="Elapsed time">{executionElapsed(execution, now)}</span><button className="button subtle-button small" type="button" disabled={disabled || stopping} onClick={onStop}>{stopping ? <LoaderCircle size={13} className="spin"/> : <Square size={13}/>}Stop response</button></div>
    <div className="execution-activity" role="status"><LoaderCircle size={13} className="spin"/><span>{execution.activity || (execution.status === 'queued' ? 'Waiting for a worker' : 'Waiting for the model')}</span></div>
    {reconnecting && <p className="execution-connection" role="status">Reconnecting to live updates. Closing this page does not stop the response.</p>}
    {quietFor >= 90000 && execution.status === 'running' && <p className="execution-quiet" role="status">No new update for {Math.floor(quietFor / 60000)} {Math.floor(quietFor / 60000) === 1 ? 'minute' : 'minutes'}. You can keep waiting or stop the response.</p>}
    {execution.partialContent && <div className="execution-partial" aria-label="Draft response"><small>Draft · the answer and references are still being checked</small><PartialAnswer content={execution.partialContent}/></div>}
    <p className="execution-navigation">You can leave this chat and return while Atlas continues.</p>
  </section>;
}

export function ConversationAttemptHistory({ attempts, legacyFailed = false, disabled, retrying, onRetry }: { attempts: ConversationExecution[]; legacyFailed?: boolean; disabled: boolean; retrying: boolean; onRetry: () => void }) {
  const latest = attempts.at(-1);
  const retryAvailable = latest ? !isExecutionActive(latest) && latest.status !== 'completed' : legacyFailed;
  if (!latest && !legacyFailed) return null;
  return <div className="conversation-attempts">
    {retryAvailable && <div className="execution-failure" role="status"><strong>{latest ? executionLabel(latest) : 'Response did not complete'}</strong><p>{latest?.error || (latest?.status === 'stopped' ? 'You stopped this response. Your question and any draft are saved.' : latest?.status === 'interrupted' ? 'The server stopped before this response finished. Your question and any draft are saved.' : 'Your question is saved. You can try its response again.')}</p><button type="button" className="button secondary small" disabled={disabled || retrying} onClick={onRetry}>{retrying ? <LoaderCircle size={13} className="spin"/> : <RotateCcw size={13}/>}Retry response</button></div>}
    {!!attempts.length && <details className="execution-history"><summary>{attempts.length === 1 ? 'Response details' : `${attempts.length} response attempts`}</summary><ol>{attempts.map(execution => <li key={execution.id}><div className="execution-history-heading"><strong>Attempt {execution.attemptNumber} · {executionLabel(execution)}</strong><time dateTime={execution.createdAt}>{serverDate(execution.createdAt).toLocaleString()}</time></div><p>{executionElapsed(execution)} elapsed{execution.failureStage ? ` · ${execution.failureStage.replace(/([a-z])([A-Z])/g, '$1 $2')}` : ''}{usageLabel(execution) ? ` · ${usageLabel(execution)} reported` : ''}</p>{execution.error && <p className="execution-history-error">{execution.error}</p>}{execution.status !== 'completed' && !isExecutionActive(execution) && execution.partialContent && <details className="execution-saved-partial"><summary>Saved draft · incomplete and unverified</summary><PartialAnswer content={execution.partialContent}/></details>}{execution.providerResponseId && <p className="execution-reference">Provider reference: <code>{execution.providerResponseId}</code></p>}</li>)}</ol></details>}
  </div>;
}
