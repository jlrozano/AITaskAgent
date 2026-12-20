// Vista completa `#/config/<paquete>`: configuración del paquete abierto (proveedores, perfiles, schemas, prompts, almacenes
// y tools), con un único guardado. Sin paquete abierto dice «Abre un paquete».
// Contrato (lo usa src/app/App.tsx): `<EnvironmentPanel />`; todo por useEnvironment() y useCatalog(). `extraActions` pone
// botones junto a «Guardar» (la composición de la app añade los de biblioteca). `library`: el mismo editor sobre una
// configuración de la biblioteca (la fuente la aporta `EnvironmentSourceProvider`): sin schemas ni prompts y sin tocar el
// «sin guardar» del paquete abierto. Los nombres de las claves de config.json viven solo en model/environmentMapping.ts.
import type { ReactNode } from 'react';
import { useEnvironment } from '../../state';
import { EnvironmentEditor } from './EnvironmentEditor';
import './environment.css';

export interface EnvironmentPanelProps {
  extraActions?: ReactNode;
  library?: { name: string };
}

export function EnvironmentPanel({ extraActions, library }: EnvironmentPanelProps = {}) {
  const { hasPackage, environment, error, reload } = useEnvironment();
  if (!hasPackage) {
    return (
      <div className="env-message env-empty">
        <h2>Configuración</h2>
        <p>Abre un paquete para ver y editar su configuración: proveedores, perfiles, schemas, prompts, almacenes y herramientas.</p>
      </div>
    );
  }
  if (!environment) {
    if (!error) return <p className="muted env-message">Cargando configuración…</p>;
    return (
      <div className="env-message">
        <p role="alert">{error}</p>
        <button type="button" onClick={() => void reload()}>
          Reintentar
        </button>
      </div>
    );
  }
  return <EnvironmentEditor environment={environment} extraActions={extraActions} library={library} />;
}
