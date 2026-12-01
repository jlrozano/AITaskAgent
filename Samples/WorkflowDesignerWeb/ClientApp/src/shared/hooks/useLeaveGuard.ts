// Aviso al salir con cambios pendientes. `useLeaveGuard(mensaje)` registra el aviso (null = nada pendiente) y activa
// el `beforeunload` del navegador (recargar, cerrar pestaña). La navegación interna por hash/pushState no dispara
// ningún evento cancelable: quien navegue dentro de la app debe preguntar antes con `confirmLeave()`. Con
// `{ navigation: false }` solo se avisa al cerrar o recargar (el paquete abierto sobrevive al cambio de vista).
import { useEffect, useRef } from 'react';

const guards = new Set<() => string | null>();

export interface LeaveGuardOptions {
  /** Preguntar también en la navegación interna (por defecto sí). */
  navigation?: boolean;
}

/** Pregunta (window.confirm) por cada aviso pendiente; `false` si el usuario decide quedarse. */
export function confirmLeave(): boolean {
  for (const guard of guards) {
    const message = guard();
    if (message !== null && !window.confirm(message)) return false;
  }
  return true;
}

export function useLeaveGuard(message: string | null, { navigation = true }: LeaveGuardOptions = {}): void {
  const current = useRef<string | null>(message);
  useEffect(() => {
    current.current = message;
  }, [message]);

  useEffect(() => {
    const guard = () => current.current;
    if (navigation) guards.add(guard);
    const onBeforeUnload = (event: BeforeUnloadEvent) => {
      if (current.current === null) return;
      event.preventDefault();
      event.returnValue = '';
    };
    window.addEventListener('beforeunload', onBeforeUnload);
    return () => {
      guards.delete(guard);
      window.removeEventListener('beforeunload', onBeforeUnload);
    };
  }, [navigation]);
}
