// Sincroniza el hash (#/designer/<paquete> o #/config/<paquete>) con el paquete abierto, en los dos sentidos.
import { useEffect, useRef } from 'react';
import type { HashRoute, Navigate } from '../shared/hooks/useHashRoute';
import { useToast } from '../shared/ui';
import { errorMessage, usePackages, useWorkflow } from '../state';

const DISCARD_MESSAGE = 'Hay cambios sin guardar en el paquete. Si abres otro se perderán.';

export function usePackageRoute(route: HashRoute, navigate: Navigate): void {
  const { fileName } = useWorkflow();
  const { list, loading, open, dirty } = usePackages();
  const dirtyRef = useRef(dirty);
  dirtyRef.current = dirty;
  const { show } = useToast();
  // Último paquete pedido o abierto: evita volver a pedir el mismo mientras llega o tras abrir otro por menú.
  const requested = useRef<string | null>(null);

  const openAndReport = (name: string) => {
    open(name).then(
      (opened) => {
        // Recuperación cancelada: el hash vuelve a lo que había abierto (o a ninguno).
        if (!opened) {
          requested.current = fileNameRef.current;
          navigate({ view: route.view, package: fileNameRef.current }, { force: true });
        }
      },
      (e: unknown) => show(errorMessage(e), 'error'),
    );
  };
  const fileNameRef = useRef(fileName);
  fileNameRef.current = fileName;

  // Hash → abrir (al arrancar con un enlace o al volver atrás en el historial).
  useEffect(() => {
    const target = route.package;
    if (!target || target === fileName || requested.current === target) return;
    // Cambio de paquete por el hash (atrás/adelante, URL editada) con cambios sin guardar: confirmar o volver.
    if (fileName && dirtyRef.current && !window.confirm(DISCARD_MESSAGE)) {
      requested.current = fileName;
      navigate({ view: route.view, package: fileName }, { force: true });
      return;
    }
    requested.current = target;
    openAndReport(target);
    // `openAndReport` solo usa refs, `open`, `navigate` y `show`.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [route.package, fileName, open, show, navigate]);

  // Sin nada en el hash ni abierto: el primero de la lista (solo en el diseñador; la configuración dice «Abre un paquete»).
  useEffect(() => {
    const first = list.find((p) => p.id);
    if (route.view !== 'designer' || route.package || fileName || loading || !first || requested.current !== null) return;
    requested.current = first.name;
    openAndReport(first.name);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [route.view, route.package, fileName, loading, list, open, show]);

  // Abierto → hash.
  useEffect(() => {
    // La biblioteca y «Paquetes instalados» no nombran paquetes en la URL: el abierto sigue abierto sin reescribirla.
    if (!fileName || route.view === 'library' || route.view === 'installed') return;
    requested.current = fileName;
    if (route.package !== fileName) navigate({ view: route.view, package: fileName }, { force: true });
    // Solo cuando cambia el paquete abierto o la vista; no en cada cambio de hash.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [fileName, route.view]);
}
