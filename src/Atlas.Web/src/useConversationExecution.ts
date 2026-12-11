import { useCallback, useEffect, useRef, useState } from 'react';
import { errorMessage, serverDate } from './api';
import { conversationsApi } from './conversationsApi';
import { conversationExecutionsApi, isExecutionActive, watchConversationExecution } from './conversationExecutionsApi';
import type { ConversationExecution, ConversationExecutionSnapshot } from './conversationExecutionsApi';
import type { ChatMessage } from './types';

function mergeMessages(old: ChatMessage[], incoming: ChatMessage[]) {
  const updates = new Map(incoming.map(message => [message.id, message]));
  return [...old.filter(message => message.id !== 'sending' && !updates.has(message.id)), ...incoming].sort((a, b) => a.createdAt.localeCompare(b.createdAt));
}

function mergeExecutions(old: ConversationExecution[], incoming: ConversationExecution[]) {
  const result = new Map(old.map(execution => [execution.id, execution]));
  for (const execution of incoming) {
    const previous = result.get(execution.id);
    // A slower initial read must never replace a later streamed snapshot.
    const newer = !previous || (typeof execution.version === 'number' && typeof previous.version === 'number'
      ? execution.version >= previous.version : serverDate(execution.updatedAt).getTime() >= serverDate(previous.updatedAt).getTime());
    if (newer && !(previous && !isExecutionActive(previous) && isExecutionActive(execution))) result.set(execution.id, execution);
  }
  return [...result.values()].sort((a, b) => a.createdAt.localeCompare(b.createdAt) || a.attemptNumber - b.attemptNumber);
}

export function useConversationExecution(conversationId: string | null, version = 0, onSettled?: () => void) {
  const [messages, setMessages] = useState<ChatMessage[]>([]), [executions, setExecutions] = useState<ConversationExecution[]>([]);
  const [loading, setLoading] = useState(!!conversationId), [loadError, setLoadError] = useState(''), [reconnecting, setReconnecting] = useState(false);
  const serial = useRef(0), mounted = useRef(true), currentId = useRef(conversationId), settled = useRef(new Set<string>());
  const latestSettled = useRef(onSettled); latestSettled.current = onSettled;
  currentId.current = conversationId;
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);
  const active = executions.find(isExecutionActive) || null;
  const activeId = active?.id || null;

  const refresh = useCallback(async (signal?: AbortSignal) => {
    if (!conversationId) return;
    const sequence = ++serial.current;
    try {
      const [history, attempts] = await Promise.all([conversationsApi.messages(conversationId, signal), conversationExecutionsApi.list(conversationId, signal)]);
      if (signal?.aborted || !mounted.current || currentId.current !== conversationId || sequence !== serial.current) return;
      // The two reads can straddle the final commit. Fetch an atomic snapshot
      // before exposing completion when that read has not seen its answer yet;
      // otherwise clearing activeId could close SSE before it delivers the reply.
      const messageIds = new Set(history.map(message => message.id));
      const missingReplies = attempts.filter(execution => execution.status === 'completed' && execution.assistantMessageId && !messageIds.has(execution.assistantMessageId));
      const snapshots = await Promise.all(missingReplies.map(execution => conversationExecutionsApi.read(conversationId, execution.id, signal)));
      if (signal?.aborted || !mounted.current || currentId.current !== conversationId || sequence !== serial.current) return;
      if (snapshots.some(snapshot => snapshot.execution.status === 'completed' && !snapshot.assistant)) throw new Error('The completed response could not be loaded. Reconnecting to saved results.');
      const coherentHistory = mergeMessages(history, snapshots.flatMap(snapshot => [snapshot.user, snapshot.assistant].filter((message): message is ChatMessage => !!message)));
      const coherentAttempts = mergeExecutions(attempts, snapshots.map(snapshot => snapshot.execution));
      // Message history is append-only. Retain an already observed completed reply
      // if the parallel history read raced the attempt's final state transition.
      setMessages(old => mergeMessages(old.filter(message => message.conversationId === conversationId), coherentHistory));
      setExecutions(old => mergeExecutions(old, coherentAttempts)); setLoadError(''); setLoading(false);
    } catch (error) { if (!signal?.aborted && mounted.current && currentId.current === conversationId && sequence === serial.current) { setLoadError(errorMessage(error)); setLoading(false); } }
  }, [conversationId]);

  const accept = useCallback((snapshot: ConversationExecutionSnapshot) => {
    if (!mounted.current || (currentId.current && snapshot.execution.conversationId !== currentId.current)) return;
    ++serial.current;
    setExecutions(old => mergeExecutions(old, [snapshot.execution])); setLoading(false); setLoadError('');
    const incoming = [snapshot.user, snapshot.assistant].filter((message): message is ChatMessage => !!message);
    if (incoming.length) setMessages(old => mergeMessages(old, incoming));
    if (!isExecutionActive(snapshot.execution) && !settled.current.has(snapshot.execution.id)) {
      settled.current.add(snapshot.execution.id);
      void refresh(); latestSettled.current?.();
    }
  }, [refresh]);
  const latestAccept = useRef(accept); latestAccept.current = accept;

  useEffect(() => {
    const controller = new AbortController();
    if (!conversationId) { setLoading(false); return; }
    setLoading(true); void refresh(controller.signal);
    const timer = window.setInterval(() => { if (!document.hidden) void refresh(controller.signal); }, 5000);
    const visible = () => { if (!document.hidden) void refresh(controller.signal); };
    document.addEventListener('visibilitychange', visible);
    return () => { controller.abort(); clearInterval(timer); document.removeEventListener('visibilitychange', visible); };
  }, [conversationId, version, refresh]);

  useEffect(() => {
    if (!conversationId || !activeId) { setReconnecting(false); return; }
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let retryDelay = 1000;
    async function connect() {
      let terminal = false;
      try {
        await watchConversationExecution(conversationId!, activeId!, controller.signal, snapshot => {
          if (controller.signal.aborted) return;
          setReconnecting(false); retryDelay = 1000; terminal = !isExecutionActive(snapshot.execution);
          latestAccept.current(snapshot);
        });
      } catch { /* A lost observation connection never cancels or retries model work. */ }
      if (controller.signal.aborted || terminal) return;
      setReconnecting(true);
      void refresh(controller.signal);
      timer = setTimeout(() => void connect(), retryDelay); retryDelay = Math.min(retryDelay * 2, 15000);
    }
    void connect();
    return () => { controller.abort(); if (timer) clearTimeout(timer); };
  }, [conversationId, activeId, refresh]);

  return { messages, setMessages, executions, active, loading, loadError, reconnecting, accept, refresh };
}
