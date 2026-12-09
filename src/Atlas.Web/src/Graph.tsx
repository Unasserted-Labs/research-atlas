import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { ArrowDownRight, Check, Compass, Expand, FileText, Focus, GitBranch, Minus, Plus, Search, Sparkles } from 'lucide-react';
import type { Proposal, ResearchNode } from './types';
import { nodeScope } from './api';

type Point = { x: number; y: number };
type LayoutNode = { node: ResearchNode; x: number; y: number; hidden: number };
function layoutTree(nodes: ResearchNode[], root: ResearchNode) {
  const all = nodeScope(nodes, root.id);
  const visible = all.filter(n => n.depth <= root.depth + 3);
  const children = (id: string) => visible.filter(n => n.parentId === id);
  const widths = new Map<string, number>();
  const widthOf = (id: string): number => { const c = children(id); const w = c.length ? c.reduce((sum, n) => sum + widthOf(n.id), 0) : 260; widths.set(id, w); return w; };
  const width = Math.max(widthOf(root.id), 380);
  const layout: LayoutNode[] = [];
  const place = (node: ResearchNode, left: number, depth: number) => {
    const w = widths.get(node.id) || 260;
    layout.push({ node, x: left + w / 2 - 110, y: 34 + depth * 168, hidden: all.filter(n => n.parentId === node.id && !visible.some(v => v.id === n.id)).length });
    let x = left;
    for (const child of children(node.id)) { place(child, x, depth + 1); x += widths.get(child.id) || 260; }
  };
  place(root, (width - (widths.get(root.id) || 260)) / 2, 0);
  return { items: layout, width, height: Math.max(...layout.map(n => n.y + 108)) + 50 };
}
const statusText: Record<ResearchNode['status'], string> = { idle: 'Ready to explore', queued: 'Queued', researching: 'Researching', complete: 'Researched', failed: 'Needs attention' };

export default function Graph({ nodes, selected, proposals, onSelect, onNew }: { nodes: ResearchNode[]; selected: ResearchNode; proposals: Proposal[]; onSelect: (id: string) => void; onNew: () => void }) {
  const viewport = useRef<HTMLDivElement>(null);
  const drag = useRef<{ start: Point; initial: Point; moved: boolean } | null>(null);
  const [size, setSize] = useState({ width: 700, height: 500 });
  const [scale, setScale] = useState(1);
  const [position, setPosition] = useState<Point>({ x: 0, y: 0 });
  const [dragging, setDragging] = useState(false);
  const layout = useMemo(() => layoutTree(nodes, selected), [nodes, selected]);
  const signature = layout.items.map(n => n.node.id).join(',');
  const fit = useCallback(() => {
    const nextScale = Math.min(1, Math.max(.28, Math.min((size.width - 48) / layout.width, (size.height - 90) / layout.height)));
    setScale(nextScale);
    setPosition({ x: (size.width - layout.width * nextScale) / 2, y: Math.max(24, (size.height - 50 - layout.height * nextScale) / 2) });
  }, [layout.width, layout.height, size]);
  useEffect(() => {
    if (!viewport.current) return;
    const observer = new ResizeObserver(([entry]) => setSize({ width: entry.contentRect.width, height: entry.contentRect.height }));
    observer.observe(viewport.current); return () => observer.disconnect();
  }, []);
  useEffect(() => { fit(); }, [selected.id, signature, size.width, size.height]); // The canvas only refits for structural changes.
  function zoom(factor: number) {
    const next = Math.min(1.7, Math.max(.25, scale * factor)); const center = { x: size.width / 2, y: size.height / 2 }; setPosition(p => ({ x: center.x - (center.x - p.x) * next / scale, y: center.y - (center.y - p.y) * next / scale })); setScale(next);
  }
  return <div className={`graph-viewport ${dragging ? 'dragging' : ''}`} ref={viewport} aria-label="Research tree canvas"
    onPointerDown={event => {
      if ((event.target as HTMLElement).closest('button,a')) return;
      event.currentTarget.setPointerCapture(event.pointerId); drag.current = { start: { x: event.clientX, y: event.clientY }, initial: position, moved: false }; setDragging(true);
    }}
    onPointerMove={event => { if (!drag.current) return; const dx = event.clientX - drag.current.start.x, dy = event.clientY - drag.current.start.y; drag.current.moved = Math.abs(dx) + Math.abs(dy) > 3; setPosition({ x: drag.current.initial.x + dx, y: drag.current.initial.y + dy }); }}
    onPointerUp={() => { drag.current = null; setDragging(false); }} onPointerCancel={() => { drag.current = null; setDragging(false); }}>
    <div className="graph-canvas-hint"><span className="live-dot"/> Connected knowledge <span className="subtle">/</span> <span className="mono">{layout.items.length} nodes</span></div>
    <div className="graph-stage" style={{ width: layout.width, height: layout.height, transform: `translate(${position.x}px, ${position.y}px) scale(${scale})` }}>
      <svg className="graph-lines" width={layout.width} height={layout.height} aria-hidden="true">
        <defs><linearGradient id="edgeGradient" x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stopColor="#526473"/><stop offset="100%" stopColor="#31444c"/></linearGradient></defs>
        {layout.items.filter(n => n.node.parentId && layout.items.some(p => p.node.id === n.node.parentId)).map(item => {
          const parent = layout.items.find(n => n.node.id === item.node.parentId)!;
          const x1 = parent.x + 110, y1 = parent.y + 108, x2 = item.x + 110, y2 = item.y;
          return <g key={item.node.id}><path d={`M ${x1} ${y1} C ${x1} ${y1 + 35}, ${x2} ${y2 - 35}, ${x2} ${y2}`} fill="none" stroke="url(#edgeGradient)" strokeWidth="1.5"/><circle cx={x2} cy={y2} r="3" fill="#75978d"/></g>;
        })}
      </svg>
      {layout.items.map(({ node, x, y, hidden }) => {
        const waiting = proposals.filter(p => p.parentNodeId === node.id && p.status === 'pending').length;
        return <button type="button" className={`graph-node ${node.id === selected.id ? 'selected' : ''} ${node.kind === 'workspace' ? 'workspace-node' : ''}`} style={{ left: x, top: y }} key={node.id} onClick={() => onSelect(node.id)} aria-label={`Explore ${node.title}`}>
          <span className="graph-node-type">{node.kind === 'workspace' ? <Compass size={13}/> : <GitBranch size={13}/>} {node.kind === 'workspace' ? 'WORKSPACE ROOT' : `RESEARCH · ${String(node.depth).padStart(2, '0')}`} {node.id === selected.id && <Focus size={12} className="graph-node-focus"/>}</span>
          <strong>{node.title}</strong>
          <span className="graph-node-footer"><span className={`status-dot ${node.status}`}/><span>{node.kind === 'workspace' ? 'All your research' : statusText[node.status]}</span><span className="graph-node-count">{node.findings.length > 0 && <><FileText size={11}/>{node.findings.length}</>}{waiting > 0 && <span className="pending-count">{waiting}</span>}</span></span>
          {hidden > 0 && <span className="graph-more">{hidden} more {hidden === 1 ? 'branch' : 'branches'} <ArrowDownRight size={12}/></span>}
        </button>;
      })}
    </div>
    {layout.items.length === 1 && <div className="graph-empty-guide"><Sparkles size={16}/><p>Every good question is a starting point.</p><button className="text-button" onClick={onNew}>Add a research topic <Plus size={13}/></button></div>}
    <div className="graph-bottom"><div className="graph-legend"><span><span className="status-dot complete"/> Researched</span><span><span className="status-dot researching"/> In progress</span><span><span className="status-dot idle"/> Unexplored</span></div><div className="graph-controls"><button title="Zoom out" aria-label="Zoom out" onClick={() => zoom(1 / 1.15)}><Minus size={15}/></button><span>{Math.round(scale * 100)}%</span><button title="Zoom in" aria-label="Zoom in" onClick={() => zoom(1.15)}><Plus size={15}/></button><div className="control-divider"/><button title="Fit tree to view" aria-label="Fit tree to view" onClick={fit}><Expand size={15}/></button></div></div>
    <span className="graph-drag-hint">Drag to explore · Select a node to focus</span>
  </div>;
}
export function ResearchList({ nodes, selected, onSelect }: { nodes: ResearchNode[]; selected: ResearchNode; onSelect: (id: string) => void }) {
  const scope = nodeScope(nodes, selected.id).filter(n => n.id !== selected.id);
  return <div className="research-list">{scope.length ? scope.map(node => <button className="research-list-item" key={node.id} onClick={() => onSelect(node.id)}><div className={`research-list-icon ${node.status}`}>{node.status === 'complete' ? <Check size={16}/> : <Search size={16}/>}</div><div><strong>{node.title}</strong><p>{node.question || 'No research question yet.'}</p><span>{node.findings.length} findings · {node.sources.length} sources · Depth {node.depth}</span></div><span className={`status-label ${node.status}`}>{statusText[node.status]}</span><ArrowDownRight size={16}/></button>) : <div className="empty-state"><GitBranch size={28}/><h3>Room for your next question</h3><p>New topics will appear here as you add them or approve research proposals.</p></div>}</div>;
}
