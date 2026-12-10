import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { ArrowDownRight, Check, Compass, Expand, FileText, Focus, GitBranch, Minus, MoreHorizontal, Plus, Search } from 'lucide-react';
import type { Proposal, ResearchNode } from './types';
import { nodeScope } from './api';

type Point={x:number;y:number};
type Camera={x:number;y:number;scale:number};
type LayoutNode={node:ResearchNode;x:number;y:number;hidden:number};
const cameras=new Map<string,Camera>();
const CARD_WIDTH=300,CARD_HEIGHT=146,GAP=54,ROW=220;
export const categoryLabels:Record<string,string>={topic:'Topic',domain:'Domain',problem:'Problem',methodFamily:'Method family',method:'Method',investigation:'Investigation'};
function layoutTree(nodes:ResearchNode[],root:ResearchNode){
 const all=nodeScope(nodes.filter(n=>!n.archivedAt),root.id),visible=all.filter(n=>n.depth<=root.depth+3);
 const children=(id:string)=>visible.filter(n=>n.parentId===id);
 const widths=new Map<string,number>();
 const widthOf=(id:string):number=>{const c=children(id);const width=c.length?c.reduce((sum,n)=>sum+widthOf(n.id),0):CARD_WIDTH+GAP;widths.set(id,width);return width;};
 const width=Math.max(widthOf(root.id),CARD_WIDTH+GAP),items:LayoutNode[]=[];
 const place=(node:ResearchNode,left:number,depth:number)=>{const w=widths.get(node.id)||CARD_WIDTH+GAP;items.push({node,x:left+w/2-CARD_WIDTH/2,y:40+depth*ROW,hidden:all.filter(n=>n.parentId===node.id&&!visible.some(v=>v.id===n.id)).length});let x=left;for(const child of children(node.id)){place(child,x,depth+1);x+=widths.get(child.id)||CARD_WIDTH+GAP;}};
 place(root,0,0);return{items,width,height:Math.max(...items.map(n=>n.y+CARD_HEIGHT))+70};
}
const statusText:Record<ResearchNode['status'],string>={idle:'Ready to explore',queued:'Queued',researching:'Researching',complete:'Researched',failed:'Needs attention'};

export default function Graph({nodes,selected,proposals,onSelect,onNew,onActions}:{nodes:ResearchNode[];selected:ResearchNode;proposals:Proposal[];onSelect:(id:string)=>void;onNew:()=>void;onActions?:(node:ResearchNode)=>void}){
 const viewport=useRef<HTMLDivElement>(null);
 const key=`${selected.workspaceId||''}:${selected.id}`;
 const [camera,setCamera]=useState<Camera>(cameras.get(key)||{x:0,y:70,scale:1});
 const cameraRef=useRef(camera),size=useRef({width:0,height:0}),initialized=useRef('');
 const pointers=useRef(new Map<number,Point>()),gesture=useRef<{camera:Camera;center:Point;distance:number}|null>(null),moved=useRef(false);
 const [dragging,setDragging]=useState(false);
 const layout=useMemo(()=>layoutTree(nodes,selected),[nodes,selected]);
 const layoutRef=useRef(layout);layoutRef.current=layout;
 const keyRef=useRef(key);keyRef.current=key;
 const commit=useCallback((next:Camera)=>{cameraRef.current=next;setCamera(next);cameras.set(keyRef.current,next);},[]);
 const fit=useCallback(()=>{const {width,height}=size.current;const map=layoutRef.current;if(!width||!height)return;const scale=Math.max(.2,Math.min(1.15,(width-72)/map.width,(height-120)/map.height));commit({scale,x:(width-map.width*scale)/2,y:Math.max(50,(height-80-map.height*scale)/2)});},[commit]);
 const zoomAt=useCallback((factor:number,point:Point)=>{const old=cameraRef.current;const scale=Math.max(.2,Math.min(2.5,old.scale*factor));commit({scale,x:point.x-(point.x-old.x)*scale/old.scale,y:point.y-(point.y-old.y)*scale/old.scale});},[commit]);
 useEffect(()=>{
   const element=viewport.current;if(!element)return;
   const observer=new ResizeObserver(([entry])=>{size.current={width:entry.contentRect.width,height:entry.contentRect.height};if(!entry.contentRect.width||!entry.contentRect.height)return;if(initialized.current!==keyRef.current){initialized.current=keyRef.current;const saved=cameras.get(keyRef.current);if(saved)commit(saved);else{const root=layoutRef.current.items[0];commit({scale:1,x:entry.contentRect.width/2-(root?.x||0)-CARD_WIDTH/2,y:28});}}});
   observer.observe(element);
   const wheel=(event:WheelEvent)=>{if((event.target as HTMLElement).closest('.graph-controls'))return;event.preventDefault();const rect=element.getBoundingClientRect();const delta=event.deltaY*(event.deltaMode===1?16:event.deltaMode===2?rect.height:1);zoomAt(Math.exp(-delta*(event.ctrlKey ? 0.008 : 0.0025)),{x:event.clientX-rect.left,y:event.clientY-rect.top});};
   element.addEventListener('wheel',wheel,{passive:false});return()=>{observer.disconnect();element.removeEventListener('wheel',wheel);};
 },[commit,zoomAt]);
 useEffect(()=>{if(initialized.current===key||!size.current.width)return;initialized.current=key;const saved=cameras.get(key);if(saved)commit(saved);else{const root=layoutRef.current.items[0];commit({scale:1,x:size.current.width/2-(root?.x||0)-CARD_WIDTH/2,y:28});}},[key,commit]);
 const local=(clientX:number,clientY:number):Point=>{const rect=viewport.current!.getBoundingClientRect();return{x:clientX-rect.left,y:clientY-rect.top};};
 function resetGesture(){const points=[...pointers.current.values()];if(!points.length){gesture.current=null;setDragging(false);return;}const center=points.length>1?{x:(points[0].x+points[1].x)/2,y:(points[0].y+points[1].y)/2}:points[0];const distance=points.length>1?Math.hypot(points[1].x-points[0].x,points[1].y-points[0].y):0;gesture.current={camera:cameraRef.current,center,distance};}
 return <div className={`graph-viewport ${dragging?'dragging':''}`} ref={viewport} aria-label="Research tree canvas" tabIndex={0}
  onKeyDown={event=>{if((event.target as HTMLElement)!==event.currentTarget)return;const c=cameraRef.current;if(event.key==='+'||event.key==='='){event.preventDefault();zoomAt(1.2,{x:size.current.width/2,y:size.current.height/2});}else if(event.key==='-'){event.preventDefault();zoomAt(1/1.2,{x:size.current.width/2,y:size.current.height/2});}else if(event.key.toLowerCase()==='f'){event.preventDefault();fit();}else if(['ArrowLeft','ArrowRight','ArrowUp','ArrowDown'].includes(event.key)){event.preventDefault();commit({...c,x:c.x+(event.key==='ArrowLeft'?45:event.key==='ArrowRight'?-45:0),y:c.y+(event.key==='ArrowUp'?45:event.key==='ArrowDown'?-45:0)});}}}
  onPointerDown={event=>{const interactive=(event.target as HTMLElement).closest('button,a');if(event.pointerType!=='touch'&&interactive){moved.current=false;return;}if((event.target as HTMLElement).closest('.graph-controls')){moved.current=false;return;}if(!interactive)event.currentTarget.setPointerCapture(event.pointerId);pointers.current.set(event.pointerId,local(event.clientX,event.clientY));moved.current=false;resetGesture();setDragging(true);}}
  onPointerMove={event=>{if(!pointers.current.has(event.pointerId)||!gesture.current)return;pointers.current.set(event.pointerId,local(event.clientX,event.clientY));const points=[...pointers.current.values()],base=gesture.current;const center=points.length>1?{x:(points[0].x+points[1].x)/2,y:(points[0].y+points[1].y)/2}:points[0];if(Math.hypot(center.x-base.center.x,center.y-base.center.y)>4||points.length>1)moved.current=true;const distance=points.length>1?Math.hypot(points[1].x-points[0].x,points[1].y-points[0].y):0;const scale=base.distance>0&&points.length>1?Math.max(.2,Math.min(2.5,base.camera.scale*distance/base.distance)):base.camera.scale;commit({scale,x:center.x-(base.center.x-base.camera.x)*scale/base.camera.scale,y:center.y-(base.center.y-base.camera.y)*scale/base.camera.scale});}}
  onPointerUp={event=>{pointers.current.delete(event.pointerId);resetGesture();}}
  onPointerCancel={event=>{pointers.current.delete(event.pointerId);resetGesture();}}
  onClickCapture={event=>{if(moved.current){event.preventDefault();event.stopPropagation();moved.current=false;}}}>
  <div className="graph-canvas-hint"><span className="live-dot"/>Research map<span className="subtle">/</span><span>{layout.items.length} topics in view</span></div>
  <div className="graph-stage" style={{width:layout.width,height:layout.height,transform:`translate(${camera.x}px, ${camera.y}px) scale(${camera.scale})`}}>
   <svg className="graph-lines" width={layout.width} height={layout.height} aria-hidden="true">{layout.items.filter(item=>item.node.parentId&&layout.items.some(parent=>parent.node.id===item.node.parentId)).map(item=>{const parent=layout.items.find(candidate=>candidate.node.id===item.node.parentId)!;const x1=parent.x+CARD_WIDTH/2,y1=parent.y+CARD_HEIGHT,x2=item.x+CARD_WIDTH/2,y2=item.y;return <g key={item.node.id}><path d={`M ${x1} ${y1} C ${x1} ${y1+40}, ${x2} ${y2-40}, ${x2} ${y2}`} fill="none" stroke="var(--graph-edge)" strokeWidth="1.5"/><circle cx={x2} cy={y2} r="3" fill="var(--graph-edge)"/></g>;})}</svg>
   {layout.items.map(({node,x,y,hidden})=>{const waiting=proposals.filter(p=>p.parentNodeId===node.id&&p.status==='pending').length;return <div className={`graph-node ${node.id===selected.id?'selected':''} ${node.kind==='workspace'?'workspace-node':''}`} style={{left:x,top:y,width:CARD_WIDTH,height:CARD_HEIGHT}} key={node.id} onContextMenu={event=>{if(onActions&&node.kind!=='workspace'){event.preventDefault();onActions(node);}}}>
     <button className="graph-node-main" onClick={()=>onSelect(node.id)} aria-label={`Explore ${node.title}`}><span className="graph-node-type">{node.kind==='workspace'?<Compass size={15}/>:<GitBranch size={15}/>} {node.kind==='workspace'?'Workspace root':categoryLabels[node.category]||'Topic'}{node.id===selected.id&&<Focus size={14} className="graph-node-focus"/>}</span><strong>{node.title}</strong><span className="graph-node-footer"><span className={`status-dot ${node.status}`}/><span>{node.kind==='workspace'?'All your research':statusText[node.status]}</span><span className="graph-node-count">{node.findings.length>0&&<><FileText size={13}/>{node.findings.length}</>}{waiting>0&&<span className="pending-count">{waiting}</span>}</span></span></button>
     {onActions&&node.kind!=='workspace'&&<button className="graph-node-menu icon-button" aria-label={`Actions for ${node.title}`} onClick={()=>onActions(node)}><MoreHorizontal size={17}/></button>}
     {hidden>0&&<button className="graph-more" onClick={()=>onSelect(node.id)}>{hidden} more {hidden===1?'branch':'branches'}<ArrowDownRight size={14}/></button>}
   </div>;})}
  </div>
  {layout.items.length===1&&<div className="graph-empty-guide"><p>Start your next line of inquiry.</p><button className="button secondary small" onClick={onNew}><Plus size={15}/>Add a research topic</button></div>}
  <div className="graph-bottom"><div className="graph-legend"><span><span className="status-dot complete"/>Researched</span><span><span className="status-dot researching"/>In progress</span></div><div className="graph-controls"><button title="Zoom out" aria-label="Zoom out" onClick={()=>zoomAt(1/1.2,{x:size.current.width/2,y:size.current.height/2})}><Minus size={18}/></button><span>{Math.round(camera.scale*100)}%</span><button title="Zoom in" aria-label="Zoom in" onClick={()=>zoomAt(1.2,{x:size.current.width/2,y:size.current.height/2})}><Plus size={18}/></button><div className="control-divider"/><button title="Fit tree to view (F)" aria-label="Fit tree to view" onClick={fit}><Expand size={18}/></button></div></div><span className="graph-drag-hint">Drag to pan · Scroll or pinch to zoom · F to fit</span>
 </div>;
}
export function ResearchList({nodes,selected,onSelect}:{nodes:ResearchNode[];selected:ResearchNode;onSelect:(id:string)=>void}){const scope=nodeScope(nodes.filter(n=>!n.archivedAt),selected.id).filter(n=>n.id!==selected.id);return <div className="research-list">{scope.length?scope.map(node=><button className="research-list-item" key={node.id} onClick={()=>onSelect(node.id)}><div className={`research-list-icon ${node.status}`}>{node.status==='complete'?<Check size={18}/>:<Search size={18}/>}</div><div><strong>{node.title}</strong><p>{node.question||'No research question yet.'}</p><span>{categoryLabels[node.category]||'Topic'} · {node.findings.length} findings · {node.sources.length} sources</span></div><span className={`status-label ${node.status}`}>{statusText[node.status]}</span><ArrowDownRight size={17}/></button>):<div className="empty-state"><GitBranch size={30}/><h3>Room for your next question</h3><p>New topics appear here as you add them or approve research proposals.</p></div>}</div>;}
