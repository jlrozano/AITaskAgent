import { useEffect } from 'react';
import { usePackages } from '../state';

/** Abre un paquete del mock al montarse: para los tests que necesitan configuración, tools o ejecución. */
export function OpenPackage({ name }: { name: string }) {
  const { open } = usePackages();
  useEffect(() => {
    void open(name);
  }, [open, name]);
  return null;
}
