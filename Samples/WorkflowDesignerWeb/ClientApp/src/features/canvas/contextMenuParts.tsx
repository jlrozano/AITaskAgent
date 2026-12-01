// Piezas del menú contextual del lienzo: elemento, separador, submenú y submenú de tipos de step (los de la paleta).
// Accesibilidad: role=menu / menuitem, flechas ↑↓ entre elementos, → abre un submenú y ← lo cierra.
import { useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import { useCatalog } from '../../state';
import { groupSteps } from '../palette/paletteModel';
import './canvasMenu.css';

const ITEMS = ':scope > [role="menuitem"], :scope > .canvas-menu__subwrap > [role="menuitem"], :scope > .canvas-menu__group > [role="menuitem"]';

/** Flechas ↑↓ (con vuelta) entre los elementos habilitados del menú que tiene el foco; Inicio y Fin saltan a los extremos. */
export function menuKeyDown(event: KeyboardEvent<HTMLElement>) {
  const keys = ['ArrowDown', 'ArrowUp', 'Home', 'End'];
  if (!keys.includes(event.key)) return;
  const items = [...event.currentTarget.querySelectorAll<HTMLElement>(ITEMS)].filter((el) => !(el as HTMLButtonElement).disabled);
  if (items.length === 0) return;
  event.preventDefault();
  event.stopPropagation();
  const at = items.indexOf(document.activeElement as HTMLElement);
  const next =
    event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : event.key === 'ArrowDown' ? (at + 1) % items.length : (at - 1 + items.length) % items.length;
  items[next]!.focus();
}

export function MenuItem({ children, disabled, title, onClick }: { children: ReactNode; disabled?: boolean; title?: string; onClick: () => void }) {
  return (
    <button type="button" role="menuitem" className="canvas-menu__item" disabled={disabled} title={title} onClick={onClick}>
      {children}
    </button>
  );
}

export function MenuSeparator() {
  return <div role="separator" className="canvas-menu__sep" />;
}

/** Elemento que despliega un submenú (clic, Intro, → o ratón encima). El submenú se recoloca si no cabe en pantalla. */
export function SubMenu({ label, disabled, children }: { label: string; disabled?: boolean; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  const [focusFirst, setFocusFirst] = useState(false);
  const [placement, setPlacement] = useState<{ left: boolean; top: number }>({ left: false, top: 0 });
  const trigger = useRef<HTMLButtonElement>(null);
  const panel = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    if (!open || !panel.current) return;
    const rect = panel.current.getBoundingClientRect();
    const left = rect.right > window.innerWidth && rect.width < (trigger.current?.getBoundingClientRect().left ?? 0);
    const overflow = rect.bottom - window.innerHeight;
    setPlacement({ left, top: overflow > 0 ? -Math.min(overflow + 4, rect.top) : 0 });
    if (focusFirst) panel.current.querySelector<HTMLElement>('[role="menuitem"]:not(:disabled)')?.focus();
  }, [open, focusFirst]);

  const close = () => {
    setOpen(false);
    setFocusFirst(false);
    setPlacement({ left: false, top: 0 });
  };

  return (
    <div className="canvas-menu__subwrap" onMouseLeave={() => open && !focusFirst && close()}>
      <button
        ref={trigger}
        type="button"
        role="menuitem"
        aria-haspopup="menu"
        aria-expanded={open}
        className="canvas-menu__item canvas-menu__item--sub"
        disabled={disabled}
        onMouseEnter={() => !disabled && setOpen(true)}
        onClick={() => {
          setOpen(true);
          setFocusFirst(true);
        }}
        onKeyDown={(event) => {
          if (event.key !== 'ArrowRight') return;
          event.preventDefault();
          event.stopPropagation();
          setOpen(true);
          setFocusFirst(true);
        }}
      >
        <span>{label}</span>
        <span aria-hidden="true">▸</span>
      </button>
      {open && (
        <div
          ref={panel}
          role="menu"
          aria-label={label}
          className={['canvas-menu', 'canvas-menu__sub', placement.left && 'canvas-menu__sub--left'].filter(Boolean).join(' ')}
          style={placement.top ? { top: placement.top } : undefined}
          onKeyDown={(event) => {
            if (event.key === 'ArrowLeft') {
              event.preventDefault();
              event.stopPropagation();
              close();
              trigger.current?.focus();
            } else menuKeyDown(event);
          }}
        >
          {children}
        </div>
      )}
    </div>
  );
}

/** Tipos de step del catálogo agrupados como en la paleta; elegir uno llama a `onPick(tag)`. */
export function StepTypeItems({ onPick }: { onPick: (tag: string) => void }) {
  const { steps } = useCatalog();
  const groups = useMemo(() => groupSteps(steps), [steps]);
  if (groups.length === 0) return <span className="canvas-menu__heading">Sin tipos de step</span>;
  return (
    <>
      {groups.map((group) => (
        <div key={group.category} role="group" aria-label={group.label} className="canvas-menu__group">
          <span className="canvas-menu__heading" aria-hidden="true">
            {group.label}
          </span>
          {group.steps.map((type) => (
            <MenuItem key={type.tag} title={type.description} onClick={() => onPick(type.tag)}>
              {type.tag}
            </MenuItem>
          ))}
        </div>
      ))}
    </>
  );
}
