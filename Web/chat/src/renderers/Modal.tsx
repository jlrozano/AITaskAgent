// Cápsula modal de los inspectores: role=dialog, foco atrapado, Esc y clic en el fondo cierran y devuelven el foco al botón que la abrió.
import { useEffect, useId, useRef, type ReactNode } from "react";
import { createPortal } from "react-dom";

const FOCUSABLE = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

export interface ModalProps {
  /** Contenido del título (`h3`). */
  title: ReactNode;
  closeLabel: string;
  onClose: () => void;
  children: ReactNode;
  /** `data-testid` del diálogo, del fondo y del botón de cierre. */
  testIds?: { dialog: string; backdrop: string; close: string };
  /** Clase extra del diálogo (p. ej. el visor Mermaid a pantalla completa, más grande que los inspectores). */
  className?: string;
}

export function Modal({ title, closeLabel, onClose, children, testIds = { dialog: "tool-inspector", backdrop: "tool-inspector-backdrop", close: "tool-inspector-close" }, className }: ModalProps) {
  const box = useRef<HTMLDivElement>(null);
  const titleId = useId();
  const onCloseRef = useRef(onClose);
  onCloseRef.current = onClose;

  useEffect(() => {
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    box.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.stopPropagation();
        e.preventDefault();
        onCloseRef.current();
      } else if (e.key === "Tab" && box.current) {
        const items = Array.from(box.current.querySelectorAll<HTMLElement>(FOCUSABLE));
        if (items.length === 0) {
          e.preventDefault();
          return;
        }
        const first = items[0]!;
        const last = items[items.length - 1]!;
        const active = document.activeElement;
        if (!box.current.contains(active) || active === box.current) {
          e.preventDefault();
          (e.shiftKey ? last : first).focus();
        } else if (e.shiftKey && active === first) {
          e.preventDefault();
          last.focus();
        } else if (!e.shiftKey && active === last) {
          e.preventDefault();
          first.focus();
        }
      }
    };
    document.addEventListener("keydown", onKey, true);
    return () => {
      document.removeEventListener("keydown", onKey, true);
      previous?.focus();
    };
  }, []);

  return createPortal(
    <div
      className="atc-modal-backdrop"
      data-testid={testIds.backdrop}
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div ref={box} className={className ? `atc-modal ${className}` : "atc-modal"} role="dialog" aria-modal="true" aria-labelledby={titleId} tabIndex={-1} data-testid={testIds.dialog}>
        <header className="atc-modal-head">
          <h3 id={titleId} className="atc-modal-title">{title}</h3>
          <button type="button" className="atc-modal-close" aria-label={closeLabel} title={closeLabel} onClick={onClose} data-testid={testIds.close}>
            <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"><path d="M3 3l10 10M13 3L3 13" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" fill="none" /></svg>
          </button>
        </header>
        <div className="atc-modal-body">{children}</div>
      </div>
    </div>,
    document.body,
  );
}
