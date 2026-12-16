import { useEffect, useRef } from 'react';
import type { ReactNode } from 'react';
import { X } from 'lucide-react';

export function Modal({title, subtitle, children, onClose}: {
  title: string; subtitle?: string; children: ReactNode; onClose: () => void;
}) {
  const panel = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    const dialog = panel.current!;
    dialog.showModal();
    dialog.querySelector<HTMLElement>('[data-autofocus]')?.focus();
    return () => dialog.close();
  }, []);
  return <dialog className="modal" ref={panel} aria-labelledby="modal-title"
    onCancel={event => {event.preventDefault(); onClose();}}>
    <header>
      <div><h2 id="modal-title">{title}</h2>{subtitle && <p>{subtitle}</p>}</div>
      <button className="icon-button" onClick={onClose} aria-label="Close dialog"><X size={20}/></button>
    </header>
    {children}
  </dialog>;
}

export function AtlasMark({ small = false }: { small?: boolean }) { return <span className={`atlas-mark ${small ? 'small' : ''}`}><svg viewBox="0 0 28 28" fill="none" aria-hidden="true"><path d="M5 23 14 5l9 18M8.7 16h10.6" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round"/><circle cx="14" cy="5" r="2" fill="currentColor"/></svg></span>; }

