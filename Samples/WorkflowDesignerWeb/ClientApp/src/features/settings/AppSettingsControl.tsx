// Botón «Ajustes» de la cabecera: ajustes de la aplicación (del usuario, no de un paquete ni de un workspace). Hoy, los orígenes NuGet
// y la carpeta de caché (§20.2).
import { useEffect, useState } from 'react';
import { onOpenAppSettings } from '../../shared/appSettings';
import { Button, Dialog } from '../../shared/ui';
import { NugetSettingsPanel } from './NugetSettingsPanel';

export function AppSettingsControl() {
  const [open, setOpen] = useState(false);
  // Otras vistas (p. ej. «Paquetes NuGet», sin orígenes) piden abrir el diálogo por aquí.
  useEffect(() => onOpenAppSettings(() => setOpen(true)), []);
  return (
    <>
      <Button size="sm" variant="ghost" onClick={() => setOpen(true)}>
        Ajustes
      </Button>
      <Dialog open={open} title="Ajustes de la aplicación" onClose={() => setOpen(false)}>
        {open && <NugetSettingsPanel onClose={() => setOpen(false)} />}
      </Dialog>
    </>
  );
}
