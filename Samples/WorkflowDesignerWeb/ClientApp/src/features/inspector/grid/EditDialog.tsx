// Diálogo de edición de una propiedad compleja de la rejilla (el botón «…» o el doble clic de la fila, como en el Object Inspector de
// Delphi): contenido libre, Aceptar y Cancelar. Cancelar (o Esc, o la ×) descarta; Aceptar da el cambio por hecho. Se pinta en el `body`
// para que sus teclas y su foco no lleguen a la rejilla (los eventos de React suben por el árbol de React, también a través de un portal,
// pero la rejilla solo atiende los que nacen dentro de una de sus filas).
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { Button, Dialog } from '../../../shared/ui';

export interface EditDialogProps {
  title: ReactNode;
  children: ReactNode;
  onAccept: () => void;
  onCancel: () => void;
  /** Deshabilita Aceptar (p. ej. una unidad de solo lectura). */
  acceptDisabled?: boolean;
  acceptBusy?: boolean;
  acceptLabel?: string;
  /** Botones extra a la izquierda del pie. */
  footerStart?: ReactNode;
  className?: string;
}

export function EditDialog({ title, children, onAccept, onCancel, acceptDisabled = false, acceptBusy = false, acceptLabel = 'Aceptar', footerStart, className }: EditDialogProps) {
  const bodyRef = useRef<HTMLDivElement | null>(null);
  const [invalid, setInvalid] = useState(false);

  // Un editor con un valor que no se puede escribir (JSON mal formado, fila repetida) marca `aria-invalid`: no se acepta hasta arreglarlo.
  // Se observa el DOM porque el editor guarda su borrador en su propio estado y este componente no se vuelve a pintar por ello.
  useLayoutEffect(() => {
    const body = bodyRef.current;
    if (!body) return;
    const check = () => setInvalid(body.querySelector('[aria-invalid="true"]') != null);
    check();
    const observer = new MutationObserver(check);
    observer.observe(body, { subtree: true, childList: true, attributes: true, attributeFilter: ['aria-invalid'] });
    return () => observer.disconnect();
  }, []);

  // Foco al primer control del contenido al abrir y, al cerrar (el diálogo se desmonta, no se cierra), de vuelta a quien lo abrió.
  // Quien lo abrió se anota al pintar, antes de que el diálogo nativo mueva el foco (sus efectos corren antes que los de este componente).
  const [opener] = useState(() => (document.activeElement instanceof HTMLElement ? document.activeElement : null));
  useEffect(() => {
    bodyRef.current?.querySelector<HTMLElement>('input:not([type="hidden"]), select, textarea, button')?.focus();
    return () => opener?.focus();
  }, [opener]);

  return createPortal(
    <Dialog
      open
      title={title}
      onClose={onCancel}
      className={['pgrid-dialog', className].filter(Boolean).join(' ')}
      footer={
        <>
          {footerStart && <span className="pgrid-dialog__footer-start">{footerStart}</span>}
          <Button onClick={onCancel}>Cancelar</Button>
          <Button variant="primary" onClick={onAccept} disabled={acceptDisabled || invalid} busy={acceptBusy} title={invalid ? 'Hay un valor que no se puede escribir: corrígelo o cancela.' : undefined}>
            {acceptLabel}
          </Button>
        </>
      }
    >
      <div ref={bodyRef} className="pgrid-dialog__content">
        {children}
      </div>
    </Dialog>,
    document.body,
  );
}
