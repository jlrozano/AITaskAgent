// Piezas comunes de PropertyGrid y HooksGrid: divisor de columnas, foco y teclado por filas, filtro, celda «varios valores» y barra de
// descripción. Privado de la carpeta (no se exporta desde index.ts).
import { useCallback, useRef, useState, type KeyboardEvent, type PointerEvent, type ReactNode } from 'react';
import './grid.css';

export const MIN_SPLIT = 15;
export const MAX_SPLIT = 85;
const KEY_STEP = 2;

const clamp = (n: number) => Math.min(MAX_SPLIT, Math.max(MIN_SPLIT, n));

/** Ancho de la columna de nombres en %, controlado por el divisor. */
export function useSplit(initial: number, onSplitChange?: (percent: number) => void) {
  const [split, setSplitState] = useState(() => clamp(initial));
  const setSplit = useCallback(
    (next: number) => {
      const value = clamp(next);
      setSplitState(value);
      onSplitChange?.(value);
    },
    [onSplitChange],
  );
  return [split, setSplit] as const;
}

/**
 * Divisor vertical entre las dos columnas: se arrastra con el puntero y, con foco, se mueve con ←/→ (Inicio/Fin = límites).
 * `container` es el elemento cuyo ancho mide el arrastre.
 */
export function Splitter({ split, onSplit, container, label = 'Ancho de la columna de nombres' }: { split: number; onSplit: (percent: number) => void; container: React.RefObject<HTMLElement | null>; label?: string }) {
  const dragging = useRef(false);

  const move = (clientX: number) => {
    const rect = container.current?.getBoundingClientRect();
    if (!rect || rect.width <= 0) return;
    onSplit(((clientX - rect.left) / rect.width) * 100);
  };
  const onPointerDown = (e: PointerEvent<HTMLDivElement>) => {
    dragging.current = true;
    e.currentTarget.setPointerCapture?.(e.pointerId);
    e.preventDefault();
  };
  const onPointerMove = (e: PointerEvent<HTMLDivElement>) => {
    if (dragging.current) move(e.clientX);
  };
  const stop = (e: PointerEvent<HTMLDivElement>) => {
    dragging.current = false;
    if (e.currentTarget.hasPointerCapture?.(e.pointerId)) e.currentTarget.releasePointerCapture(e.pointerId);
  };
  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    const next = e.key === 'ArrowLeft' ? split - KEY_STEP : e.key === 'ArrowRight' ? split + KEY_STEP : e.key === 'Home' ? MIN_SPLIT : e.key === 'End' ? MAX_SPLIT : null;
    if (next === null) return;
    e.preventDefault();
    e.stopPropagation();
    onSplit(next);
  };

  return (
    <div
      role="separator"
      aria-orientation="vertical"
      aria-label={label}
      aria-valuemin={MIN_SPLIT}
      aria-valuemax={MAX_SPLIT}
      aria-valuenow={Math.round(split)}
      tabIndex={0}
      className="pgrid__splitter"
      style={{ left: `${split}%` }}
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={stop}
      onPointerCancel={stop}
      onKeyDown={onKeyDown}
    />
  );
}

/** Cuadro de filtro de la rejilla. */
export function FilterBox({ value, onChange, label = 'Filtrar propiedades' }: { value: string; onChange: (text: string) => void; label?: string }) {
  return (
    <input
      type="search"
      className="pgrid__filter"
      aria-label={label}
      placeholder="Filtrar…"
      value={value}
      onChange={(e) => onChange(e.target.value)}
      onKeyDown={(e) => {
        if (e.key === 'Escape' && value !== '') {
          e.preventDefault();
          e.stopPropagation();
          onChange('');
        }
      }}
    />
  );
}

/** Texto del filtro → comprobador (sin mayúsculas/minúsculas, por subcadena del nombre). Vacío = todo pasa. */
export function matcher(filter: string): (name: string) => boolean {
  const needle = filter.trim().toLowerCase();
  return (name) => needle === '' || name.toLowerCase().includes(needle);
}

/** Barra inferior con la descripción de la fila enfocada. */
export function DescriptionBar({ id, title, children }: { id: string; title?: string; children?: ReactNode }) {
  return (
    <div id={id} className="pgrid__desc" role="status" aria-live="polite">
      {title ? (
        <>
          <strong className="pgrid__desc-title">{title}</strong>
          {children}
        </>
      ) : (
        <span className="pgrid__desc-empty">Selecciona una propiedad para ver su descripción.</span>
      )}
    </div>
  );
}

/** Celda de una propiedad con valores distintos: botón que, al activarlo, abre el editor (que parte sin valor y escribe en todos). */
export function MixedCell({ id, onActivate, described, label }: { id: string; onActivate: () => void; described?: string; label?: string }) {
  return (
    <button type="button" id={id} className="pgrid__mixed" aria-label={label} aria-describedby={described} onClick={onActivate}>
      (varios valores)
    </button>
  );
}

/** Botón «…» de una celda de diálogo (el `esEllipsis` de Delphi): abre el editor de la propiedad. Se pone tras el resumen, en la misma línea. */
export function EllipsisButton({ id, label, onClick, disabled, title, described }: { id?: string; label: string; onClick: () => void; disabled?: boolean; title?: string; described?: string }) {
  return (
    <button type="button" id={id} className="pgrid__ellipsis" aria-label={label} aria-describedby={described} title={title ?? 'Editar… (doble clic en la fila)'} disabled={disabled} onClick={onClick}>
      …
    </button>
  );
}

/** Hueco fijo a la derecha de la celda para «Quitar» (vacío si no hay valor): así los «…» y los desplegables de todas las filas quedan alineados. */
export function RemoveSlot({ children }: { children?: ReactNode }) {
  return <span className="pgrid__remove-slot">{children}</span>;
}

/** Resumen de solo lectura de una celda de diálogo. `placeholder` = marcador tenue (vacío, valor por defecto, varios valores). */
export function SummaryText({ text, placeholder, title }: { text: string; placeholder?: boolean; title?: string }) {
  return (
    <span className={placeholder ? 'pgrid__summary pgrid__summary--empty' : 'pgrid__summary'} title={title ?? text}>
      {text}
    </span>
  );
}

const ROW_SELECTOR = '[data-row-key]';
const CONTROL_SELECTOR = 'input:not([type="hidden"]), select, textarea, button.pgrid__mixed, button.pgrid__ellipsis';

/** Doble clic de la fila sobre una celda simple (no sobre un control): alterna una casilla o pasa al siguiente valor de un desplegable. */
export function toggleSimpleCell(row: HTMLElement): void {
  const checkbox = row.querySelector<HTMLInputElement>('input[type="checkbox"]');
  if (checkbox) {
    checkbox.click();
    return;
  }
  const select = row.querySelector<HTMLSelectElement>('select');
  if (select && select.options.length > 1) {
    select.selectedIndex = (select.selectedIndex + 1) % select.options.length;
    select.dispatchEvent(new Event('change', { bubbles: true }));
  }
}

/** Fila (elemento con `data-row-key`) que contiene a `node`, o null. */
export function rowOf(node: EventTarget | null): HTMLElement | null {
  return node instanceof Element ? node.closest<HTMLElement>(ROW_SELECTOR) : null;
}

/** Primer control editable de una fila. */
export function firstControl(row: HTMLElement): HTMLElement | null {
  return row.querySelector<HTMLElement>(CONTROL_SELECTOR);
}

/**
 * Foco por filas. `active` es la fila que tiene el tabindex (roving) y la que describe la barra inferior; `handleNavigation` atiende
 * ↑/↓/Inicio/Fin y devuelve true si la tecla era de navegación. ↑/↓ solo mueven de fila cuando el foco está en la fila o en un campo
 * de una línea (texto, número, casilla): en un desplegable o un cuadro de varias líneas las flechas son del propio control.
 */
export function useRowFocus() {
  const [active, setActive] = useState<string | null>(null);
  const rootRef = useRef<HTMLDivElement | null>(null);

  const focusRow = useCallback((row: HTMLElement | undefined) => {
    row?.focus();
  }, []);

  const handleNavigation = useCallback(
    (e: KeyboardEvent<HTMLElement>): boolean => {
      const row = rowOf(e.target);
      const root = rootRef.current;
      if (!row || !root) return false;
      const target = e.target as HTMLElement;
      const onRow = target === row;
      const oneLine = target instanceof HTMLInputElement && target.type !== 'range';
      const vertical = e.key === 'ArrowDown' || e.key === 'ArrowUp';
      const edge = (e.key === 'Home' || e.key === 'End') && onRow;
      if (!((vertical && (onRow || oneLine)) || edge)) return false;
      const rows = [...root.querySelectorAll<HTMLElement>(ROW_SELECTOR)];
      const index = rows.indexOf(row);
      const next = e.key === 'ArrowDown' ? rows[index + 1] : e.key === 'ArrowUp' ? rows[index - 1] : e.key === 'Home' ? rows[0] : rows[rows.length - 1];
      e.preventDefault();
      focusRow(next);
      return true;
    },
    [focusRow],
  );

  const onFocus = useCallback((e: React.FocusEvent<HTMLElement>) => {
    const row = rowOf(e.target);
    if (row?.dataset.rowKey) setActive(row.dataset.rowKey);
  }, []);

  return { active, setActive, rootRef, handleNavigation, onFocus, focusRow };
}
