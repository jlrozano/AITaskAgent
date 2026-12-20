import { useState } from 'react';
import { Button, Dialog } from '../../shared/ui';
import { useCatalog } from '../../state';
import { EntityList } from './forms/EntityList';
import { addProvider, providerUsage, removeProvider, renameProvider, updateProvider } from './model/environmentOps';
import type { EnvTabProps } from './tabProps';
import { ProviderForm } from './ProviderForm';
import { useModelRefresh } from './useModelRefresh';

export function ProvidersEditor({ model, update, issues, dirty = false }: EnvTabProps) {
  const { serviceTypes } = useCatalog();
  const models = useModelRefresh(model, update);
  const [selected, setSelected] = useState<string | null>(null);
  const [blocked, setBlocked] = useState<{ name: string; profiles: string[]; global: boolean } | null>(null);
  const current = model.providers.find((p) => p.uid === selected) ?? model.providers[0];

  const add = () => {
    const next = addProvider(model);
    update(() => next.model);
    setSelected(next.uid);
  };

  const remove = () => {
    if (!current) return;
    const result = removeProvider(model, current.uid);
    if (result) {
      update(() => result);
      setSelected(null);
    } else {
      const usage = providerUsage(model, current.name);
      setBlocked({ name: current.name, profiles: usage.profiles, global: usage.inGlobalFallbacks });
    }
  };

  return (
    <div className="env-split">
      <EntityList
        label="Proveedores"
        items={model.providers.map((p) => ({ id: p.uid, label: p.name, invalid: issues.some((i) => i.uid === p.uid && i.severity === 'error') }))}
        selectedId={current?.uid ?? null}
        onSelect={setSelected}
        emptyText="No hay proveedores."
        footer={<Button onClick={add}>Añadir proveedor</Button>}
      />
      {current ? (
        <ProviderForm
          key={current.uid}
          provider={current}
          issues={issues}
          serviceTypes={serviceTypes}
          models={
            models.available
              ? {
                  state: models.state,
                  // El servidor pregunta con la configuración guardada: un proveedor nuevo o con la clave cambiada aún no existe allí.
                  disabledReason: dirty ? 'Guarda los cambios de la configuración primero: la consulta usa la clave guardada.' : null,
                  onRefresh: () => void models.refresh(current),
                }
              : undefined
          }
          onChange={(patch) => update((m) => updateProvider(m, current.uid, patch))}
          onRename={(name) => update((m) => renameProvider(m, current.uid, name))}
          onDelete={remove}
        />
      ) : (
        <p className="muted">Añade un proveedor para empezar.</p>
      )}
      <Dialog
        open={blocked !== null}
        title="No se puede borrar el proveedor"
        onClose={() => setBlocked(null)}
        footer={<Button onClick={() => setBlocked(null)}>Entendido</Button>}
      >
        {blocked && (
          <>
            <p>
              El proveedor «{blocked.name}» está en uso. Cambia o quita estas referencias antes de borrarlo:
            </p>
            <ul>
              {blocked.profiles.map((profile) => (
                <li key={profile}>Perfil {profile}</li>
              ))}
              {blocked.global && <li>FallbackProviders (global)</li>}
            </ul>
          </>
        )}
      </Dialog>
    </div>
  );
}
