import { useEffect, useRef, useState } from 'react';
import { GripVertical } from 'lucide-react';

const SIDEBAR_KEY = 'atlas.layout.sidebarCollapsed';
const CHAT_WIDTH_KEY = 'atlas.layout.chatWidth';
const DEFAULT_CHAT_WIDTH = 400;
const MIN_CHAT_WIDTH = 320;
const MAX_CHAT_WIDTH = 960;
const MIN_RESEARCH_WIDTH = 380;
const DIVIDER_WIDTH = 8;

function readCollapsed() {
  try { return localStorage.getItem(SIDEBAR_KEY) === 'true'; } catch { return false; }
}
function readChatWidth() {
  try {
    const stored = Number(localStorage.getItem(CHAT_WIDTH_KEY));
    if (Number.isFinite(stored) && stored >= MIN_CHAT_WIDTH && stored <= MAX_CHAT_WIDTH) return stored;
  } catch { /* The layout also works without browser storage. */ }
  return DEFAULT_CHAT_WIDTH;
}
function sidebarWidth(viewport: number) { return viewport >= 1600 ? 285 : viewport <= 1360 ? 248 : 270; }

export function useWorkspaceLayout() {
  const [sidebarCollapsed, setSidebarCollapsed] = useState(readCollapsed);
  const [preferredChatWidth, setPreferredChatWidth] = useState(readChatWidth);
  const [viewportWidth, setViewportWidth] = useState(window.innerWidth);
  const [resizingChat, setResizingChat] = useState(false);
  const [chatFocused, setChatFocused] = useState(false);

  useEffect(() => {
    const resize = () => setViewportWidth(window.innerWidth);
    window.addEventListener('resize', resize);
    return () => window.removeEventListener('resize', resize);
  }, []);
  useEffect(() => { try { localStorage.setItem(SIDEBAR_KEY, String(sidebarCollapsed)); } catch { /* Optional persistence. */ } }, [sidebarCollapsed]);
  useEffect(() => { try { localStorage.setItem(CHAT_WIDTH_KEY, String(preferredChatWidth)); } catch { /* Optional persistence. */ } }, [preferredChatWidth]);

  const reservedSidebar = sidebarCollapsed || viewportWidth <= 760 ? 0 : sidebarWidth(viewportWidth);
  const maxChatWidth = Math.max(MIN_CHAT_WIDTH, Math.min(MAX_CHAT_WIDTH, viewportWidth - reservedSidebar - MIN_RESEARCH_WIDTH - DIVIDER_WIDTH));
  const chatWidth = Math.round(Math.max(MIN_CHAT_WIDTH, Math.min(maxChatWidth, preferredChatWidth)));
  const resizeChat = (width: number) => setPreferredChatWidth(Math.round(Math.max(MIN_CHAT_WIDTH, Math.min(maxChatWidth, width))));

  return {
    sidebarCollapsed, toggleSidebar: () => setSidebarCollapsed(value => !value),
    chatWidth, minChatWidth: MIN_CHAT_WIDTH, maxChatWidth, resizeChat,
    resetChatWidth: () => resizeChat(DEFAULT_CHAT_WIDTH),
    resizingChat, setResizingChat, chatFocused, setChatFocused,
  };
}

export function ChatDivider({ width, minWidth, maxWidth, onResize, onReset, onDragging }: {
  width: number; minWidth: number; maxWidth: number;
  onResize: (width: number) => void; onReset: () => void; onDragging: (value: boolean) => void;
}) {
  const drag = useRef<{ pointerId: number; startX: number; width: number } | null>(null);
  function finish() { if (!drag.current) return; drag.current = null; onDragging(false); }
  return <div
    className="chat-divider"
    role="separator"
    aria-label="Resize research chat"
    aria-orientation="vertical"
    aria-controls="research-chat-panel"
    aria-valuemin={minWidth}
    aria-valuemax={maxWidth}
    aria-valuenow={width}
    aria-valuetext={`${width} pixels wide`}
    aria-describedby="chat-divider-help"
    tabIndex={0}
    title="Drag to resize chat. Double-click to reset."
    onPointerDown={event => {
      if (event.button !== 0) return;
      event.preventDefault();
      event.currentTarget.focus({ preventScroll: true });
      event.currentTarget.setPointerCapture(event.pointerId);
      drag.current = { pointerId: event.pointerId, startX: event.clientX, width };
      onDragging(true);
    }}
    onPointerMove={event => {
      if (drag.current?.pointerId === event.pointerId) onResize(drag.current.width + drag.current.startX - event.clientX);
    }}
    onPointerUp={finish}
    onPointerCancel={finish}
    onLostPointerCapture={finish}
    onDoubleClick={onReset}
    onKeyDown={event => {
      const step = event.shiftKey ? 50 : 20;
      if (event.key === 'ArrowLeft') { event.preventDefault(); onResize(width + step); }
      else if (event.key === 'ArrowRight') { event.preventDefault(); onResize(width - step); }
      else if (event.key === 'Home') { event.preventDefault(); onResize(minWidth); }
      else if (event.key === 'End') { event.preventDefault(); onResize(maxWidth); }
      else if (event.key === 'Enter') { event.preventDefault(); onReset(); }
    }}
  >
    <span className="chat-divider-grip" aria-hidden="true"><GripVertical size={15}/></span>
    <span id="chat-divider-help" className="sr-only">Use Left and Right arrow keys to resize the chat. Hold Shift for larger steps. Home minimizes, End maximizes, and Enter resets its width.</span>
  </div>;
}
